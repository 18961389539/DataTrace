using System.Text.Json;
using DataTrace.Application.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace DataTrace.Infrastructure.Persistence;

public sealed class RuntimeDbFactory
{
    private sealed record QueryTotal(int Total, DateTime CachedAt, long Generation);
    private sealed class QuarantineManifest
    {
        public string Id { get; set; } = "";
        public string MonthKey { get; set; } = "";
        public DateTime QuarantinedAt { get; set; }
        public string Reason { get; set; } = "";
        public List<string> Files { get; set; } = [];
        public DateTime? RestoredAt { get; set; }
        public string? RestoredFrom { get; set; }
    }

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = true };
    private readonly ConcurrentDictionary<string, QueryTotal> _queryTotals = new(StringComparer.Ordinal);
    private readonly object _queryCacheGate = new();
    private long _queryGeneration;
    private readonly string _queryScopeId = Guid.NewGuid().ToString("N");
    private readonly string _root;
    private readonly string _quarantineRoot;
    private readonly string _archiveRoot;
    private readonly ILogger<RuntimeDbFactory>? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _ensured = new(StringComparer.OrdinalIgnoreCase);

    internal long QueryGeneration => Interlocked.Read(ref _queryGeneration);
    internal string QueryScopeId => _queryScopeId;

    internal bool TryGetQueryTotal(string key, long generation, TimeSpan ttl, out int total)
    {
        lock (_queryCacheGate)
        {
            if (generation == QueryGeneration
                && _queryTotals.TryGetValue(key, out var cached)
                && cached.Generation == generation
                && DateTime.UtcNow - cached.CachedAt <= ttl)
            {
                total = cached.Total;
                return true;
            }

            _queryTotals.TryRemove(key, out _);
            total = 0;
            return false;
        }
    }

    internal void CacheQueryTotal(string key, int total, long generation, TimeSpan ttl, int maximumEntries)
    {
        lock (_queryCacheGate)
        {
            if (generation != QueryGeneration) return;
            var now = DateTime.UtcNow;
            _queryTotals[key] = new QueryTotal(total, now, generation);
            if (_queryTotals.Count <= maximumEntries) return;

            foreach (var stale in _queryTotals.Where(pair => pair.Value.Generation != generation
                                                              || now - pair.Value.CachedAt > ttl)
                         .Select(pair => pair.Key).ToArray())
                _queryTotals.TryRemove(stale, out _);
            while (_queryTotals.Count > maximumEntries)
            {
                var oldest = _queryTotals.OrderBy(pair => pair.Value.CachedAt).FirstOrDefault();
                if (oldest.Key is null) break;
                _queryTotals.TryRemove(oldest.Key, out _);
            }
        }
    }

    internal void InvalidateQueryTotals()
    {
        lock (_queryCacheGate)
        {
            Interlocked.Increment(ref _queryGeneration);
            _queryTotals.Clear();
        }
    }

    public RuntimeDbFactory(string root, ILogger<RuntimeDbFactory>? logger = null, string? archiveRoot = null)
    {
        _root = root;
        _quarantineRoot = Path.Combine(root, "quarantine");
        _archiveRoot = string.IsNullOrWhiteSpace(archiveRoot)
            ? Path.Combine(Path.GetDirectoryName(root) ?? root, "archive", "runtime")
            : archiveRoot;
        _logger = logger;
        Directory.CreateDirectory(_root);
    }

    /// <summary>
    /// 只读读取配置库中的固定业务时区 ID，供直接构造的运行时存储/清单复用；
    /// 配置库不存在、尚未迁移或读取失败时返回 null（调用方回落旧安装环境宿主时区）。
    /// </summary>
    public string? ReadConfiguredBusinessTimeZoneId()
    {
        try
        {
            var configPath = Path.Combine(Path.GetDirectoryName(_root) ?? _root, "config.db");
            if (!File.Exists(configPath))
            {
                return null;
            }

            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = configPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """SELECT "BusinessTimeZoneId" FROM "SystemSettings" LIMIT 1""";
            return Convert.ToString(command.ExecuteScalar());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>损坏月库的隔离根目录；隔离记录以子目录 + manifest.json 表达，不参与正常月库枚举。</summary>
    public string QuarantineRoot => _quarantineRoot;

    /// <summary>归档月库根目录；归档层月库以只读模式打开，仍支持追溯与审计。</summary>
    public string ArchiveRoot => _archiveRoot;

    public string GetArchivedPath(string monthKey) => Path.Combine(_archiveRoot, $"data_{monthKey}.db");

    public bool IsArchivedMonth(string monthKey)
    {
        if (!IsValidMonthKey(monthKey)) return false;
        var activePath = GetPath(monthKey);
        if (File.Exists(activePath))
        {
            return (File.GetAttributes(activePath) & FileAttributes.ReadOnly) != 0;
        }

        return File.Exists(GetArchivedPath(monthKey));
    }

    /// <summary>以 SQLite 只读模式（Mode=ReadOnly + PRAGMA query_only=ON）打开月库，防止归档数据被意外写入或加锁。</summary>
    public RuntimeDbContext OpenReadOnly(string monthKey)
    {
        if (!IsValidMonthKey(monthKey))
        {
            throw new ArgumentException($"非法月份库键：{monthKey}", nameof(monthKey));
        }

        var activePath = GetPath(monthKey);
        var path = File.Exists(activePath) ? activePath : GetArchivedPath(monthKey);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"月库文件不存在：{monthKey}", path);
        }

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = true
        }.ToString();
        var options = new DbContextOptionsBuilder<RuntimeDbContext>()
            .UseSqlite(connStr)
            .Options;
        var ctx = new RuntimeDbContext(options);
        try
        {
            if (!HasSqliteHeader(path))
            {
                ctx.Dispose();
                var quarantine = QuarantineMonth(monthKey, "月份库文件头无效（非 SQLite 数据库）");
                throw new MonthDatabaseCorruptException(
                    monthKey,
                    quarantine.Id,
                    new InvalidDataException($"月份库 {monthKey} 文件头无效，已自动隔离。"));
            }

            ctx.Database.ExecuteSqlRaw("PRAGMA query_only = ON;");
            return ctx;
        }
        catch
        {
            ctx.Dispose();
            throw;
        }
    }

    /// <summary>查询专用打开入口：归档月库自动使用只读模式，热库正常打开。</summary>
    public RuntimeDbContext OpenForQuery(string monthKey)
        => IsArchivedMonth(monthKey) ? OpenReadOnly(monthKey) : Open(monthKey);

    public IReadOnlyList<string> ListMonthKeys(bool includeArchived)
    {
        var keys = new HashSet<string>(ListMonthKeys(), StringComparer.Ordinal);
        if (includeArchived && Directory.Exists(_archiveRoot))
        {
            foreach (var f in Directory.GetFiles(_archiveRoot, "data_*.db"))
            {
                var key = Path.GetFileNameWithoutExtension(f)["data_".Length..];
                if (IsValidMonthKey(key))
                {
                    keys.Add(key);
                }
            }
        }

        return keys.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    public static string MonthKey(DateTime time) => time.ToString("yyyyMM");

    /// <summary>
    /// 月库键只有 yyyyMM 一种合法形状。它会被直接拼进文件名，而明细页的月库键来自路由参数，
    /// 形状不对时一律当"库不存在"：不能让 "..\..\data_202609" 这类键拐去打开别的文件。
    /// </summary>
    public static bool IsValidMonthKey(string? monthKey)
        => monthKey is { Length: 6 } && monthKey.All(char.IsAsciiDigit);

    public static IEnumerable<string> MonthsInRange(DateTime from, DateTime to)
    {
        var cursor = new DateTime(from.Year, from.Month, 1);
        var end = new DateTime(to.Year, to.Month, 1);
        while (cursor <= end)
        {
            yield return cursor.ToString("yyyyMM");
            cursor = cursor.AddMonths(1);
        }
    }

    public string GetPath(string monthKey) => Path.Combine(_root, $"data_{monthKey}.db");

    public bool Exists(string monthKey) => IsValidMonthKey(monthKey) && File.Exists(GetPath(monthKey));

    public RuntimeDbContext Open(string monthKey)
    {
        if (!IsValidMonthKey(monthKey))
        {
            throw new ArgumentException($"非法月份库键：{monthKey}", nameof(monthKey));
        }

        Directory.CreateDirectory(_root);
        var path = GetPath(monthKey);
        var options = new DbContextOptionsBuilder<RuntimeDbContext>()
            .UseSqlite($"Data Source={path}")
            .Options;
        var ctx = new RuntimeDbContext(options);
        try
        {
            if (IsEnsured(monthKey) && File.Exists(path) && !HasSqliteHeader(path))
            {
                ctx.Dispose();
                var quarantine = QuarantineMonth(monthKey, "月份库文件头无效（非 SQLite 数据库）");
                throw new MonthDatabaseCorruptException(
                    monthKey,
                    quarantine.Id,
                    new InvalidDataException("月份库文件头无效"));
            }

            EnsureCreated(monthKey, ctx);
            return ctx;
        }
        catch (Exception ex) when (SqliteResilience.IsCorruption(ex))
        {
            ctx.Dispose();
            MonthQuarantineInfo? quarantine = null;
            try
            {
                quarantine = QuarantineMonth(monthKey, ex.Message);
            }
            catch (Exception quarantineError)
            {
                _logger?.LogError(quarantineError, "月份库 {MonthKey} 损坏且隔离失败", monthKey);
            }

            throw new MonthDatabaseCorruptException(monthKey, quarantine?.Id, ex);
        }
        catch
        {
            ctx.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 把一个损坏的月份库连同 WAL/SHM 侧车移入隔离目录并写 manifest。
    /// 隔离后 <see cref="ListMonthKeys"/> 不再返回该月，跨月查询会把该月列入不可用清单。
    /// </summary>
    public MonthQuarantineInfo QuarantineMonth(string monthKey, string reason)
    {
        if (!IsValidMonthKey(monthKey))
        {
            throw new ArgumentException($"非法月份库键：{monthKey}", nameof(monthKey));
        }

        var path = GetPath(monthKey);
        ClearConnectionPools(path);
        Directory.CreateDirectory(_quarantineRoot);
        var now = DateTime.Now;
        var id = $"{now:yyyyMMdd_HHmmssfff}_{monthKey}_{Guid.NewGuid():N}"[..(18 + 1 + 6 + 1 + 8)];
        var directory = Path.Combine(_quarantineRoot, id);
        Directory.CreateDirectory(directory);
        var moved = new List<string>();
        foreach (var (file, name) in new[]
                 {
                     (path, Path.GetFileName(path)),
                     (path + "-wal", Path.GetFileName(path) + "-wal"),
                     (path + "-shm", Path.GetFileName(path) + "-shm")
                 })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var destination = Path.Combine(directory, name);
            File.Move(file, destination);
            moved.Add(name);
        }

        var manifest = new QuarantineManifest
        {
            Id = id,
            MonthKey = monthKey,
            QuarantinedAt = now,
            Reason = string.IsNullOrWhiteSpace(reason) ? "月份库损坏" : reason,
            Files = moved
        };
        File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(manifest, ManifestJson));
        lock (_ensured)
        {
            _ensured.Remove(monthKey);
        }

        InvalidateQueryTotals();
        PersistenceMetrics.RecordQuarantine(monthKey);
        _logger?.LogError(
            "月份库 {MonthKey} 已损坏并隔离到 {QuarantineDirectory}（原因：{Reason}）；请从备份恢复",
            monthKey, directory, manifest.Reason);
        return ToInfo(manifest);
    }

    public IReadOnlyList<MonthQuarantineInfo> ListQuarantined(bool includeRestored = false)
    {
        if (!Directory.Exists(_quarantineRoot))
        {
            return [];
        }

        var items = new List<MonthQuarantineInfo>();
        foreach (var directory in Directory.GetDirectories(_quarantineRoot))
        {
            var manifestPath = Path.Combine(directory, "manifest.json");
            try
            {
                var manifest = File.Exists(manifestPath)
                    ? JsonSerializer.Deserialize<QuarantineManifest>(File.ReadAllText(manifestPath))
                    : null;
                if (manifest is null)
                {
                    continue;
                }

                if (!includeRestored && manifest.RestoredAt is not null)
                {
                    continue;
                }

                items.Add(ToInfo(manifest));
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "读取隔离记录失败：{Directory}", directory);
            }
        }

        return items.OrderByDescending(x => x.QuarantinedAt).ToList();
    }

    internal void MarkQuarantineRestored(string quarantineId, DateTime restoredAt, string backupSource)
    {
        var directory = Path.Combine(_quarantineRoot, quarantineId);
        var manifestPath = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return;
        }

        var manifest = JsonSerializer.Deserialize<QuarantineManifest>(File.ReadAllText(manifestPath));
        if (manifest is null)
        {
            return;
        }

        manifest.RestoredAt = restoredAt;
        manifest.RestoredFrom = backupSource;
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, ManifestJson));
    }

    /// <summary>清理指定月库文件的连接池并删除 WAL/SHM 侧车；恢复前用于断开占用。</summary>
    internal void ClearMonthPoolsAndSidecars(string monthKey)
    {
        var path = GetPath(monthKey);
        ClearConnectionPools(path);
        foreach (var side in new[] { path + "-wal", path + "-shm" })
        {
            try
            {
                if (File.Exists(side))
                {
                    File.Delete(side);
                }
            }
            catch (IOException)
            {
                // 侧车删除失败不阻断恢复；打开时 SQLite 会自行处理。
            }
        }
    }

    internal void ForgetEnsured(string monthKey)
    {
        lock (_ensured)
        {
            _ensured.Remove(monthKey);
        }

        InvalidateQueryTotals();
    }

    private bool IsEnsured(string monthKey)
    {
        lock (_ensured)
        {
            return _ensured.Contains(monthKey);
        }
    }

    private static bool HasSqliteHeader(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> header = stackalloc byte[16];
            var read = stream.Read(header);
            return read == 16 && header.SequenceEqual("SQLite format 3\0"u8);
        }
        catch (IOException)
        {
            return true; // 读取失败交给后续 SQLite 错误分类，不在这里误判为损坏
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void ClearConnectionPools(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        SqliteConnection.ClearPool(connection);
    }

    private static MonthQuarantineInfo ToInfo(QuarantineManifest manifest)
        => new(manifest.Id, manifest.MonthKey, manifest.QuarantinedAt, manifest.Reason, manifest.RestoredAt, manifest.RestoredFrom);

    public async Task ApplyPragmasAsync(RuntimeDbContext ctx, CancellationToken cancellationToken = default)
    {
        await ctx.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await ctx.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        await ctx.Database.ExecuteSqlRawAsync("PRAGMA synchronous=NORMAL;", cancellationToken).ConfigureAwait(false);
    }

    private void EnsureCreated(string monthKey, RuntimeDbContext ctx)
    {
        lock (_ensured)
        {
            if (_ensured.Contains(monthKey))
            {
                return;
            }
        }

        _gate.Wait();
        try
        {
            lock (_ensured)
            {
                if (_ensured.Contains(monthKey))
                {
                    return;
                }
            }

            ctx.Database.Migrate();
            RuntimeSchema.Upgrade(ctx);
            ctx.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
            ctx.Database.ExecuteSqlRaw("PRAGMA synchronous=NORMAL;");
            RuntimeSchema.Upgrade(ctx);
            PersistenceSchemaGuard.EnsureRuntimeCurrent(ctx, monthKey);
            lock (_ensured)
            {
                _ensured.Add(monthKey);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<string> ListMonthKeys()
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        return Directory.GetFiles(_root, "data_*.db")
            .Select(f => Path.GetFileNameWithoutExtension(f)["data_".Length..])
            .OrderBy(x => x)
            .ToList();
    }

    public void DeleteMonth(string monthKey)
    {
        var path = GetPath(monthKey);
        // SQLite pools keep native handles after DbContext disposal. Clear only this month's
        // pool so the database and its WAL sidecars can be deleted on Windows without
        // disrupting connections to other retained months.
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            SqliteConnection.ClearPool(connection);
        }

        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = suffix == "" ? path : path + suffix;
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }

        lock (_ensured)
        {
            _ensured.Remove(monthKey);
        }
    }
}
