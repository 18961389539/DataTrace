using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataTrace.Infrastructure.Backup;

/// <summary>
/// 恢复演练：把备份集恢复到隔离目录，跑迁移、只读检查、关键查询与外部文件一致性校验，
/// 输出含 RPO / RTO / 失败原因 / 数据条数的恢复报告。全程不接触生产数据目录。
/// </summary>
public sealed class RestoreDrillService : IRestoreDrillService
{
    private static readonly JsonSerializerOptions ReportJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly DataRootPaths _paths;
    private readonly IOptionsMonitor<BackupOptions> _options;
    private readonly ILogger<RestoreDrillService> _logger;

    public RestoreDrillService(
        DataRootPaths paths,
        IOptionsMonitor<BackupOptions> options,
        ILogger<RestoreDrillService> logger)
    {
        _paths = paths;
        _options = options;
        _logger = logger;
    }

    public async Task<RestoreDrillReport> RunAsync(
        RestoreDrillRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        request ??= new RestoreDrillRequest();
        var started = DateTimeOffset.Now;
        var drillId = $"{started:yyyyMMdd_HHmmssfff}_{Guid.NewGuid():N}";
        var isolatedDirectory = string.IsNullOrWhiteSpace(request.IsolatedDataDirectory)
            ? Path.Combine(_paths.Root, "restore-drills", drillId)
            : Path.IsPathRooted(request.IsolatedDataDirectory)
                ? Path.GetFullPath(request.IsolatedDataDirectory)
                : Path.GetFullPath(Path.Combine(_paths.Root, request.IsolatedDataDirectory));
        var steps = new List<RestoreDrillStep>();
        var months = new List<RestoredMonthCounts>();
        var readOnlyConnections = new List<(string Label, SqliteConnection Connection)>();

        string backupSetPath = "";
        BackupManifestDocument? manifest = null;
        string? failureReason = null;
        DateTimeOffset? backupFinishedAt = null;
        long restoredCollect = 0;
        long restoredSessions = 0;
        long restoredCurves = 0;
        long restoredProducts = 0;
        long restoredTagValues = 0;
        long restoredStations = 0;
        long restoredTags = 0;
        long verifiedCurveFiles = 0;
        long verifiedArchiveFiles = 0;
        long missingOrCorruptFiles = 0;
        var externalConsistent = false;
        var orphanFiles = 0;
        var missingFiles = 0;
        var corruptedFiles = 0;
        var backupFileCount = 0;
        long backupSizeBytes = 0;
        var signatureVerified = false;
        var signatureAlgorithm = "";
        var signatureDetail = "";
        var configMonthMappingVerified = false;
        var spoolIncluded = false;
        var spoolFileCount = 0;
        var mesOutboxIncluded = false;
        long mesOutboxTotalCount = 0;
        long mesOutboxPendingCount = 0;
        long mesOutboxDeadLetterCount = 0;
        var traceabilityChainVerified = false;
        var traceabilityChainDetail = "";

        async Task<bool> ExecuteStepAsync(string name, Func<Task<(bool Ok, string Detail)>> action)
        {
            if (failureReason is not null)
            {
                return false;
            }

            var watch = Stopwatch.StartNew();
            try
            {
                var (ok, detail) = await action().ConfigureAwait(false);
                watch.Stop();
                steps.Add(new RestoreDrillStep(name, ok, detail, watch.Elapsed.TotalMilliseconds));
                if (!ok)
                {
                    failureReason ??= $"步骤 {name} 失败：{detail}";
                }

                return ok;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                watch.Stop();
                steps.Add(new RestoreDrillStep(name, false, ex.Message, watch.Elapsed.TotalMilliseconds));
                failureReason ??= $"步骤 {name} 异常：{ex.Message}";
                return false;
            }
        }

        try
        {
            // 1. 创建隔离数据目录
            await ExecuteStepAsync("create-isolated-directory", async () =>
            {
                if (PathsEqual(isolatedDirectory, _paths.Root))
                {
                    return (false, "隔离目录不能与生产数据根目录相同");
                }

                if (Directory.Exists(isolatedDirectory)
                    && Directory.EnumerateFileSystemEntries(isolatedDirectory).Any())
                {
                    return (false, $"隔离目录非空：{isolatedDirectory}");
                }

                Directory.CreateDirectory(isolatedDirectory);
                await Task.CompletedTask;
                return (true, $"已创建隔离数据目录：{isolatedDirectory}");
            }).ConfigureAwait(false);

            // 2. 定位备份集、校验清单并恢复文件
            await ExecuteStepAsync("restore-backup", async () =>
            {
                var resolved = ResolveBackupSetPath(request.BackupSetPath);
                if (resolved is null)
                {
                    return (false, "未找到可用备份集（需要包含完整 manifest.json 的备份目录）");
                }

                backupSetPath = resolved;
                var manifestPath = Path.Combine(resolved, "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    return (false, "备份集缺少 manifest.json");
                }

                BackupManifestDocument? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize<BackupManifestDocument>(
                        await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false),
                        DatabaseBackupService.ManifestJsonOpts);
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    return (false, $"manifest.json 无法解析：{ex.Message}");
                }

                if (parsed is null)
                {
                    return (false, "manifest.json 为空");
                }

                if (!parsed.Complete)
                {
                    return (false, "备份集不是完整发布状态（complete=false）");
                }

                if (parsed.FormatVersion is < 1 or > 2)
                {
                    return (false, $"不支持的备份清单格式版本 {parsed.FormatVersion}");
                }

                var sigResult = BackupManifestSigner.Verify(
                    parsed,
                    keyVersion => BackupSigningKeyResolver.ResolveForVersion(_options.CurrentValue, keyVersion, _logger));
                signatureVerified = sigResult.Valid;
                signatureAlgorithm = sigResult.Algorithm;
                signatureDetail = sigResult.Detail;
                if (!sigResult.Valid)
                {
                    return (false, $"备份清单防篡改校验失败：{sigResult.Detail}");
                }

                manifest = parsed;
                spoolIncluded = parsed.SpoolIncluded || parsed.Roots.Contains("spool", StringComparer.OrdinalIgnoreCase);
                backupFileCount = parsed.Files.Count;
                backupSizeBytes = parsed.Files.Sum(file => file.SizeBytes);
                backupFinishedAt = ParseTimestamp(parsed.FinishedAt)
                    ?? ParseTimestamp(parsed.CreatedAt)
                    ?? ParseTimestamp(parsed.GeneratedAt);

                foreach (var file in parsed.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = (file.File ?? "").Replace('\\', '/');
                    string source;
                    string destination;
                    try
                    {
                        source = ResolveChildPath(resolved, relative);
                        destination = ResolveChildPath(isolatedDirectory, relative);
                    }
                    catch (InvalidDataException ex)
                    {
                        return (false, ex.Message);
                    }

                    if (!File.Exists(source))
                    {
                        return (false, $"备份文件缺失：{relative}");
                    }

                    if (new FileInfo(source).Length != file.SizeBytes)
                    {
                        return (false, $"备份文件大小与清单不一致：{relative}");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    var (length, sha) = await CopyAndHashAsync(source, destination, cancellationToken).ConfigureAwait(false);
                    if (length != file.SizeBytes
                        || !string.Equals(sha, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, $"备份文件 SHA-256 校验失败：{relative}");
                    }
                }

                if (!File.Exists(Path.Combine(isolatedDirectory, "config.db")))
                {
                    return (false, "恢复目录缺少 config.db");
                }

                return (true, $"已恢复 {parsed.Files.Count} 个文件，共 {parsed.Files.Sum(f => f.SizeBytes)} 字节，SHA-256 全部通过；备份任务 {parsed.BackupTaskId}");
            }).ConfigureAwait(false);

            // 3. 运行数据库迁移
            await ExecuteStepAsync("run-migrations", async () =>
            {
                if (manifest is null)
                {
                    return (false, "缺少备份清单");
                }

                var configPath = Path.Combine(isolatedDirectory, "config.db");
                var configOptions = new DbContextOptionsBuilder<ConfigDbContext>()
                    .UseSqlite(new SqliteConnectionStringBuilder
                    {
                        DataSource = configPath,
                        Mode = SqliteOpenMode.ReadWrite,
                        Pooling = false
                    }.ToString())
                    .Options;
                await using (var configDb = new ConfigDbContext(configOptions))
                {
                    await configDb.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                    PersistenceSchemaGuard.EnsureCurrent(configDb, "恢复演练配置库");
                }

                var runtimeFactory = new RuntimeDbFactory(Path.Combine(isolatedDirectory, "runtime"));
                var monthKeys = DiscoverMonthKeys(runtimeFactory);
                foreach (var monthKey in monthKeys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await using var runtimeDb = runtimeFactory.Open(monthKey);
                    PersistenceSchemaGuard.EnsureRuntimeCurrent(runtimeDb, monthKey);
                }

                return (true, $"配置库迁移完成，{monthKeys.Count} 个月度运行库迁移完成并达到结构版本 {RuntimeSchema.CurrentVersion}");
            }).ConfigureAwait(false);

            // 4. 启动只读实例并做 SQLite quick_check
            await ExecuteStepAsync("start-readonly-instance", async () =>
            {
                if (manifest is null)
                {
                    return (false, "缺少备份清单");
                }

                var configPath = Path.Combine(isolatedDirectory, "config.db");
                var configConnection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = configPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                await configConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
                readOnlyConnections.Add(("config", configConnection));
                var configCheck = await QuickCheckAsync(configConnection, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(configCheck, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, $"配置库 quick_check 失败：{configCheck}");
                }

                var runtimeFactory = new RuntimeDbFactory(Path.Combine(isolatedDirectory, "runtime"));
                var monthKeys = DiscoverMonthKeys(runtimeFactory);
                foreach (var monthKey in monthKeys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = runtimeFactory.GetPath(monthKey);
                    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = path,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false
                    }.ToString());
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                    readOnlyConnections.Add((monthKey, connection));
                    var check = await QuickCheckAsync(connection, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, $"月份库 {monthKey} quick_check 失败：{check}");
                    }
                }

