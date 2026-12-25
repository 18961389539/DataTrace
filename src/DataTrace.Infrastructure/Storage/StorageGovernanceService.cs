using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 存储生命周期治理：容量增长预测、历史月自动分级归档/恢复、按客户/产线/数据类型保留策略、
/// 月库/曲线/索引关联完整性巡检，以及低负载窗口的 SQLite 维护操作。
/// </summary>
public sealed class StorageGovernanceService : IStorageGovernanceService
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly DataRootPaths _paths;
    private readonly RuntimeDbFactory _runtime;
    private readonly IDbContextFactory<ConfigDbContext>? _configFactory;
    private readonly IDataMaintenanceBarrier? _barrier;
    private readonly StorageLifecycleOptions _options;
    private readonly TimeProvider _clock;
    private readonly string _activeProvider;
    private readonly string _remoteConnectionString;

    public StorageGovernanceService(
        DataRootPaths paths,
        RuntimeDbFactory runtime,
        IDbContextFactory<ConfigDbContext>? configFactory = null,
        IDataMaintenanceBarrier? barrier = null,
        StorageLifecycleOptions? options = null,
        TimeProvider? clock = null,
        string? activeProvider = null,
        string? remoteConnectionString = null)
    {
        _paths = paths;
        _runtime = runtime;
        _configFactory = configFactory;
        _barrier = barrier;
        _options = (options ?? new StorageLifecycleOptions()).Normalize();
        _clock = clock ?? TimeProvider.System;
        _activeProvider = NormalizeProvider(activeProvider);
        _remoteConnectionString = remoteConnectionString?.Trim() ?? "";
    }

    public StorageLifecycleOptions Options => _options;

    // ---------- 容量预测 ----------

    public Task<StorageCapacityForecast> ForecastCapacityAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => ForecastCore(cancellationToken), cancellationToken);

    private StorageCapacityForecast ForecastCore(CancellationToken cancellationToken)
    {
        var now = _clock.GetLocalNow().DateTime;
        var historyMonths = Math.Max(1, _options.ForecastHistoryMonths);
        var points = BuildHistory(now, historyMonths, cancellationToken);
        var used = SumDirectoryBytesSafe(_paths.Root) + ExternalSpoolBytes(cancellationToken);
        long capacity = 0;
        long free = 0;
        try
        {
            var rootPath = Path.GetPathRoot(_paths.Root);
            if (!string.IsNullOrEmpty(rootPath))
            {
                var drive = new DriveInfo(rootPath);
                if (drive.IsReady)
                {
                    capacity = drive.TotalSize;
                    free = drive.AvailableFreeSpace;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            capacity = 0;
            free = 0;
        }

        var monthlyGrowth = EstimateMonthlyGrowth(points, now);
        var dailyGrowth = Math.Max(0, monthlyGrowth) / 30d;
        var status = StorageForecastStatus.Healthy;
        double? daysUntilFull = null;
        DateTime? estimatedFullAt = null;
        if (capacity <= 0)
        {
            status = StorageForecastStatus.Unknown;
        }
        else if (dailyGrowth > 0)
        {
            daysUntilFull = free / dailyGrowth;
            estimatedFullAt = daysUntilFull <= 36500 ? now.AddDays(daysUntilFull.Value) : null;
            if (daysUntilFull <= _options.ForecastCriticalDays) status = StorageForecastStatus.Critical;
            else if (daysUntilFull <= _options.ForecastWarningDays) status = StorageForecastStatus.Warning;
        }

        var projected30 = SafeAdd(used, (long)Math.Ceiling(dailyGrowth * 30));
        var projected90 = SafeAdd(used, (long)Math.Ceiling(dailyGrowth * 90));
        var summary = status switch
        {
            StorageForecastStatus.Unknown =>
                $"无法读取磁盘容量；当前数据占用 {FormatBytes(used)}，日均增长 {FormatBytes((long)Math.Round(dailyGrowth))}。",
            StorageForecastStatus.Critical =>
                $"磁盘剩余 {FormatBytes(free)}，按当前增速预计 {daysUntilFull:0.#} 天后写满（{estimatedFullAt:yyyy-MM-dd}），请立即归档/扩容。",
            StorageForecastStatus.Warning =>
                $"磁盘剩余 {FormatBytes(free)}，按当前增速预计 {daysUntilFull:0.#} 天后写满（{estimatedFullAt:yyyy-MM-dd}），建议规划归档。",
            _ => dailyGrowth > 0
                ? $"磁盘剩余 {FormatBytes(free)}，按当前增速预计 {daysUntilFull:0.#} 天后写满（{estimatedFullAt:yyyy-MM-dd}）。"
                : $"磁盘剩余 {FormatBytes(free)}，历史数据未呈增长趋势，暂无法预测写满时间。"
        };

        var recommendations = new List<string>();
        if (status is StorageForecastStatus.Warning or StorageForecastStatus.Critical)
        {
            recommendations.Add("检查 StorageLifecycle:AutoTieringEnabled 与 HotMonths，把超过热窗口的月库归档到归档层。");
            if (!_options.AutoTieringEnabled)
            {
                recommendations.Add("自动分级当前未开启：在配置文件中开启 StorageLifecycle:AutoTieringEnabled 后可定期自动归档。");
            }

            recommendations.Add("配置归档层保留期限或清理过期数据；必要时扩容数据盘或启用 PostgreSQL / SQL Server 远端数据库。");
        }

        if (_options.HotMonths > 0 && points.Count > _options.HotMonths)
        {
            recommendations.Add($"当前热数据窗口 {_options.HotMonths} 个月，历史月份可归档以降低在线查询负载。");
        }

        return new StorageCapacityForecast
        {
            GeneratedAt = now,
            DataRoot = _paths.Root,
            UsedBytes = used,
            DiskCapacityBytes = capacity,
            DiskFreeBytes = free,
            MonthlyGrowthBytes = Math.Max(0, (long)Math.Round(monthlyGrowth)),
            DailyGrowthBytes = dailyGrowth,
            DaysUntilFull = daysUntilFull,
            EstimatedFullAt = estimatedFullAt,
            Projected30DaysBytes = projected30,
            Projected90DaysBytes = projected90,
            Status = status,
            WarningDays = _options.ForecastWarningDays,
            CriticalDays = _options.ForecastCriticalDays,
            Summary = summary,
            History = points,
            Recommendations = recommendations
        };
    }

    private List<StorageHistoryPoint> BuildHistory(DateTime now, int historyMonths, CancellationToken cancellationToken)
    {
        var archivedRoot = ResolveArchiveRoot();
        var archivedEntries = LoadManifest(archivedRoot).Months
            .GroupBy(x => x.MonthKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var points = new List<StorageHistoryPoint>();
        var start = new DateTime(now.Year, now.Month, 1).AddMonths(-(historyMonths - 1));
        for (var i = 0; i < historyMonths; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var monthDate = start.AddMonths(i);
            var monthKey = monthDate.ToString("yyyyMM");
            var yyyy = monthKey[..4];
            var mm = monthKey[4..];
            long bytes = 0;
            var files = 0;

            // 热月库（含 WAL/SHM）或归档月库清单。
            var runtimeDb = Path.Combine(_paths.RuntimeDirectory, $"data_{monthKey}.db");
            if (File.Exists(runtimeDb))
            {
                bytes += SizeOf(runtimeDb) + SizeOf(runtimeDb + "-wal") + SizeOf(runtimeDb + "-shm");
                files += 1 + (File.Exists(runtimeDb + "-wal") ? 1 : 0) + (File.Exists(runtimeDb + "-shm") ? 1 : 0);
            }
            else if (archivedEntries.TryGetValue(monthKey, out var archived))
            {
                foreach (var item in archived.Items)
                {
                    var path = Path.Combine(archivedRoot, item);
                    if (File.Exists(path))
                    {
                        bytes += SizeOf(path);
                        files++;
                    }
                    else if (Directory.Exists(path))
                    {
                        bytes += SumDirectoryBytesSafe(path);
                        files += CountFilesSafe(path);
                    }
                }

                // 归档条目里已包含曲线/归档目录，避免重复累计；仅在没有条目明细时补目录。
                if (archived.Items.Count > 0)
                {
                    points.Add(new StorageHistoryPoint(monthKey, bytes, files));
                    continue;
                }
            }

            foreach (var dir in new[]
                     {
                         Path.Combine(_paths.CurvesDirectory, yyyy, mm),
                         Path.Combine(_paths.ArchiveDirectory, yyyy, mm),
                         Path.Combine(_paths.AuditArchiveDirectory, yyyy, mm)
                     })
            {
                if (Directory.Exists(dir))
                {
                    bytes += SumDirectoryBytesSafe(dir);
                    files += CountFilesSafe(dir);
                }
            }

            points.Add(new StorageHistoryPoint(monthKey, bytes, files));
        }

        return points;
    }

    private double EstimateMonthlyGrowth(IReadOnlyList<StorageHistoryPoint> points, DateTime now)
    {
        if (points.Count == 0) return 0;
        var currentMonth = now.ToString("yyyyMM");
        var completed = points.Where(x => string.CompareOrdinal(x.MonthKey, currentMonth) < 0).ToList();
        if (completed.Count >= 2)
        {
            var first = completed[0].Bytes;
            var last = completed[^1].Bytes;
            return Math.Max(0, (last - first) / (double)(completed.Count - 1));
        }

        var current = points.FirstOrDefault(x => x.MonthKey == currentMonth);
        if (current is null || current.Bytes <= 0) return 0;
        var daysElapsed = Math.Max(1, now.Day);
        return current.Bytes / (double)daysElapsed * 30d;
    }

    // ---------- 自动存储分级（归档/恢复） ----------

    public async Task<StorageTieringReport> RunTieringAsync(bool dryRun = false, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetLocalNow().DateTime;
        var hotMonths = Math.Max(1, _options.HotMonths);
        var cutoffMonth = new DateTime(now.Year, now.Month, 1).AddMonths(-(hotMonths - 1)).ToString("yyyyMM");
        var cutoffDateTime = new DateTime(now.Year, now.Month, 1).AddMonths(-(hotMonths - 1));
        var archiveRoot = ResolveArchiveRoot();
        var manifest = LoadManifest(archiveRoot);
        var archivedKeys = manifest.Months.Select(x => x.MonthKey).ToHashSet(StringComparer.Ordinal);
        var moves = new List<StorageTierMove>();
        var skipped = new List<string>();

        foreach (var monthKey in _runtime.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderBy(x => x, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.CompareOrdinal(monthKey, cutoffMonth) >= 0) continue;
            if (archivedKeys.Contains(monthKey))
            {
                skipped.Add($"{monthKey}: 已存在于归档层");
                continue;
            }

            var blockers = await GetTieringBlockersAsync(monthKey, cutoffDateTime, cancellationToken).ConfigureAwait(false);
            if (blockers.Count > 0)
            {
                skipped.Add($"{monthKey}: {string.Join("; ", blockers)}");
                continue;
            }

            var items = BuildMonthBundleItems(monthKey);
            if (items.Count == 0)
            {
                skipped.Add($"{monthKey}: 未找到可归档文件");
                continue;
            }

            var sourceBytes = items.Sum(rel => PathSize(Path.Combine(_paths.Root, rel)));
            var destinationConflict = items.Any(rel => Path.Exists(Path.Combine(archiveRoot, rel)));
            if (destinationConflict)
            {
                skipped.Add($"{monthKey}: 归档层目标路径已存在，跳过避免覆盖");
                continue;
            }

            if (!dryRun)
            {
                try
                {
                    // Windows 下 SQLite 连接池可能仍持有月库文件句柄，移动前清理连接池。
                    SqliteConnection.ClearAllPools();
                    foreach (var rel in items)
                    {
                        var source = Path.Combine(_paths.Root, rel);
                        var destination = Path.Combine(archiveRoot, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        if (Directory.Exists(source))
                        {
                            Directory.Move(source, destination);
                        }
                        else if (File.Exists(source))
                        {
                            File.Move(source, destination);
                        }
                    }

                    manifest.Months.RemoveAll(x => string.Equals(x.MonthKey, monthKey, StringComparison.Ordinal));
                    manifest.Months.Add(new ArchiveManifestEntry(monthKey, now, sourceBytes, items));
                    SaveManifest(archiveRoot, manifest);
                    _runtime.InvalidateQueryTotals();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add($"{monthKey}: 归档失败 {ex.Message}");
                    continue;
                }
            }

            moves.Add(new StorageTierMove(
                monthKey,
                StorageTierOperation.Archive,
                sourceBytes,
                _paths.Root,
                archiveRoot,
                items));
        }

        if (!dryRun && moves.Count > 0)
        {
            manifest.Months = manifest.Months
                .OrderBy(x => x.MonthKey, StringComparer.Ordinal)
                .ToList();
            SaveManifest(archiveRoot, manifest);
        }

        return new StorageTieringReport
        {
            ExecutedAt = now,
            DryRun = dryRun,
            HotMonths = hotMonths,
            Moves = moves,
            SkippedMonths = skipped,
            Archived = manifest.Months
                .OrderByDescending(x => x.MonthKey, StringComparer.Ordinal)
                .Select(x => new ArchivedMonthInfo(x.MonthKey, x.Bytes, x.ArchivedAt, x.Items))
                .ToList()
        };
    }

    public async Task<StorageTieringReport> RestoreArchivedMonthAsync(string monthKey, CancellationToken cancellationToken = default)
    {
        var key = monthKey?.Trim() ?? "";
        if (!RuntimeDbFactory.IsValidMonthKey(key))
        {
            throw new ArgumentException("月份键必须是 yyyyMM", nameof(monthKey));
        }

        var archiveRoot = ResolveArchiveRoot();
        var manifest = LoadManifest(archiveRoot);
        var entry = manifest.Months.FirstOrDefault(x => string.Equals(x.MonthKey, key, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"归档层中不存在月份 {key}");
        var conflict = entry.Items.Any(rel => Path.Exists(Path.Combine(_paths.Root, rel)));
        if (conflict)
        {
            throw new InvalidOperationException($"恢复目标已存在相同月库或目录，无法覆盖：{key}");
        }

        await Task.CompletedTask.ConfigureAwait(false);
        long bytes = 0;
        try
        {
            SqliteConnection.ClearAllPools();
            foreach (var rel in entry.Items)
            {
                var source = Path.Combine(archiveRoot, rel);
                var destination = Path.Combine(_paths.Root, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (Directory.Exists(source))
                {
                    Directory.Move(source, destination);
                }
                else if (File.Exists(source))
                {
                    File.Move(source, destination);
                }

                bytes += PathSize(destination);
            }

            manifest.Months.RemoveAll(x => string.Equals(x.MonthKey, key, StringComparison.Ordinal));
            SaveManifest(archiveRoot, manifest);
            _runtime.InvalidateQueryTotals();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"恢复归档月份 {key} 失败：{ex.Message}", ex);
        }

        return new StorageTieringReport
        {
            ExecutedAt = _clock.GetLocalNow().DateTime,
            DryRun = false,
            HotMonths = _options.HotMonths,
            Moves =
            [
                new StorageTierMove(key, StorageTierOperation.Restore, bytes, archiveRoot, _paths.Root, entry.Items)
            ],
            Archived = manifest.Months
                .OrderByDescending(x => x.MonthKey, StringComparer.Ordinal)
                .Select(x => new ArchivedMonthInfo(x.MonthKey, x.Bytes, x.ArchivedAt, x.Items))
                .ToList()
        };
    }

    public Task<IReadOnlyList<ArchivedMonthInfo>> ListArchivedAsync(CancellationToken cancellationToken = default)
    {
        var manifest = LoadManifest(ResolveArchiveRoot());
        IReadOnlyList<ArchivedMonthInfo> items = manifest.Months
            .OrderByDescending(x => x.MonthKey, StringComparer.Ordinal)
            .Select(x => new ArchivedMonthInfo(x.MonthKey, x.Bytes, x.ArchivedAt, x.Items))
            .ToList();
        return Task.FromResult(items);
    }

    private List<string> BuildMonthBundleItems(string monthKey)
    {
        var yyyy = monthKey[..4];
        var mm = monthKey[4..];
        var items = new List<string>();
        var runtimeRel = Path.Combine("runtime", $"data_{monthKey}.db");
        if (File.Exists(Path.Combine(_paths.Root, runtimeRel))) items.Add(runtimeRel);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var rel = runtimeRel + suffix;
            if (File.Exists(Path.Combine(_paths.Root, rel))) items.Add(rel);
        }

        foreach (var (prefix, directory) in new[]
                 {
                     ("curves", _paths.CurvesDirectory),
                     ("archive", _paths.ArchiveDirectory),
                     ("audit-archive", _paths.AuditArchiveDirectory)
                 })
        {
            if (Directory.Exists(Path.Combine(directory, yyyy, mm)))
            {
                items.Add(Path.Combine(prefix, yyyy, mm));
            }
        }

        return items;
    }

    private async Task<List<string>> GetTieringBlockersAsync(string monthKey, DateTime cutoffDateTime, CancellationToken cancellationToken)
    {
        var blockers = new List<string>();
        var path = _runtime.GetPath(monthKey);
        if (!File.Exists(path))
        {
            return ["月库文件不存在"];
        }

        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var tables = await ListTablesAsync(connection, cancellationToken).ConfigureAwait(false);

            if (tables.Contains("PendingWriteBacks"))
            {
                var pending = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "PendingWriteBacks" WHERE "ConfirmedAt" IS NULL""", cancellationToken).ConfigureAwait(false);
                if (pending > 0) blockers.Add($"存在 {pending} 条未确认回写留证");
            }

            if (tables.Contains("SessionIndexIntents"))
            {
                var pending = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "SessionIndexIntents" WHERE "AppliedAt" IS NULL""", cancellationToken).ConfigureAwait(false);
                if (pending > 0) blockers.Add($"存在 {pending} 条未应用到索引的会话意图");
            }

            if (tables.Contains("MesOutboxIntents"))
            {
                var pending = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "MesOutboxIntents" WHERE "PublishedAt" IS NULL""", cancellationToken).ConfigureAwait(false);
                if (pending > 0) blockers.Add($"存在 {pending} 条未发布 MES Outbox 意图");
            }

            if (tables.Contains("PalletSessions"))
            {
                var open = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "PalletSessions" WHERE "Status" <> 1 OR "EndTime" IS NULL""", cancellationToken).ConfigureAwait(false);
                if (open > 0) blockers.Add($"仍有 {open} 个未关闭托盘会话");
            }

            if (tables.Contains("CollectRecords"))
            {
                var columns = await ListColumnsAsync(connection, "CollectRecords", cancellationToken).ConfigureAwait(false);
                if (columns.Contains("TriggerTime"))
                {
                    var column = columns.Contains("TriggerTimeUtc") ? "TriggerTimeUtc" : "TriggerTime";
                    var threshold = cutoffDateTime.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                    var newer = await ScalarLongAsync(connection,
                        column == "TriggerTimeUtc"
                            ? $"""SELECT COUNT(*) FROM "CollectRecords" WHERE "TriggerTimeUtc" >= '{cutoffDateTime.ToUniversalTime():yyyy-MM-dd HH:mm:ss}'"""
                            : $"""SELECT COUNT(*) FROM "CollectRecords" WHERE "TriggerTime" >= '{threshold}'""",
                        cancellationToken).ConfigureAwait(false);
                    if (newer > 0) blockers.Add($"存在 {newer} 条热窗口时间范围内的记录，可能被跨月会话引用");
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            blockers.Add($"月库读取失败：{ex.Message}");
        }

        if (_configFactory is not null)
        {
            try
            {
                await using var config = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var active = await config.ActiveSessions.AsNoTracking()
                    .AnyAsync(x => x.MonthKey == monthKey, cancellationToken).ConfigureAwait(false);
                if (active) blockers.Add("在制会话索引仍引用该月");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                blockers.Add($"在制会话索引检查失败：{ex.Message}");
            }
        }

        return blockers;
    }

    // ---------- 存储保留策略 ----------

    public Task<StorageRetentionPolicyView> GetRetentionPolicyAsync(CancellationToken cancellationToken = default)
    {
        var effective = Enum.GetValues<StorageDataType>()
            .Select(type => new StorageRetentionEffectiveRule(type, ResolveRetentionDays(type), ResolveSource(type)))
            .ToList();
        var notes = new List<string>();
        if (_options.RetentionRules.Count == 0)
        {
            notes.Add("未配置 StorageLifecycle:RetentionRules，所有数据类型使用默认保留天数。");
        }

        if (string.IsNullOrWhiteSpace(_options.CustomerId) && string.IsNullOrWhiteSpace(_options.LineName))
        {
            notes.Add("当前未配置客户编号/产线名称，Customer/Line 范围规则不会命中；请设置 StorageLifecycle:CustomerId 与 LineName（或 Customer 段）。");
        }

        notes.Add("规则优先级：数据类型 > 产线 > 客户 > 默认；RetentionDays=0 的规则视为未设置并回退下一级。");
        return Task.FromResult(new StorageRetentionPolicyView
        {
            CustomerId = _options.CustomerId,
            LineName = _options.LineName,
            DefaultRetentionDays = _options.DefaultRetentionDays,
            Rules = _options.RetentionRules,
            EffectiveRules = effective,
            Notes = notes
        });
    }

    private int ResolveRetentionDays(StorageDataType type)
    {
        var candidates = new List<int>();
        void AddType(StorageDataType t)
        {
            candidates.AddRange(_options.RetentionRules
                .Where(r => r.Scope == StorageRetentionScope.DataType
                            && (string.IsNullOrWhiteSpace(r.Target) || string.Equals(r.Target, "*", StringComparison.Ordinal)
                                || string.Equals(r.Target, t.ToString(), StringComparison.OrdinalIgnoreCase))
                            && r.RetentionDays > 0)
                .Select(r => r.RetentionDays));
        }

        AddType(type);
        if (type == StorageDataType.ArchivedMonth) AddType(StorageDataType.MonthDatabase);
        if (!string.IsNullOrWhiteSpace(_options.LineName))
        {
            candidates.AddRange(_options.RetentionRules
                .Where(r => r.Scope == StorageRetentionScope.Line
                            && string.Equals(r.Target, _options.LineName, StringComparison.OrdinalIgnoreCase)
                            && r.RetentionDays > 0)
                .Select(r => r.RetentionDays));
        }

        if (!string.IsNullOrWhiteSpace(_options.CustomerId))
        {
            candidates.AddRange(_options.RetentionRules
                .Where(r => r.Scope == StorageRetentionScope.Customer
                            && string.Equals(r.Target, _options.CustomerId, StringComparison.OrdinalIgnoreCase)
                            && r.RetentionDays > 0)
                .Select(r => r.RetentionDays));
        }

        candidates.AddRange(_options.RetentionRules
            .Where(r => r.Scope == StorageRetentionScope.Default && r.RetentionDays > 0)
            .Select(r => r.RetentionDays));
        return candidates.Count > 0 ? candidates[0] : _options.DefaultRetentionDays;
    }

    private string ResolveSource(StorageDataType type)
    {
        bool Match(StorageRetentionRule r, StorageRetentionScope scope, string target)
            => r.Scope == scope && r.RetentionDays > 0
               && (scope == StorageRetentionScope.Default
                   ? string.IsNullOrWhiteSpace(r.Target) || r.Target == "*" || string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase)
                   : string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase));

        if (_options.RetentionRules.Any(r => Match(r, StorageRetentionScope.DataType, type.ToString())))
            return $"数据类型规则（{type}）";
        if (type == StorageDataType.ArchivedMonth
            && _options.RetentionRules.Any(r => Match(r, StorageRetentionScope.DataType, StorageDataType.MonthDatabase.ToString())))
            return "数据类型规则（MonthDatabase）";
        if (!string.IsNullOrWhiteSpace(_options.LineName)
            && _options.RetentionRules.Any(r => Match(r, StorageRetentionScope.Line, _options.LineName)))
            return $"产线规则（{_options.LineName}）";
        if (!string.IsNullOrWhiteSpace(_options.CustomerId)
            && _options.RetentionRules.Any(r => Match(r, StorageRetentionScope.Customer, _options.CustomerId)))
            return $"客户规则（{_options.CustomerId}）";
        if (_options.RetentionRules.Any(r => Match(r, StorageRetentionScope.Default, "*")))
            return "默认规则";
        return "默认保留天数";
    }

    public Task<StorageRetentionExecutionReport> RunRetentionAsync(bool dryRun = true, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetLocalNow().DateTime;
        var archiveRoot = ResolveArchiveRoot();
        var manifest = LoadManifest(archiveRoot);
        var candidates = new List<StorageRetentionCandidate>();
        var deleted = new List<string>();
        var errors = new List<string>();

        foreach (var entry in manifest.Months.OrderBy(x => x.MonthKey, StringComparer.Ordinal).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseMonthEnd(entry.MonthKey, out var monthEnd)) continue;
            var retention = ResolveRetentionDays(StorageDataType.ArchivedMonth);
            var expiredAt = monthEnd.AddDays(retention);
            if (now < expiredAt) continue;
            candidates.Add(new StorageRetentionCandidate(
                StorageDataType.ArchivedMonth,
                entry.MonthKey,
                archiveRoot,
                entry.Bytes,
                retention,
                expiredAt,
                false,
                $"归档月库超过保留期限 {retention} 天"));

            if (dryRun) continue;
            try
            {
                foreach (var rel in entry.Items)
                {
                    var target = Path.Combine(archiveRoot, rel);
                    if (!IsUnder(archiveRoot, target))
                    {
                        throw new InvalidOperationException($"非法归档路径：{rel}");
                    }

                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    else if (File.Exists(target)) File.Delete(target);
                }

                manifest.Months.RemoveAll(x => string.Equals(x.MonthKey, entry.MonthKey, StringComparison.Ordinal));
                deleted.Add($"{entry.MonthKey}（归档月库 {FormatBytes(entry.Bytes)}）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                errors.Add($"{entry.MonthKey}: {ex.Message}");
            }
        }

        // 曲线/原始归档/审计归档按各自数据类型期限清理；仍存在热月库或归档月库的月份不删除，避免跨月引用。
        foreach (var (type, root, monthFormatter) in new[]
                 {
                     (StorageDataType.Curve, _paths.CurvesDirectory, true),
                     (StorageDataType.Archive, _paths.ArchiveDirectory, true),
                     (StorageDataType.AuditArchive, _paths.AuditArchiveDirectory, true)
                 })
        {
            if (!Directory.Exists(root)) continue;
            var retention = ResolveRetentionDays(type);
            foreach (var (monthKey, directory) in EnumerateMonthDirectories(root))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryParseMonthEnd(monthKey, out var monthEnd)) continue;
                var expiredAt = monthEnd.AddDays(retention);
                if (now < expiredAt) continue;
                var bytes = SumDirectoryBytesSafe(directory);
                var protectedByMonth = File.Exists(Path.Combine(_paths.RuntimeDirectory, $"data_{monthKey}.db"))
                                       || manifest.Months.Any(m => string.Equals(m.MonthKey, monthKey, StringComparison.Ordinal))
                                       || string.CompareOrdinal(monthKey, new DateTime(now.Year, now.Month, 1).AddMonths(-Math.Max(1, _options.HotMonths)).ToString("yyyyMM")) >= 0;
                candidates.Add(new StorageRetentionCandidate(
                    type,
                    monthKey,
                    directory,
                    bytes,
                    retention,
                    expiredAt,
                    protectedByMonth,
                    protectedByMonth ? "仍被热月库、归档月库或热窗口引用，跳过目录删除" : $"目录超过保留期限 {retention} 天"));
                if (dryRun || protectedByMonth) continue;
                try
                {
                    if (!IsUnder(root, directory))
                    {
                        throw new InvalidOperationException("目录不在预期根目录下");
                    }

                    Directory.Delete(directory, true);
                    deleted.Add($"{type}/{monthKey}（{FormatBytes(bytes)}）");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    errors.Add($"{type}/{monthKey}: {ex.Message}");
                }
            }
        }

        if (!dryRun && deleted.Count > 0)
        {
            SaveManifest(archiveRoot, manifest);
        }

        return Task.FromResult(new StorageRetentionExecutionReport
        {
            ExecutedAt = now,
            DryRun = dryRun,
            Candidates = candidates,
            Deleted = deleted,
            Errors = errors
        });
    }

    // ---------- 数据完整性检查 ----------

    public async Task<StorageIntegrityReport> CheckIntegrityAsync(CancellationToken cancellationToken = default)
    {
        var findings = new List<StorageIntegrityFinding>();
        var now = _clock.GetLocalNow().DateTime;
        var databaseCount = 0;
        var curveCount = 0;
        var archiveCount = 0;
        var indexAssociations = 0;

        var configPath = _paths.ConfigDbPath;
        if (File.Exists(configPath))
        {
            databaseCount++;
            await CheckDatabaseIntegrityAsync("config", configPath, findings, cancellationToken).ConfigureAwait(false);
        }

        foreach (var monthKey in _runtime.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderBy(x => x, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = _runtime.GetPath(monthKey);
            if (!File.Exists(path)) continue;
            databaseCount++;
            await CheckDatabaseIntegrityAsync(monthKey, path, findings, cancellationToken).ConfigureAwait(false);
            await CheckRuntimeRelationsAsync(
                monthKey, path, findings, count => curveCount += count, count => archiveCount += count,
                count => indexAssociations += count, cancellationToken).ConfigureAwait(false);
        }

        var archiveRoot = ResolveArchiveRoot();
        foreach (var entry in LoadManifest(archiveRoot).Months)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dbRel = Path.Combine("runtime", $"data_{entry.MonthKey}.db");
            var archivedDb = Path.Combine(archiveRoot, dbRel);
            if (File.Exists(archivedDb))
            {
                databaseCount++;
                await CheckDatabaseIntegrityAsync($"archive:{entry.MonthKey}", archivedDb, findings, cancellationToken).ConfigureAwait(false);
            }
            foreach (var item in entry.Items)
            {
                if (!Path.Exists(Path.Combine(archiveRoot, item)))
                {
                    findings.Add(new StorageIntegrityFinding(
                        "archived-file-missing",
                        "High",
                        entry.MonthKey,
                        $"归档清单登记的文件缺失：{item}"));
                }
            }
        }

        if (_configFactory is not null)
        {
            try
            {
                await using var config = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var activeSessions = await config.ActiveSessions.AsNoTracking()
                    .Select(x => new { x.MonthKey, x.SessionId, x.SerialNo })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                var archived = LoadManifest(archiveRoot).Months.Select(x => x.MonthKey).ToHashSet(StringComparer.Ordinal);
                foreach (var session in activeSessions.Where(x => !string.IsNullOrWhiteSpace(x.MonthKey)))
                {
                    var hotExists = File.Exists(_runtime.GetPath(session.MonthKey));
                    if (!hotExists && !archived.Contains(session.MonthKey))
                    {
                        findings.Add(new StorageIntegrityFinding(
                            "active-session-index",
                            "High",
                            session.MonthKey,
                            $"在制会话索引引用不存在的月库（会话 {session.SessionId}，产品 {session.SerialNo}）",
                            true));
                    }
                    else if (hotExists)
                    {
                        indexAssociations++;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                findings.Add(new StorageIntegrityFinding("config-check-error", "High", "config", $"在制会话索引检查失败：{ex.Message}"));
            }
        }

        // 若存在已发布的备份清单，校验其防篡改签名与引用完整性标记。
        var backupsDir = Path.Combine(_paths.Root, "backups");
        if (Directory.Exists(backupsDir))
        {
            var latestBackup = Directory.GetDirectories(backupsDir)
                .Select(d => new DirectoryInfo(d))
                .Where(d => !d.Name.StartsWith('.') && !d.Name.StartsWith("pre-restore-", StringComparison.OrdinalIgnoreCase) && !d.Name.StartsWith("upgrade-", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.CreationTimeUtc)
                .FirstOrDefault(d => File.Exists(Path.Combine(d.FullName, "manifest.json")));
            if (latestBackup is not null)
            {
                try
                {
                    var manifestText = await File.ReadAllTextAsync(Path.Combine(latestBackup.FullName, "manifest.json"), cancellationToken).ConfigureAwait(false);
                    var doc = JsonSerializer.Deserialize<DataTrace.Application.Backup.BackupManifestDocument>(manifestText, DatabaseBackupService.ManifestJsonOpts);
                    if (doc is not null && doc.Complete)
                    {
                        if (doc.Signature is not null)
                        {
                            var sig = DataTrace.Application.Backup.BackupManifestSigner.Verify(
                                doc,
                                ver => BackupSigningKeyResolver.ResolveForVersion(new DataTrace.Application.Configuration.BackupOptions(), ver));
                            if (!sig.Valid && sig.Algorithm != DataTrace.Application.Backup.BackupManifestSigner.HmacSha256Algorithm)
                            {
                                findings.Add(new StorageIntegrityFinding(
                                    "backup-manifest-tampered",
                                    "Critical",
                                    latestBackup.Name,
                                    $"最新备份清单校验失败：{sig.Detail}"));
                            }
                        }

                        if (!doc.ReferenceIntegrityOk)
                        {
                            findings.Add(new StorageIntegrityFinding(
                                "backup-reference-broken",
                                "High",
                                latestBackup.Name,
                                "最新备份清单标记曲线或原始归档引用不完整"));
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    findings.Add(new StorageIntegrityFinding(
                        "backup-manifest-unreadable",
                        "High",
                        latestBackup.Name,
                        $"最新备份清单无法解析：{ex.Message}"));
                }
            }
        }

        return new StorageIntegrityReport
        {
            CheckedAt = now,
            Findings = findings
                .OrderByDescending(f => SeverityRank(f.Severity))
                .ToList(),
            DatabaseCount = databaseCount,
            CurveCount = curveCount,
            ArchiveCount = archiveCount,
            IndexAssociationCount = indexAssociations
        };
    }

    private static async Task CheckDatabaseIntegrityAsync(
        string target,
        string path,
        List<StorageIntegrityFinding> findings,
        CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA quick_check";
                await using var reader = await check.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var messages = new List<string>();
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var value = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        messages.Add(value);
                    }
                }

                if (messages.Count > 0)
                {
                    findings.Add(new StorageIntegrityFinding(
                        "database-integrity",
                        "Critical",
                        target,
                        $"SQLite quick_check 失败：{string.Join("; ", messages.Take(5))}"));
                }
            }

            await using (var fk = connection.CreateCommand())
            {
                fk.CommandText = "PRAGMA foreign_key_check";
                await using var reader = await fk.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var rows = 0;
                string? sample = null;
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    rows++;
                    sample ??= reader.IsDBNull(0) ? "?" : reader.GetString(0);
                }

                if (rows > 0)
                {
                    findings.Add(new StorageIntegrityFinding(
                        "foreign-key",
                        "High",
                        target,
                        $"外键关联检查发现 {rows} 条异常（示例表：{sample}）"));
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            findings.Add(new StorageIntegrityFinding(
                "database-unreadable",
                "Critical",
                target,
                $"数据库无法读取或完整性检查失败：{ex.Message}"));
        }
    }

    private async Task CheckRuntimeRelationsAsync(
        string monthKey,
        string path,
        List<StorageIntegrityFinding> findings,
        Action<int> addCurves,
        Action<int> addArchives,
        Action<int> addIndexAssociations,
        CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            var tables = await ListTablesAsync(connection, cancellationToken).ConfigureAwait(false);

            if (tables.Contains("PalletSessions") && tables.Contains("CollectRecords"))
            {
                var orphanRecords = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "CollectRecords" r WHERE r."PalletSessionId" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM "PalletSessions" s WHERE s."Id" = r."PalletSessionId")""",
                    cancellationToken).ConfigureAwait(false);
                if (orphanRecords > 0)
                {
                    findings.Add(new StorageIntegrityFinding(
                        "session-record-orphan",
                        "High",
                        monthKey,
                        $"发现 {orphanRecords} 条采集记录引用了不存在的托盘会话"));
                }
            }

            if (tables.Contains("CollectRecords") && tables.Contains("CurveRecords"))
            {
                var orphanCurves = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "CurveRecords" c WHERE NOT EXISTS (SELECT 1 FROM "CollectRecords" r WHERE r."Id" = c."CollectRecordId")""",
                    cancellationToken).ConfigureAwait(false);
                if (orphanCurves > 0)
                {
                    findings.Add(new StorageIntegrityFinding(
                        "curve-record-orphan",
                        "High",
                        monthKey,
                        $"发现 {orphanCurves} 条曲线记录引用了不存在的采集记录"));
                }
            }

            if (tables.Contains("CurveRecords") && tables.Contains("CurveFeatures"))
            {
                var orphanFeatures = await ScalarLongAsync(connection,
                    """SELECT COUNT(*) FROM "CurveFeatures" f WHERE NOT EXISTS (SELECT 1 FROM "CurveRecords" c WHERE c."Id" = f."CurveRecordId")""",
                    cancellationToken).ConfigureAwait(false);
                if (orphanFeatures > 0)
                {
                    findings.Add(new StorageIntegrityFinding(
                        "curve-feature-orphan",
                        "Medium",
                        monthKey,
                        $"发现 {orphanFeatures} 条曲线特征引用了不存在的曲线记录"));
                }
            }

            var indexCount = await ScalarLongAsync(connection,
                """SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND tbl_name IN ('CollectRecords','PalletSessions','CurveRecords','TagValues')""",
                cancellationToken).ConfigureAwait(false);
            addIndexAssociations((int)Math.Min(int.MaxValue, indexCount));
            if (tables.Contains("CollectRecords") && indexCount == 0)
            {
                findings.Add(new StorageIntegrityFinding(
                    "index-missing",
                    "High",
                    monthKey,
                    "月库缺少采集记录/会话关联索引，跨月与履历查询可能退化为全表扫描"));
            }

            if (tables.Contains("CurveRecords"))
            {
                var columns = await ListColumnsAsync(connection, "CurveRecords", cancellationToken).ConfigureAwait(false);
                if (columns.Contains("RelativePath"))
                {
                    var paths = await QueryStringsAsync(connection,
                        """SELECT "RelativePath" FROM "CurveRecords" WHERE "RelativePath" IS NOT NULL AND "RelativePath" <> ''""",
                        cancellationToken).ConfigureAwait(false);
                    addCurves(paths.Count);
                    var missing = paths.Where(rel => !File.Exists(Path.Combine(_paths.CurvesDirectory, rel))).ToList();
                    if (missing.Count > 0)
                    {
                        findings.Add(new StorageIntegrityFinding(
                            "curve-file-missing",
                            "High",
                            monthKey,
                            $"发现 {missing.Count} 个曲线文件缺失（示例：{string.Join("、", missing.Take(3))}）"));
                    }
                }
            }

            if (tables.Contains("CollectRecords"))
            {
                var columns = await ListColumnsAsync(connection, "CollectRecords", cancellationToken).ConfigureAwait(false);
                if (columns.Contains("ArchivePath"))
                {
                    var paths = await QueryStringsAsync(connection,
                        """SELECT "ArchivePath" FROM "CollectRecords" WHERE "ArchivePath" IS NOT NULL AND "ArchivePath" <> ''""",
                        cancellationToken).ConfigureAwait(false);
                    addArchives(paths.Count);
                    var missing = paths.Where(rel => !File.Exists(Path.Combine(_paths.ArchiveDirectory, rel))).ToList();
                    if (missing.Count > 0)
                    {
                        findings.Add(new StorageIntegrityFinding(
                            "archive-file-missing",
                            "High",
                            monthKey,
                            $"发现 {missing.Count} 个原始归档文件缺失（示例：{string.Join("、", missing.Take(3))}）"));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            findings.Add(new StorageIntegrityFinding(
                "relation-check-error",
                "High",
                monthKey,
                $"月库关联完整性检查失败：{ex.Message}"));
        }
    }

    // ---------- 数据库维护 ----------

    public async Task<StorageMaintenanceExecution> RunMaintenanceAsync(
        bool dryRun = false,
        string trigger = "manual",
        CancellationToken cancellationToken = default)
    {
        var now = _clock.GetLocalNow().DateTime;
        var results = new List<StorageMaintenanceDatabaseResult>();
        var notes = new List<string>();
        if (!_options.IsWithinMaintenanceWindow(now))
        {
            notes.Add($"当前时间 {now:HH:mm} 不在低负载维护窗口 {_options.MaintenanceWindowStart}-{_options.MaintenanceWindowEnd} 内；仍继续执行本次{trigger}维护。");
        }

        IAsyncDisposable? lease = null;
        try
        {
            if (!dryRun && _barrier is not null)
            {
                lease = await _barrier.EnterWriteAsync(cancellationToken).ConfigureAwait(false);
                notes.Add("已获取数据维护写屏障，维护期间暂停写入。");
            }

            var targets = new List<(string Name, string Path)>();
            if (File.Exists(_paths.ConfigDbPath)) targets.Add(("config", _paths.ConfigDbPath));
            foreach (var month in _runtime.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderBy(x => x, StringComparer.Ordinal))
            {
                var path = _runtime.GetPath(month);
                if (File.Exists(path)) targets.Add((month, path));
            }

            foreach (var (name, path) in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = SizeOf(path) + SizeOf(path + "-wal") + SizeOf(path + "-shm");
                if (dryRun)
                {
                    results.Add(new StorageMaintenanceDatabaseResult(name, "dry-run", "dry-run", before, before));
                    continue;
                }

                try
                {
                    var connectionString = new SqliteConnectionStringBuilder
                    {
                        DataSource = path,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false
                    }.ToString();
                    await using var connection = new SqliteConnection(connectionString);
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    string checkpoint;
                    await using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                        checkpoint = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                            ? $"busy={reader.GetInt64(0)},log={reader.GetInt64(1)},checkpointed={reader.GetInt64(2)}"
                            : "ok";
                    }

                    await using (var optimize = connection.CreateCommand())
                    {
                        optimize.CommandText = "PRAGMA optimize";
                        await optimize.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
                {
                    notes.Add($"{name} 维护失败（可能被并发查询占用）：{ex.Message}");
                    results.Add(new StorageMaintenanceDatabaseResult(name, "failed", "skipped", before, before));
                    continue;
                }

                var after = SizeOf(path) + SizeOf(path + "-wal") + SizeOf(path + "-shm");
                results.Add(new StorageMaintenanceDatabaseResult(name, "ok", "ok", before, after));
            }

            if (!dryRun) _runtime.InvalidateQueryTotals();
            notes.Add($"检查 {targets.Count} 个数据库；低负载窗口 {_options.MaintenanceWindowStart}-{_options.MaintenanceWindowEnd}；周期 {_options.MaintenanceIntervalHours} 小时。");
        }
        finally
        {
            if (lease is not null) await lease.DisposeAsync().ConfigureAwait(false);
        }

        return new StorageMaintenanceExecution
        {
            ExecutedAt = now,
            DryRun = dryRun,
            Trigger = trigger,
            Databases = results,
            Notes = notes
        };
    }

    // ---------- 可选远程数据库能力报告 ----------

    public DatabaseProviderReport GetProviderReport()
    {
        var warnings = new List<string>();
        var providers = new List<DatabaseProviderCapability>
        {
            new("SQLite", _activeProvider == "SQLite", true, false, false,
                "WAL + synchronous=NORMAL + 按月分库；定期 wal_checkpoint(TRUNCATE) + PRAGMA optimize + VACUUM/备份",
                "默认单机方案，无需外部服务；保留月库、游标分页与自动归档。"),
            new("PostgreSQL", _activeProvider == "PostgreSQL", true, true, true,
                "VACUUM (ANALYZE) + pg_dump/pg_basebackup + WAL 归档；查询使用 keyset 游标分页",
                "已定义方言适配与维护/备份契约；需安装 Npgsql EF Provider 并在配置选择 PostgreSQL 后启用远端存储。"),
            new("SQL Server", _activeProvider == "SQL Server", true, true, true,
                "ALTER INDEX ... REORGANIZE/REBUILD + UPDATE STATISTICS + BACKUP DATABASE；查询使用 keyset 游标分页",
                "已定义方言适配与维护/备份契约；需安装 Microsoft.EntityFrameworkCore.SqlServer 后启用远端存储。")
        };

        var configuredRemote = _activeProvider is "PostgreSQL" or "SQL Server";
        if (configuredRemote)
        {
            warnings.Add($"已配置远程数据库提供程序 {_activeProvider}，但当前版本仍以 SQLite 月库为主存储；请确认已安装对应 EF Provider 并完成远端迁移后再切换。");
            if (string.IsNullOrWhiteSpace(_remoteConnectionString))
            {
                warnings.Add("远程数据库连接字符串为空（DataTrace:Database:ConnectionString）。");
            }
            else if (_activeProvider == "PostgreSQL" && !_remoteConnectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("PostgreSQL 连接字符串缺少 Host= 配置项。");
            }
            else if (_activeProvider == "SQL Server"
                     && !_remoteConnectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase)
                     && !_remoteConnectionString.Contains("Data Source=", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("SQL Server 连接字符串缺少 Server= / Data Source= 配置项。");
            }
        }
        else if (_activeProvider == "SQLite" && !string.IsNullOrWhiteSpace(_remoteConnectionString))
        {
            warnings.Add("已填写远程数据库连接字符串，但 DataTrace:Database:Provider 仍为 SQLite，远端配置尚未启用。");
        }

        return new DatabaseProviderReport(
            _activeProvider,
            configuredRemote
                ? (_remoteConnectionString.Length > 0 ? "远程连接字符串已配置（敏感信息已隐藏）" : "未配置")
                : $"SQLite 本地文件：{_paths.Root}",
            configuredRemote,
            providers,
            warnings);
    }

    // ---------- 归档清单与工具 ----------

    private string ResolveArchiveRoot()
    {
        if (string.IsNullOrWhiteSpace(_options.ArchiveDirectory))
        {
            return Path.Combine(_paths.Root, "storage-archive");
        }

        return Path.GetFullPath(Path.IsPathRooted(_options.ArchiveDirectory)
            ? _options.ArchiveDirectory
            : Path.Combine(_paths.Root, _options.ArchiveDirectory));
    }

    private ArchiveManifest LoadManifest(string archiveRoot)
    {
        var path = Path.Combine(archiveRoot, "archive-manifest.json");
        if (!File.Exists(path))
        {
            return new ArchiveManifest();
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ArchiveManifest>(json, ManifestJson) ?? new ArchiveManifest();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new ArchiveManifest();
        }
    }

    private static void SaveManifest(string archiveRoot, ArchiveManifest manifest)
    {
        Directory.CreateDirectory(archiveRoot);
        var path = Path.Combine(archiveRoot, "archive-manifest.json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, ManifestJson));
        File.Move(temp, path, overwrite: true);
    }

    private static long ExternalSpoolBytes(CancellationToken cancellationToken)
    {
        // 外部 spool 已在 StorageGovernanceService 构造外单独计入容量账本；这里不读取路径配置。
        cancellationToken.ThrowIfCancellationRequested();
        return 0;
    }

    private static string NormalizeProvider(string? provider)
    {
        var value = provider?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return "SQLite";
        if (value.Equals("PostgreSQL", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Postgres", StringComparison.OrdinalIgnoreCase)
            || value.Equals("Npgsql", StringComparison.OrdinalIgnoreCase))
            return "PostgreSQL";
        if (value.Equals("SqlServer", StringComparison.OrdinalIgnoreCase)
            || value.Equals("SQL Server", StringComparison.OrdinalIgnoreCase)
            || value.Equals("MSSQL", StringComparison.OrdinalIgnoreCase))
            return "SQL Server";
        return value;
    }

    private static int SeverityRank(string severity) => severity.ToUpperInvariant() switch
    {
        "CRITICAL" => 3,
        "HIGH" => 2,
        "MEDIUM" => 1,
        _ => 0
    };

    private static bool IsUnder(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !Path.IsPathRooted(relative);
    }

    private static IEnumerable<(string MonthKey, string Directory)> EnumerateMonthDirectories(string root)
    {
        foreach (var yearDir in Directory.EnumerateDirectories(root))
        {
            var year = Path.GetFileName(yearDir);
            if (year.Length != 4 || !year.All(char.IsAsciiDigit)) continue;
            foreach (var monthDir in Directory.EnumerateDirectories(yearDir))
            {
                var month = Path.GetFileName(monthDir);
                if (month.Length != 2 || !month.All(char.IsAsciiDigit)) continue;
                yield return (year + month, monthDir);
            }
        }
    }

    private static bool TryParseMonthEnd(string monthKey, out DateTime monthEnd)
    {
        monthEnd = default;
        if (!RuntimeDbFactory.IsValidMonthKey(monthKey)) return false;
        if (!int.TryParse(monthKey[..4], out var year) || !int.TryParse(monthKey[4..], out var month)
            || month is < 1 or > 12) return false;
        monthEnd = new DateTime(year, month, 1).AddMonths(1).AddSeconds(-1);
        return true;
    }

    private static async Task<HashSet<string>> ListTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "name" FROM sqlite_master WHERE type = 'table'""";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<HashSet<string>> ListColumnsAsync(SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> QueryStringsAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        var values = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0)) values.Add(reader.GetString(0));
        }

        return values;
    }

    private static long SizeOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static long PathSize(string path)
    {
        if (File.Exists(path)) return SizeOf(path);
        return Directory.Exists(path) ? SumDirectoryBytesSafe(path) : 0;
    }

    private static long SumDirectoryBytesSafe(string root)
    {
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                total += SizeOf(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 忽略无法枚举的子目录，保留已统计部分。
        }

        return total;
    }

    private static int CountFilesSafe(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static long SafeAdd(long left, long right)
    {
        if (right <= 0) return left;
        return left > long.MaxValue - right ? long.MaxValue : left + right;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return $"{value:0.##} {units[index]}";
    }

    private sealed class ArchiveManifest
    {
        public List<ArchiveManifestEntry> Months { get; set; } = [];
    }

    private sealed record ArchiveManifestEntry(
        string MonthKey,
        DateTime ArchivedAt,
        long Bytes,
        List<string> Items);
}
