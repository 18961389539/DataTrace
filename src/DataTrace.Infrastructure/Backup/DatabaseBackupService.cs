using System.Security.Cryptography;
using System.Text.Json;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataTrace.Infrastructure.Backup;

// 按职责拆成 partial 多文件：备份主流程本文件，文件与 SQLite 底层见 .Files.cs，
// 保留策略与状态持久化见 .Retention.cs。
public sealed partial class DatabaseBackupService : IDatabaseBackupService
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private static readonly TimeSpan CatchUpAge = TimeSpan.FromHours(24);

    private const int BackupFormatVersion = 2;

    private static readonly string[] DataDirectories = ["runtime", "curves", "archive", "audit-archive", "spool"];

    /// <summary>逻辑目录 → 实际来源目录：spool 可配置为独立故障缓存路径，但备份内仍按 spool/ 归档。</summary>
    private IReadOnlyList<(string Logical, string Source)> DataDirectorySources()
        =>
        [
            ("runtime", _paths.RuntimeDirectory),
            ("curves", _paths.CurvesDirectory),
            ("archive", _paths.ArchiveDirectory),
            ("audit-archive", _paths.AuditArchiveDirectory),
            ("spool", _paths.SpoolDirectory)
        ];

    private readonly DataRootPaths _paths;

    private readonly IOptionsMonitor<BackupOptions> _options;

    private readonly RuntimeDbFactory _runtime;

    private readonly IDataMaintenanceBarrier _maintenance;

    private readonly ILogger<DatabaseBackupService> _logger;

    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly object _statusGate = new();

    private readonly StatusState _state = new();

    public DatabaseBackupService(
        DataRootPaths paths,
        IOptionsMonitor<BackupOptions> options,
        RuntimeDbFactory runtime,
        IDataMaintenanceBarrier maintenance,
        ILogger<DatabaseBackupService> logger)
    {
        _paths = paths;
        _options = options;
        _runtime = runtime;
        _maintenance = maintenance;
        _logger = logger;
        TryLoadStatusFromDisk();
    }

    public BackupStatusSnapshot GetStatus()
    {
        var opts = _options.CurrentValue;
        var drill = ReadRestoreDrillSummary(_paths.Root);
        lock (_statusGate)
        {
            var currentRpo = _state.LastSuccessAt is { } last
                ? Math.Round(Math.Max(0, (DateTimeOffset.Now - last).TotalSeconds), 3)
                : (double?)null;
            return new BackupStatusSnapshot
            {
                Enabled = opts.Enabled,
                DailyTime = opts.DailyTime,
                BackupDirectory = opts.ResolveBackupDirectory(_paths.Root),
                RetentionDays = opts.RetentionDays,
                MaxBackups = opts.MaxBackups,
                LastSuccessAt = _state.LastSuccessAt,
                LastAttemptAt = _state.LastAttemptAt,
                LastSucceeded = _state.LastSucceeded,
                LastError = _state.LastError,
                LastBackupPath = _state.LastBackupPath,
                LastBackupBytes = _state.LastBackupBytes,
                LastFileCount = _state.LastFileCount,
                LastDatabaseCount = _state.LastDatabaseCount,
                LastVerifiedFileCount = _state.LastVerifiedFileCount,
                LastBackupFormatVersion = _state.LastBackupFormatVersion,
                NextScheduledAt = ComputeNextScheduled(opts),
                LastSuccessfulRestoreDrillAt = drill.LastSuccessAt,
                LastRestoreDrillAt = drill.LatestAt,
                LastRestoreDrillSuccess = drill.LatestSuccess,
                LastRestoreDrillRtoSeconds = drill.LatestRtoSeconds,
                LastRestoreDrillRpoSeconds = drill.LatestRpoSeconds,
                CurrentRpoSeconds = currentRpo,
                MaxRpoSeconds = opts.MaxRpoSeconds > 0 ? opts.MaxRpoSeconds : 86400,
                MaxRtoSeconds = opts.MaxRtoSeconds > 0 ? opts.MaxRtoSeconds : 300
            };
        }
    }

    private static (
        DateTimeOffset? LastSuccessAt,
        DateTimeOffset? LatestAt,
        bool? LatestSuccess,
        double? LatestRtoSeconds,
        double? LatestRpoSeconds) ReadRestoreDrillSummary(string dataRoot)
    {
        static (bool? Success, DateTimeOffset? FinishedAt, double? Rto, double? Rpo) TryRead(string path)
        {
            if (!File.Exists(path)) return (null, null, null, null);
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                bool? success = root.TryGetProperty("success", out var s) && (s.ValueKind == JsonValueKind.True || s.ValueKind == JsonValueKind.False)
                    ? s.GetBoolean()
                    : null;
                DateTimeOffset? finished = root.TryGetProperty("finishedAt", out var f) && f.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(f.GetString(), out var parsed)
                    ? parsed
                    : null;
                double? rto = root.TryGetProperty("rtoSeconds", out var rtoEl) && rtoEl.ValueKind == JsonValueKind.Number
                    ? rtoEl.GetDouble()
                    : null;
                double? rpo = root.TryGetProperty("rpoSeconds", out var rpoEl) && rpoEl.ValueKind == JsonValueKind.Number
                    ? rpoEl.GetDouble()
                    : null;
                return (success, finished, rto, rpo);
            }
            catch
            {
                return (null, null, null, null);
            }
        }

        var dir = Path.Combine(dataRoot, "restore-drills");
        var latest = TryRead(Path.Combine(dir, "latest-report.json"));
        var lastSuccess = TryRead(Path.Combine(dir, "last-success-report.json"));
        var lastSuccessAt = lastSuccess.FinishedAt ?? (latest.Success == true ? latest.FinishedAt : null);
        return (lastSuccessAt, latest.FinishedAt, latest.Success, latest.Rto, latest.Rpo);
    }

    public bool NeedsCatchUpBackup()
    {
        if (!_options.CurrentValue.Enabled)
        {
            return false;
        }

        lock (_statusGate)
        {
            if (_state.LastSuccessAt is null)
            {
                return true;
            }

            return DateTimeOffset.Now - _state.LastSuccessAt.Value >= CatchUpAge;
        }
    }

    public async Task<BackupRunResult> RunBackupAsync(CancellationToken cancellationToken = default)
    {
        var backupTaskId = Guid.NewGuid().ToString("N");
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return new BackupRunResult
            {
                Success = false,
                Error = "已有备份任务在执行，请稍后再试",
                BackupTaskId = backupTaskId,
                StartedAt = DateTimeOffset.Now,
                FinishedAt = DateTimeOffset.Now
            };
        }

        var started = DateTimeOffset.Now;
        string? incompleteSet = null;
        try
        {
            await using var maintenanceLease = await _maintenance.EnterWriteAsync(cancellationToken).ConfigureAwait(false);
            var opts = _options.CurrentValue;
            var backupRoot = opts.ResolveBackupDirectory(_paths.Root);
            Directory.CreateDirectory(backupRoot);

            var stamp = started.ToLocalTime().ToString("yyyy-MM-dd_HHmm");
            var setDir = Path.Combine(backupRoot, stamp);
            var unique = setDir;
            for (var i = 1; Directory.Exists(unique); i++)
            {
                unique = $"{setDir}_{i}";
            }

            incompleteSet = Path.Combine(backupRoot, $".incomplete-{Guid.NewGuid():N}");
            Directory.CreateDirectory(incompleteSet);
            foreach (var directory in DataDirectories)
            {
                Directory.CreateDirectory(Path.Combine(incompleteSet, directory));
            }

            var sources = DiscoverSqliteFiles();
            if (!sources.Any(source => string.Equals(source.LogicalName, "config.db", StringComparison.OrdinalIgnoreCase)))
            {
                const string emptyMsg = "缺少必需的配置数据库 config.db；不能创建可恢复备份";
                _logger.LogWarning("{Error}", emptyMsg);
                TryDeleteSet(incompleteSet);
                incompleteSet = null;
                PersistStatus(started, false, emptyMsg, null, 0, 0, 0, 0);
                return new BackupRunResult
                {
                    Success = false,
                    Error = emptyMsg,
                    BackupTaskId = backupTaskId,
                    StartedAt = started,
                    FinishedAt = DateTimeOffset.Now,
                    BackupPath = null
                };
            }

            var files = new List<BackupFileInfo>();
            long total = 0;
            foreach (var src in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destPath = ResolveChildPath(incompleteSet, src.LogicalName);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                await BackupSqliteOnlineAsync(src.FullPath, destPath, cancellationToken).ConfigureAwait(false);

                var (ok, detail) = await QuickCheckAsync(destPath, cancellationToken).ConfigureAwait(false);
                var sha = await Sha256FileAsync(destPath, cancellationToken).ConfigureAwait(false);
                var len = new FileInfo(destPath).Length;
                total += len;
                var generatedAt = DateTimeOffset.Now;
                files.Add(new BackupFileInfo
                {
                    FileName = src.LogicalName.Replace('\\', '/'),
                    Kind = "sqlite",
                    Category = ClassifySqliteCategory(src.LogicalName),
                    DatabaseMonth = DeriveDatabaseMonth(src.LogicalName),
                    GeneratedAt = generatedAt,
                    SizeBytes = len,
                    Sha256 = sha,
                    IntegrityOk = ok,
                    IntegrityDetail = detail
                });

                if (!ok)
                {
                    var err = $"完整性校验失败: {src.LogicalName}: {detail}";
                    _logger.LogError("{Error}", err);
                    TryDeleteSet(incompleteSet);
                    incompleteSet = null;
                    PersistStatus(started, false, err, null, total, files.Count, sources.Count, files.Count(f => f.IntegrityOk));
                    return new BackupRunResult
                    {
                        Success = false,
                        Error = err,
                        BackupTaskId = backupTaskId,
                        StartedAt = started,
                        FinishedAt = DateTimeOffset.Now,
                        BackupPath = null,
                        TotalBytes = total,
                        DatabaseCount = sources.Count,
                        VerifiedFileCount = files.Count(f => f.IntegrityOk),
                        Files = files
                    };
                }
            }

            foreach (var (directory, sourceDirectory) in DataDirectorySources())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(sourceDirectory))
                {
                    continue;
                }

                foreach (var sourcePath in EnumerateDataFiles(sourceDirectory, directory, opts.ResolveBackupDirectory(_paths.Root)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 逻辑名按“逻辑目录/来源内相对路径”生成：spool 配置在数据根外时仍归档为 spool/...。
                    var relativeInSource = Path.GetRelativePath(sourceDirectory, sourcePath).Replace('\\', '/');
                    var logicalName = $"{directory}/{relativeInSource}";
                    var destination = ResolveChildPath(incompleteSet, logicalName);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    var (length, sha) = await CopyAndHashAsync(sourcePath, destination, cancellationToken).ConfigureAwait(false);
                    total += length;
                    var generatedAt = DateTimeOffset.Now;
                    files.Add(new BackupFileInfo
                    {
                        FileName = logicalName,
                        Kind = "file",
                        Category = ClassifyDataCategory(logicalName),
                        DatabaseMonth = DeriveDatabaseMonth(logicalName),
                        GeneratedAt = generatedAt,
                        SizeBytes = length,
                        Sha256 = sha,
                        IntegrityOk = true,
                        IntegrityDetail = "sha256"
                    });
                }
            }

            // 客户配置（customer.json）：通常位于部署内容根，也可能被运维放到 DataRoot。
            var customerConfigFiles = new List<string>();
            foreach (var configSource in DiscoverCustomerConfigFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = ResolveChildPath(incompleteSet, configSource.LogicalName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var (length, sha) = await CopyAndHashAsync(configSource.FullPath, destination, cancellationToken).ConfigureAwait(false);
                total += length;
                customerConfigFiles.Add(configSource.LogicalName);
                files.Add(new BackupFileInfo
                {
                    FileName = configSource.LogicalName,
                    Kind = "customer-config",
                    Category = "customer-config",
                    GeneratedAt = DateTimeOffset.Now,
                    SizeBytes = length,
                    Sha256 = sha,
                    IntegrityOk = true,
                    IntegrityDetail = "sha256"
                });
            }

            var verifiedCount = files.Count(file => file.IntegrityOk);
            var versionInfo = ResolveVersionInfo();
            var stagedConfigPath = ResolveChildPath(incompleteSet, "config.db");
            var configMetadata = await ReadConfigMetadataAsync(stagedConfigPath, cancellationToken).ConfigureAwait(false);
            var databaseMonths = sources
                .Select(source => DeriveDatabaseMonth(source.LogicalName))
                .Where(month => !string.IsNullOrEmpty(month))
                .Select(month => month!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(month => month, StringComparer.Ordinal)
                .ToList();
            var runtimeSchemaVersions = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                var month = DeriveDatabaseMonth(source.LogicalName);
                if (month is null)
                {
                    continue;
                }

                var destPath = ResolveChildPath(incompleteSet, source.LogicalName);
                var schemaVersion = await ReadRuntimeSchemaVersionAsync(destPath, cancellationToken).ConfigureAwait(false);
                if (schemaVersion is { } version)
                {
                    runtimeSchemaVersions[month] = version;
                }
            }

            var spoolFiles = files.Where(f => string.Equals(f.Category, "spool", StringComparison.OrdinalIgnoreCase)).ToList();
            var metadata = await BuildBackupMetadataAsync(
                stagedConfigPath,
                configMetadata.Version,
                configMetadata.SchemaVersion,
                sources,
                incompleteSet,
                runtimeSchemaVersions,
                cancellationToken).ConfigureAwait(false);

            var finishedAt = DateTimeOffset.Now;
            var manifest = new BackupManifestDocument
            {
                FormatVersion = BackupFormatVersion,
                BackupType = "full-data",
                Complete = true,
                AppVersion = versionInfo.AppVersion,
                SoftwareVersion = versionInfo.SoftwareVersion,
                BuildCommit = versionInfo.BuildCommit,
                ConfigVersion = configMetadata.Version,
                ConfigSchemaVersion = configMetadata.SchemaVersion,
                BackupTaskId = backupTaskId,
                GeneratedAt = finishedAt.ToString("o"),
                CreatedAt = started.ToString("o"),
                FinishedAt = finishedAt.ToString("o"),
                DataRoot = _paths.Root,
                Roots = new[] { "config.db" }.Concat(DataDirectories).ToList(),
                ExternalSpoolDirectory = _paths.IsSpoolExternal ? _paths.SpoolDirectory : null,
                DatabaseMonths = databaseMonths,
                CustomerConfigFiles = customerConfigFiles,
                RuntimeSchemaVersions = runtimeSchemaVersions,
                ConfigMonthMapping = metadata.Mapping,
                SpoolIncluded = true,
                SpoolFileCount = spoolFiles.Count,
                SpoolBytes = spoolFiles.Sum(f => f.SizeBytes),
                MesOutboxIncluded = metadata.MesOutboxIncluded,
                MesOutboxTotalCount = metadata.MesOutboxTotalCount,
                MesOutboxPendingCount = metadata.MesOutboxPendingCount,
                MesOutboxDeadLetterCount = metadata.MesOutboxDeadLetterCount,
                CurveReferenceCount = metadata.CurveReferenceCount,
                ArchiveReferenceCount = metadata.ArchiveReferenceCount,
                ReferenceIntegrityOk = metadata.ReferenceIntegrityOk,
                Files = files.Select(f => new BackupManifestFile
                {
                    File = f.FileName,
                    Kind = f.Kind,
                    Category = f.Category ?? "",
                    SizeBytes = f.SizeBytes,
                    Sha256 = f.Sha256,
                    Integrity = f.IntegrityOk ? "ok" : (f.IntegrityDetail ?? "failed"),
                    GeneratedAt = (f.GeneratedAt ?? finishedAt).ToString("o"),
                    DatabaseMonth = f.DatabaseMonth
                }).ToList()
            };
            var signingKey = BackupSigningKeyResolver.ResolveCurrent(opts, _logger);
            if (signingKey is null)
            {
                _logger.LogWarning("未配置备份签名密钥，清单已降级为 sha256-digest 完整性摘要");
            }
            manifest.Signature = BackupManifestSigner.Sign(manifest, signingKey, finishedAt);
            await File.WriteAllTextAsync(
                Path.Combine(incompleteSet, "manifest.json"),
                JsonSerializer.Serialize(manifest, ManifestJsonOpts),
                cancellationToken).ConfigureAwait(false);

            // Publish only a complete, verified set; restore -Latest ignores incomplete staging folders.
            Directory.Move(incompleteSet, unique);
            incompleteSet = null;
            var deletedSets = ApplyRetention(backupRoot, opts, unique);

            PersistStatus(started, true, null, unique, total, files.Count, sources.Count, verifiedCount);
            _logger.LogInformation(
                "全量数据备份成功：{Path}，{DatabaseCount} 个数据库，{FileCount} 个文件，{Bytes} 字节，清理旧备份集 {Deleted}",
                unique, sources.Count, files.Count, total, deletedSets);

            return new BackupRunResult
            {
                Success = true,
                BackupTaskId = backupTaskId,
                StartedAt = started,
                FinishedAt = finishedAt,
                BackupPath = unique,
                TotalBytes = total,
                DatabaseCount = sources.Count,
                VerifiedFileCount = verifiedCount,
                Files = files,
                DeletedBackupSets = deletedSets
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "全量数据备份失败");
            TryDeleteSet(incompleteSet);
            PersistStatus(started, false, ex.Message, null, 0, 0, 0, 0);
            return new BackupRunResult
            {
                Success = false,
                Error = ex.Message,
                BackupTaskId = backupTaskId,
                StartedAt = started,
                FinishedAt = DateTimeOffset.Now
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class StatusState
    {
        public DateTimeOffset? LastSuccessAt { get; set; }
        public DateTimeOffset? LastAttemptAt { get; set; }
        public bool? LastSucceeded { get; set; }
        public string? LastError { get; set; }
        public string? LastBackupPath { get; set; }
        public long LastBackupBytes { get; set; }
        public int LastFileCount { get; set; }
        public int LastDatabaseCount { get; set; }
        public int LastVerifiedFileCount { get; set; }
        public int LastBackupFormatVersion { get; set; }
    }
}