                return (true, $"只读实例已启动：config.db + {monthKeys.Count} 个月库，quick_check 全部 ok");
            }).ConfigureAwait(false);

            // 5. 健康检查：关键表与结构版本
            await ExecuteStepAsync("health-check", async () =>
            {
                if (readOnlyConnections.Count == 0)
                {
                    return (false, "没有可用的只读连接");
                }

                var config = readOnlyConnections[0].Connection;
                foreach (var table in new[] { "Stations", "Tags", "ConfigVersions" })
                {
                    if (!await TableExistsAsync(config, table, cancellationToken).ConfigureAwait(false))
                    {
                        return (false, $"配置库缺少关键表 {table}");
                    }
                }

                foreach (var (label, connection) in readOnlyConnections.Skip(1))
                {
                    foreach (var table in new[] { "CollectRecords", "PalletSessions", "CurveRecords", "TagValues" })
                    {
                        if (!await TableExistsAsync(connection, table, cancellationToken).ConfigureAwait(false))
                        {
                            return (false, $"月份库 {label} 缺少关键表 {table}");
                        }
                    }

                    var version = await QueryScalarLongAsync(
                        connection, """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1;""", cancellationToken)
                        .ConfigureAwait(false);
                    if (version != RuntimeSchema.CurrentVersion)
                    {
                        return (false, $"月份库 {label} 结构版本为 {version}，期望 {RuntimeSchema.CurrentVersion}");
                    }
                }

                return (true, "配置库与运行库关键表齐全，运行库结构版本一致");
            }).ConfigureAwait(false);

            // 6. 执行关键查询并采集恢复后的数据条数
            await ExecuteStepAsync("key-queries", async () =>
            {
                if (readOnlyConnections.Count == 0)
                {
                    return (false, "没有可用的只读连接");
                }

                var config = readOnlyConnections[0].Connection;
                restoredStations = await QueryScalarLongAsync(config, """SELECT COUNT(*) FROM "Stations";""", cancellationToken)
                    .ConfigureAwait(false);
                restoredTags = await QueryScalarLongAsync(config, """SELECT COUNT(*) FROM "Tags";""", cancellationToken)
                    .ConfigureAwait(false);

                foreach (var (label, connection) in readOnlyConnections.Skip(1))
                {
                    var collects = await QueryScalarLongAsync(connection, """SELECT COUNT(*) FROM "CollectRecords";""", cancellationToken)
                        .ConfigureAwait(false);
                    var sessions = await QueryScalarLongAsync(connection, """SELECT COUNT(*) FROM "PalletSessions";""", cancellationToken)
                        .ConfigureAwait(false);
                    var curves = await QueryScalarLongAsync(connection, """SELECT COUNT(*) FROM "CurveRecords";""", cancellationToken)
                        .ConfigureAwait(false);
                    var products = await QueryScalarLongAsync(connection, """SELECT COUNT(*) FROM "ProductRecords";""", cancellationToken)
                        .ConfigureAwait(false);
                    var tags = await QueryScalarLongAsync(connection, """SELECT COUNT(*) FROM "TagValues";""", cancellationToken)
                        .ConfigureAwait(false);
                    var schemaVersion = await QueryScalarLongAsync(
                        connection, """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1;""", cancellationToken)
                        .ConfigureAwait(false);
                    months.Add(new RestoredMonthCounts(
                        label, collects, sessions, curves, products, tags, (int)schemaVersion));
                    restoredCollect += collects;
                    restoredSessions += sessions;
                    restoredCurves += curves;
                    restoredProducts += products;
                    restoredTagValues += tags;
                }

                return (true,
                    $"配置：工站 {restoredStations}、点位 {restoredTags}；运行：采集 {restoredCollect}、会话 {restoredSessions}、曲线 {restoredCurves}、产品 {restoredProducts}、点位值 {restoredTagValues}");
            }).ConfigureAwait(false);

            // 7. 验证曲线和归档文件（大小 + CRC32）
            await ExecuteStepAsync("verify-curve-and-archive", async () =>
            {
                if (readOnlyConnections.Count == 0)
                {
                    return (false, "没有可用的只读连接");
                }

                var failures = new List<string>();
                foreach (var (label, connection) in readOnlyConnections.Skip(1))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var curveRows = await QueryRowsAsync(
                        connection,
                        """SELECT "RelativePath", "FileSize", "Crc32" FROM "CurveRecords" WHERE "RelativePath" <> '';""",
                        cancellationToken).ConfigureAwait(false);
                    foreach (var row in curveRows)
                    {
                        var relative = row[0]?.ToString() ?? "";
                        var expectedSize = row[1] is null ? 0 : Convert.ToInt64(row[1]);
                        var expectedCrc = row[2] is null ? 0u : Convert.ToUInt32(row[2]);
                        if (await VerifyExternalFileAsync(isolatedDirectory, "curves", relative, expectedSize, expectedCrc, cancellationToken)
                            .ConfigureAwait(false))
                        {
                            verifiedCurveFiles++;
                        }
                        else
                        {
                            missingOrCorruptFiles++;
                            if (failures.Count < 10)
                            {
                                failures.Add($"{label}:curve:{relative}");
                            }
                        }
                    }

                    var archiveRows = await QueryRowsAsync(
                        connection,
                        """SELECT "ArchivePath", "ArchiveFileSize", "ArchiveCrc32" FROM "CollectRecords" WHERE "ArchivePath" <> '';""",
                        cancellationToken).ConfigureAwait(false);
                    foreach (var row in archiveRows)
                    {
                        var relative = row[0]?.ToString() ?? "";
                        var expectedSize = row[1] is null ? 0 : Convert.ToInt64(row[1]);
                        var expectedCrc = row[2] is null ? 0u : Convert.ToUInt32(row[2]);
                        if (await VerifyExternalFileAsync(isolatedDirectory, "archive", relative, expectedSize, expectedCrc, cancellationToken)
                            .ConfigureAwait(false))
                        {
                            verifiedArchiveFiles++;
                        }
                        else
                        {
                            missingOrCorruptFiles++;
                            if (failures.Count < 10)
                            {
                                failures.Add($"{label}:archive:{relative}");
                            }
                        }
                    }
                }

                if (missingOrCorruptFiles > 0)
                {
                    return (false,
                        $"有 {missingOrCorruptFiles} 个外置文件缺失或损坏：{string.Join("; ", failures)}");
                }

                return (true, $"曲线文件校验通过 {verifiedCurveFiles} 个，原始归档校验通过 {verifiedArchiveFiles} 个");
            }).ConfigureAwait(false);

            // 8. 配置库与月库对应关系、spool 与 MES Outbox 校验
            await ExecuteStepAsync("verify-config-month-and-queues", async () =>
            {
                if (readOnlyConnections.Count == 0)
                {
                    return (false, "没有可用的只读连接");
                }

                var config = readOnlyConnections[0].Connection;
                var restoredMonths = readOnlyConnections.Skip(1).Select(x => x.Label).ToHashSet(StringComparer.Ordinal);
                var missingActiveMonths = new List<string>();
                if (await TableExistsAsync(config, "ActiveSessions", cancellationToken).ConfigureAwait(false))
                {
                    var activeMonths = await QueryRowsAsync(
                        config,
                        """SELECT DISTINCT "MonthKey" FROM "ActiveSessions" WHERE "MonthKey" IS NOT NULL AND "MonthKey" <> '';""",
                        cancellationToken).ConfigureAwait(false);
                    foreach (var row in activeMonths)
                    {
                        var monthKey = row[0]?.ToString() ?? "";
                        if (!string.IsNullOrWhiteSpace(monthKey) && !restoredMonths.Contains(monthKey))
                        {
                            missingActiveMonths.Add(monthKey);
                        }
                    }
                }

                if (missingActiveMonths.Count > 0)
                {
                    return (false, $"配置库 ActiveSessions 引用了缺失的月库：{string.Join(", ", missingActiveMonths)}");
                }

                if (await TableExistsAsync(config, "MesOutboxItems", cancellationToken).ConfigureAwait(false))
                {
                    mesOutboxIncluded = true;
                    mesOutboxTotalCount = await QueryScalarLongAsync(config, """SELECT COUNT(*) FROM "MesOutboxItems";""", cancellationToken).ConfigureAwait(false);
                    mesOutboxPendingCount = await QueryScalarLongAsync(config, """SELECT COUNT(*) FROM "MesOutboxItems" WHERE "Status" IN (0, 3, 4);""", cancellationToken).ConfigureAwait(false);
                    mesOutboxDeadLetterCount = await QueryScalarLongAsync(config, """SELECT COUNT(*) FROM "MesOutboxItems" WHERE "Status" = 2;""", cancellationToken).ConfigureAwait(false);
                }

                var spoolDir = Path.Combine(isolatedDirectory, "spool");
                spoolFileCount = Directory.Exists(spoolDir)
                    ? Directory.EnumerateFiles(spoolDir, "*", SearchOption.AllDirectories).Count()
                    : 0;
                configMonthMappingVerified = true;

                return (true,
                    $"配置与月库映射一致（月库 {restoredMonths.Count} 个）；MES Outbox={(mesOutboxIncluded ? $"已包含({mesOutboxTotalCount}条，待发{mesOutboxPendingCount}，死信{mesOutboxDeadLetterCount})" : "无表")}；spool={spoolFileCount} 个文件");
            }).ConfigureAwait(false);

            // 9. 端到端业务链查询验证（记录 -> 会话 -> 曲线/原始归档 -> 产品追溯链）
            await ExecuteStepAsync("verify-traceability-chain", async () =>
            {
                if (readOnlyConnections.Count == 0)
                {
                    return (false, "没有可用的只读连接");
                }

                var config = readOnlyConnections[0].Connection;
                var configTraceRoutes = await TableExistsAsync(config, "TraceRoutes", cancellationToken).ConfigureAwait(false)
                    ? await QueryScalarLongAsync(config, """SELECT COUNT(*) FROM "TraceRoutes";""", cancellationToken).ConfigureAwait(false)
                    : 0;

                long checkedRecords = 0;
                long checkedCurves = 0;
                long checkedArchives = 0;
                long checkedProducts = 0;

                foreach (var (label, connection) in readOnlyConnections.Skip(1))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sampleCollects = await QueryRowsAsync(
                        connection,
                        """
                        SELECT c."Id", c."SessionId", c."ArchivePath", c."HasCurve"
                        FROM "CollectRecords" c
                        ORDER BY c."Id" DESC
                        LIMIT 10;
                        """,
                        cancellationToken).ConfigureAwait(false);

                    foreach (var row in sampleCollects)
                    {
                        checkedRecords++;
                        var collectId = Convert.ToInt64(row[0]);
                        var sessionId = row[1] is null or DBNull ? (long?)null : Convert.ToInt64(row[1]);
                        var archivePath = row[2]?.ToString() ?? "";

                        if (sessionId is { } sid)
                        {
                            var sessionExists = await QueryScalarLongAsync(
                                connection,
                                $"""SELECT COUNT(*) FROM "PalletSessions" WHERE "Id" = {sid};""",
                                cancellationToken).ConfigureAwait(false);
                            if (sessionExists == 0)
                            {
                                return (false, $"月库 {label} 采集记录 {collectId} 关联的托盘会话 {sid} 不存在");
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(archivePath))
                        {
                            var fullArchive = ResolveChildPath(Path.Combine(isolatedDirectory, "archive"), archivePath);
                            if (!File.Exists(fullArchive))
                            {
                                return (false, $"月库 {label} 采集记录 {collectId} 原始归档文件不可读：{archivePath}");
                            }

                            checkedArchives++;
                        }

                        var curvePaths = await QueryRowsAsync(
                            connection,
                            $"""SELECT "RelativePath" FROM "CurveRecords" WHERE "CollectRecordId" = {collectId} AND "RelativePath" <> '';""",
                            cancellationToken).ConfigureAwait(false);
                        foreach (var curveRow in curvePaths)
                        {
                            var relCurve = curveRow[0]?.ToString() ?? "";
                            var fullCurve = ResolveChildPath(Path.Combine(isolatedDirectory, "curves"), relCurve);
                            if (!File.Exists(fullCurve))
                            {
                                return (false, $"月库 {label} 采集记录 {collectId} 曲线文件不可读：{relCurve}");
                            }

                            checkedCurves++;
                        }
                    }

                    var productCount = await QueryScalarLongAsync(
                        connection, """SELECT COUNT(*) FROM "ProductRecords";""", cancellationToken).ConfigureAwait(false);
                    checkedProducts += productCount;
                }

                traceabilityChainVerified = true;
                traceabilityChainDetail = checkedRecords == 0
                    ? $"空库结构与追溯路由（{configTraceRoutes} 条）就绪"
                    : $"抽检 {checkedRecords} 条采集记录、{checkedCurves} 个曲线文件、{checkedArchives} 个原始归档、{checkedProducts} 条产品记录，追溯链完整可读";
                return (true, traceabilityChainDetail);
            }).ConfigureAwait(false);

            // 10. 数据库与外置文件一致性（复用存储维护扫描）
            await ExecuteStepAsync("database-file-consistency", async () =>
            {
                foreach (var (_, connection) in readOnlyConnections)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }

                readOnlyConnections.Clear();
                var isolatedPaths = new DataRootPaths(isolatedDirectory);
                var isolatedFactory = new RuntimeDbFactory(isolatedPaths.RuntimeDirectory);
                var maintenance = new StorageMaintenanceService(isolatedPaths, isolatedFactory);
                var scan = await maintenance.ScanAsync(cancellationToken).ConfigureAwait(false);
                orphanFiles = scan.OrphanFiles.Count;
                missingFiles = scan.MissingFiles.Count;
                corruptedFiles = scan.CorruptedFiles.Count;
                externalConsistent = orphanFiles == 0 && missingFiles == 0 && corruptedFiles == 0
                    && scan.DatabaseIssues.Count == 0;
                var detail = $"孤儿文件 {orphanFiles}，缺失文件 {missingFiles}，损坏文件 {corruptedFiles}，数据库问题 {scan.DatabaseIssues.Count}";
                return (externalConsistent, detail);
            }).ConfigureAwait(false);
        }
        finally
        {
            foreach (var (_, connection) in readOnlyConnections)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            SqliteConnection.ClearAllPools();
        }

        var finishedAt = DateTimeOffset.Now;
        var rtoSeconds = Math.Max(0, (finishedAt - started).TotalSeconds);
        var rpoSeconds = backupFinishedAt is { } backupAt
            ? Math.Max(0, (started - backupAt).TotalSeconds)
            : 0;
        var maxRpoSeconds = _options.CurrentValue.MaxRpoSeconds > 0 ? _options.CurrentValue.MaxRpoSeconds : 86400;
        var maxRtoSeconds = _options.CurrentValue.MaxRtoSeconds > 0 ? _options.CurrentValue.MaxRtoSeconds : 300;
        var rpoSloMet = backupFinishedAt is not null && rpoSeconds <= maxRpoSeconds;
        var rtoSloMet = rtoSeconds <= maxRtoSeconds;
        var softwareVersion = manifest?.SoftwareVersion ?? "";
        var appVersion = manifest?.AppVersion ?? "";
        var configVersion = manifest?.ConfigVersion ?? 0;
        var backupTaskId = manifest?.BackupTaskId ?? "";
        var success = failureReason is null;
        var reportPath = Path.Combine(isolatedDirectory, "restore-report.json");

        RestoreDrillReport BuildReport(string? path) => new()
        {
            DrillId = drillId,
            BackupSetPath = backupSetPath,
            BackupTaskId = backupTaskId,
            IsolatedDataDirectory = isolatedDirectory,
            ReportPath = path,
            Success = success,
            FailureReason = failureReason,
            StartedAt = started,
            FinishedAt = finishedAt,
            RtoSeconds = Math.Round(rtoSeconds, 3),
            RpoSeconds = Math.Round(rpoSeconds, 3),
            BackupFinishedAt = backupFinishedAt,
            BackupFormatVersion = manifest?.FormatVersion ?? 0,
            SoftwareVersion = softwareVersion,
            AppVersion = appVersion,
            ConfigVersion = configVersion,
            ConfigSchemaVersion = manifest?.ConfigSchemaVersion,
            BackupFileCount = backupFileCount,
            BackupSizeBytes = backupSizeBytes,
            SignatureVerified = signatureVerified,
            SignatureAlgorithm = signatureAlgorithm,
            SignatureDetail = signatureDetail,
            ConfigMonthMappingVerified = configMonthMappingVerified,
            SpoolIncluded = spoolIncluded,
            SpoolFileCount = spoolFileCount,
            MesOutboxIncluded = mesOutboxIncluded,
            MesOutboxTotalCount = mesOutboxTotalCount,
            MesOutboxPendingCount = mesOutboxPendingCount,
            MesOutboxDeadLetterCount = mesOutboxDeadLetterCount,
            TraceabilityChainVerified = traceabilityChainVerified,
            TraceabilityChainDetail = traceabilityChainDetail,
            MaxRpoSeconds = maxRpoSeconds,
            MaxRtoSeconds = maxRtoSeconds,
            RpoSloMet = rpoSloMet,
            RtoSloMet = rtoSloMet,
            Steps = steps,
            Months = months,
            RestoredCollectRecords = restoredCollect,
            RestoredPalletSessions = restoredSessions,
            RestoredCurveRecords = restoredCurves,
            RestoredProductRecords = restoredProducts,
            RestoredTagValues = restoredTagValues,
            RestoredStationCount = restoredStations,
            RestoredTagCount = restoredTags,
            VerifiedCurveFiles = verifiedCurveFiles,
            VerifiedArchiveFiles = verifiedArchiveFiles,
            MissingOrCorruptFiles = missingOrCorruptFiles,
            ExternalFilesConsistent = externalConsistent,
            OrphanFiles = orphanFiles,
            MissingFiles = missingFiles,
            CorruptedFiles = corruptedFiles
        };

        string? writtenReportPath = null;
        try
        {
            if (Directory.Exists(isolatedDirectory))
            {
                await File.WriteAllTextAsync(
                    reportPath,
                    JsonSerializer.Serialize(BuildReport(reportPath), ReportJsonOpts),
                    CancellationToken.None).ConfigureAwait(false);
                writtenReportPath = reportPath;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "恢复演练报告写入失败：{Path}", reportPath);
            failureReason ??= $"恢复报告写入失败：{ex.Message}";
        }

        var report = BuildReport(writtenReportPath);
        try
        {
            var latestDirectory = Path.Combine(_paths.Root, "restore-drills");
            Directory.CreateDirectory(latestDirectory);
            var reportJson = JsonSerializer.Serialize(report, ReportJsonOpts);
            await File.WriteAllTextAsync(
                Path.Combine(latestDirectory, "latest-report.json"),
                reportJson,
                CancellationToken.None).ConfigureAwait(false);
            if (report.Success)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(latestDirectory, "last-success-report.json"),
                    reportJson,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "写入最近恢复演练摘要失败");
        }
        if (!request.KeepIsolatedDirectory && Directory.Exists(isolatedDirectory))
        {
            try
            {
                Directory.Delete(isolatedDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "清理恢复演练隔离目录失败：{Path}", isolatedDirectory);
            }
        }

        return report;
    }

    private string? ResolveBackupSetPath(string? requested)
    {
        var backupRoot = _options.CurrentValue.ResolveBackupDirectory(_paths.Root);
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var candidate = Path.IsPathRooted(requested)
                ? Path.GetFullPath(requested)
                : Path.GetFullPath(Path.Combine(backupRoot, requested));
            return Directory.Exists(candidate) ? candidate : null;
        }

        if (!Directory.Exists(backupRoot))
        {
            return null;
        }

        foreach (var directory in Directory.GetDirectories(backupRoot)
                     .Select(path => new DirectoryInfo(path))
                     .OrderByDescending(info => info.CreationTimeUtc))
        {
            if (directory.Name.StartsWith('.')
                || directory.Name.StartsWith("pre-restore-", StringComparison.OrdinalIgnoreCase)
                || directory.Name.StartsWith("upgrade-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var manifestPath = Path.Combine(directory.FullName, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (document.RootElement.TryGetProperty("complete", out var complete)
                    && complete.ValueKind == JsonValueKind.True)
                {
                    return directory.FullName;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    private static List<string> DiscoverMonthKeys(RuntimeDbFactory factory)
    {
        return factory.ListMonthKeys()
            .Where(RuntimeDbFactory.IsValidMonthKey)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<bool> VerifyExternalFileAsync(
        string isolatedRoot,
        string folderName,
        string relativePath,
        long expectedSize,
        uint expectedCrc,
        CancellationToken cancellationToken)
    {
        try
        {
            var normalized = relativePath.Replace('\\', '/').TrimStart('/');
            var full = StorageIo.ResolveUnderRoot(Path.Combine(isolatedRoot, folderName), normalized);
            if (!File.Exists(full))
            {
                // 兼容旧记录把 curves/ 或 archive/ 前缀也写进相对路径的情况。
                var prefixed = normalized.StartsWith(folderName + "/", StringComparison.OrdinalIgnoreCase)
                    ? normalized
                    : $"{folderName}/{normalized}";
                full = StorageIo.ResolveUnderRoot(isolatedRoot, prefixed);
            }

            if (!File.Exists(full))
            {
                return false;
            }

            var hash = await StorageIo.ComputeHashAsync(full, cancellationToken).ConfigureAwait(false);
            if (expectedSize > 0 && hash.SizeBytes != expectedSize)
            {
                return false;
            }

            if (expectedCrc != 0 && hash.Crc32 != expectedCrc)
            {
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<(long Length, string Sha256)> CopyAndHashAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        var buffer = new byte[81920];
        await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true))
        await using (var destination = new FileStream(
            destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                sha.AppendData(buffer, 0, read);
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            destination.Flush(flushToDisk: true);
        }

        return (total, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    private static string ResolveChildPath(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
        if (!fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !fullPath.StartsWith(fullRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"路径越出隔离根目录：{relativePath}");
        }

        return fullPath;
    }

    private static bool PathsEqual(string a, string b)
        => string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static DateTimeOffset? ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;

    private static async Task<string> QuickCheckAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result?.ToString() ?? "unknown";
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", tableName);
        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is long count && count > 0;
    }

    private static async Task<long> QueryScalarLongAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is null or DBNull ? 0 : Convert.ToInt64(scalar);
    }

    private static async Task<List<object?[]>> QueryRowsAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        var rows = new List<object?[]>();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }
}
