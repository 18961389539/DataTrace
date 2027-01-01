using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DataTrace.Tests;

public class BackupManifestTests
{
    [Fact]
    public async Task Backup_manifest_includes_versions_task_id_customer_config_and_month_metadata()
    {
        using var workspace = new TempWorkspace();
        var paths = new DataRootPaths(workspace.Path("data"));
        Directory.CreateDirectory(paths.RuntimeDirectory);
        await CreateSqliteAsync(
            paths.ConfigDbPath,
            """
            CREATE TABLE "ConfigVersions" ("Id" INTEGER PRIMARY KEY, "Version" INTEGER NOT NULL);
            INSERT INTO "ConfigVersions" ("Id", "Version") VALUES (1, 7);
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" TEXT PRIMARY KEY);
            INSERT INTO "__EFMigrationsHistory" ("MigrationId") VALUES ('20260101000000_Initial');
            """);
        await CreateSqliteAsync(
            Path.Combine(paths.RuntimeDirectory, "data_202609.db"),
            """
            CREATE TABLE "RuntimeSchemaVersion" ("Id" INTEGER PRIMARY KEY, "Version" INTEGER NOT NULL);
            INSERT INTO "RuntimeSchemaVersion" ("Id", "Version") VALUES (1, 13);
            """);
        await WriteFileAsync(Path.Combine(paths.CurvesDirectory, "2026", "09", "curve.curve"), "curve-bytes");
        await WriteFileAsync(Path.Combine(paths.ArchiveDirectory, "2026", "09", "source.json"), "{\"ok\":true}");
        await WriteFileAsync(Path.Combine(paths.SpoolDirectory, "20260919103000000_P0001_7_x.spool.json"), "{}");
        await WriteFileAsync(Path.Combine(paths.Root, "customer.json"), "{\"CustomerName\":\"现场A\"}");

        var service = new DatabaseBackupService(
            paths,
            new StubBackupOptions(new BackupOptions()),
            new RuntimeDbFactory(paths.RuntimeDirectory),
            new DataMaintenanceBarrier(),
            NullLogger<DatabaseBackupService>.Instance);

        var result = await service.RunBackupAsync();

        Assert.True(result.Success, result.Error);
        Assert.False(string.IsNullOrWhiteSpace(result.BackupTaskId));
        Assert.Contains(result.Files, file => file.FileName == "customer.json" && file.Category == "customer-config");

        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(result.BackupPath!, "manifest.json")));
        var root = manifest.RootElement;
        Assert.Equal(result.BackupTaskId, root.GetProperty("backupTaskId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("softwareVersion").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("appVersion").GetString()));
        Assert.Equal(7, root.GetProperty("configVersion").GetInt32());
        Assert.Equal("20260101000000_Initial", root.GetProperty("configSchemaVersion").GetString());
        Assert.True(root.TryGetProperty("generatedAt", out _));
        Assert.Contains("202609", root.GetProperty("databaseMonths").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(13, root.GetProperty("runtimeSchemaVersions").GetProperty("202609").GetInt32());
        Assert.Contains("customer.json", root.GetProperty("customerConfigFiles").EnumerateArray().Select(x => x.GetString()));

        var files = root.GetProperty("files").EnumerateArray().ToList();
        var runtimeFile = files.Single(x => x.GetProperty("file").GetString() == "runtime/data_202609.db");
        Assert.Equal("runtime-database", runtimeFile.GetProperty("category").GetString());
        Assert.Equal("202609", runtimeFile.GetProperty("databaseMonth").GetString());
        Assert.False(string.IsNullOrWhiteSpace(runtimeFile.GetProperty("generatedAt").GetString()));
        Assert.Equal(64, runtimeFile.GetProperty("sha256").GetString()!.Length);

        var curveFile = files.Single(x => x.GetProperty("file").GetString() == "curves/2026/09/curve.curve");
        Assert.Equal("curve", curveFile.GetProperty("category").GetString());
        Assert.Equal("202609", curveFile.GetProperty("databaseMonth").GetString());
    }

    private static async Task CreateSqliteAsync(string path, string sql)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WriteFileAsync(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    private sealed class StubBackupOptions(BackupOptions value) : IOptionsMonitor<BackupOptions>
    {
        public BackupOptions CurrentValue { get; } = value;
        public BackupOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BackupOptions, string?> listener) => null;
    }
}

public class RestoreDrillTests
{
    private static readonly DateTime TriggerTime = new(2026, 9, 19, 10, 30, 0, DateTimeKind.Local);

    [Fact]
    public async Task Restore_drill_restores_backup_runs_migrations_queries_and_reports_rpo_rto_and_consistency()
    {
        using var workspace = new TempWorkspace();
        var paths = new DataRootPaths(workspace.Path("data"));
        Directory.CreateDirectory(paths.RuntimeDirectory);
        await SeedConfigDatabaseAsync(paths.ConfigDbPath);
        await SeedRuntimeAndFilesAsync(paths);
        await File.WriteAllTextAsync(Path.Combine(paths.Root, "customer.json"), "{\"CustomerName\":\"现场A\"}");
        var options = new StubBackupOptions(new BackupOptions());
        var backup = new DatabaseBackupService(
            paths,
            options,
            new RuntimeDbFactory(paths.RuntimeDirectory),
            new DataMaintenanceBarrier(),
            NullLogger<DatabaseBackupService>.Instance);

        var backupResult = await backup.RunBackupAsync();
        Assert.True(backupResult.Success, backupResult.Error);

        var drill = new RestoreDrillService(paths, options, NullLogger<RestoreDrillService>.Instance);
        var report = await drill.RunAsync();

        Assert.True(report.Success, report.FailureReason);
        Assert.Null(report.FailureReason);
        Assert.Equal(backupResult.BackupTaskId, report.BackupTaskId);
        Assert.Equal(backupResult.BackupPath, report.BackupSetPath);
        Assert.True(Directory.Exists(report.IsolatedDataDirectory));
        Assert.NotEqual(Path.GetFullPath(paths.Root), Path.GetFullPath(report.IsolatedDataDirectory));
        Assert.NotNull(report.ReportPath);
        Assert.True(File.Exists(report.ReportPath));
        Assert.True(report.RtoSeconds >= 0);
        Assert.True(report.RpoSeconds >= 0);
        Assert.NotNull(report.BackupFinishedAt);
        Assert.False(string.IsNullOrWhiteSpace(report.SoftwareVersion));
        Assert.Equal(7, report.ConfigVersion);
        Assert.True(report.BackupFileCount >= 3);
        Assert.True(report.BackupSizeBytes > 0);

        var stepNames = report.Steps.Select(step => step.Name).ToList();
        Assert.Contains("create-isolated-directory", stepNames);
        Assert.Contains("restore-backup", stepNames);
        Assert.Contains("run-migrations", stepNames);
        Assert.Contains("start-readonly-instance", stepNames);
        Assert.Contains("health-check", stepNames);
        Assert.Contains("key-queries", stepNames);
        Assert.Contains("verify-curve-and-archive", stepNames);
        Assert.Contains("database-file-consistency", stepNames);
        Assert.All(report.Steps, step => Assert.True(step.Success, step.Detail));

        Assert.Equal(1, report.RestoredCollectRecords);
        Assert.Equal(1, report.RestoredPalletSessions);
        Assert.Equal(1, report.RestoredCurveRecords);
        Assert.Equal(1, report.RestoredStationCount);
        Assert.Equal(1, report.RestoredTagCount);
        var month = Assert.Single(report.Months);
        Assert.Equal("202609", month.MonthKey);
        Assert.Equal(1, month.CollectRecords);
        Assert.Equal(RuntimeSchema.CurrentVersion, month.RuntimeSchemaVersion);
        Assert.Equal(1, report.VerifiedCurveFiles);
        Assert.Equal(1, report.VerifiedArchiveFiles);
        Assert.Equal(0, report.MissingOrCorruptFiles);
        Assert.True(report.ExternalFilesConsistent);
        Assert.Equal(0, report.OrphanFiles);
        Assert.Equal(0, report.MissingFiles);
        Assert.Equal(0, report.CorruptedFiles);

        using var reportJson = JsonDocument.Parse(await File.ReadAllTextAsync(report.ReportPath!));
        Assert.True(reportJson.RootElement.GetProperty("success").GetBoolean());
        Assert.True(reportJson.RootElement.GetProperty("rtoSeconds").GetDouble() >= 0);
        Assert.True(reportJson.RootElement.GetProperty("rpoSeconds").GetDouble() >= 0);
        Assert.Equal(1, reportJson.RootElement.GetProperty("restoredCollectRecords").GetInt64());
    }

    [Fact]
    public async Task Restore_drill_reports_failure_reason_when_backup_file_fails_manifest_hash()
    {
        using var workspace = new TempWorkspace();
        var paths = new DataRootPaths(workspace.Path("data"));
        Directory.CreateDirectory(paths.RuntimeDirectory);
        await SeedConfigDatabaseAsync(paths.ConfigDbPath);
        await SeedRuntimeAndFilesAsync(paths);
        var options = new StubBackupOptions(new BackupOptions());
        var backup = new DatabaseBackupService(
            paths,
            options,
            new RuntimeDbFactory(paths.RuntimeDirectory),
            new DataMaintenanceBarrier(),
            NullLogger<DatabaseBackupService>.Instance);
        var backupResult = await backup.RunBackupAsync();
        Assert.True(backupResult.Success, backupResult.Error);

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(backupResult.BackupPath!, "manifest.json")));
        var tamperedRelative = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Select(entry => entry.GetProperty("file").GetString()!)
            .First(file => !file.EndsWith(".db", StringComparison.OrdinalIgnoreCase));
        var tampered = Path.Combine(backupResult.BackupPath!, tamperedRelative.Replace('/', Path.DirectorySeparatorChar));

        Assert.True(File.Exists(tampered), tampered);
        var tamperedBytes = await File.ReadAllBytesAsync(tampered);
        tamperedBytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(tampered, tamperedBytes);

        var drill = new RestoreDrillService(paths, options, NullLogger<RestoreDrillService>.Instance);
        var report = await drill.RunAsync(new RestoreDrillRequest { BackupSetPath = backupResult.BackupPath });

        Assert.False(report.Success);
        Assert.NotNull(report.FailureReason);
        Assert.Contains("SHA-256", report.FailureReason);
        var restoreStep = report.Steps.Single(step => step.Name == "restore-backup");
        Assert.False(restoreStep.Success);
        Assert.True(report.ReportPath is not null && File.Exists(report.ReportPath));
    }

    private static async Task SeedConfigDatabaseAsync(string configPath)
    {
        var options = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = configPath, Pooling = false }.ToString())
            .Options;
        await using var db = new ConfigDbContext(options);
        await db.Database.MigrateAsync();
        var plc = new PlcConnection { Name = "PLC1", Brand = PlcBrand.Simulator, Enabled = true };
        db.PlcConnections.Add(plc);
        await db.SaveChangesAsync();
        var station = new Station
        {
            PlcConnectionId = plc.Id,
            Code = "ST007",
            Name = "工站7",
            Sequence = 1,
            Enabled = true
        };
        db.Stations.Add(station);
        await db.SaveChangesAsync();
        db.Tags.Add(new TagDefinition
        {
            StationId = station.Id,
            Name = "点位1",
            Address = "D100",
            DataType = PlcDataType.Int16,
            Length = 1,
            Enabled = true,
            PositionIndex = 1
        });
        db.ConfigVersions.Add(new ConfigVersion { Version = 7 });
        await db.SaveChangesAsync();
    }

    private static async Task SeedRuntimeAndFilesAsync(DataRootPaths paths)
    {
        var curves = new CurveFileStore(paths.CurvesDirectory);
        var archives = new CollectArchiveFileStore(paths.ArchiveDirectory);
        var curvePayload = new CurvePayload
        {
            PointCount = 3,
            Series = [new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [1f, 2f, 3f] }]
        };
        var curve = await curves.WriteAsync(TriggerTime, "S-0001", 7, 1, "ST007_PD", curvePayload);
        var archive = await archives.WriteAsync(TriggerTime, "P0001", 7, Encoding.UTF8.GetBytes("""{"n":1}"""));

        var factory = new RuntimeDbFactory(paths.RuntimeDirectory);
        await using (var db = factory.Open("202609"))
        {
            var session = new PalletSession
            {
                SerialNo = "S-0001",
                PalletCode = "P0001",
                StartTime = TriggerTime,
                EndTime = TriggerTime.AddMilliseconds(100),
                Status = SessionStatus.Closed,
                Judgement = Judgement.Ok
            };
            db.PalletSessions.Add(session);
            await db.SaveChangesAsync();
            var record = new CollectRecord
            {
                PalletSessionId = session.Id,
                SerialNo = "S-0001",
                PalletCode = "P0001",
                StationId = 7,
                StationCode = "ST007",
                TriggerTime = TriggerTime,
                CompleteTime = TriggerTime.AddMilliseconds(100),
                DurationMs = 100,
                ResultCode = 1,
                Judgement = Judgement.Ok,
                ArchivePath = archive.RelativePath,
                ArchiveFileSize = archive.FileSize,
                ArchiveCrc32 = archive.Crc32
            };
            db.CollectRecords.Add(record);
            await db.SaveChangesAsync();
            db.CurveRecords.Add(new CurveRecord
            {
                CollectRecordId = record.Id,
                CurveDefinitionId = 1,
                CurveCode = "ST007_PD",
                CurveName = "压力曲线",
                PositionIndex = 1,
                PointCount = 3,
                RelativePath = curve.RelativePath,
                FileSize = curve.FileSize,
                Crc32 = curve.Crc32
            });
            await db.SaveChangesAsync();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Signed_manifest_detects_tampering_and_preserves_last_successful_drill_timestamp()
    {
        using var workspace = new TempWorkspace();
        var paths = new DataRootPaths(workspace.Path("data"));
        Directory.CreateDirectory(paths.RuntimeDirectory);
        Directory.CreateDirectory(paths.SpoolDirectory);
        await SeedConfigDatabaseAsync(paths.ConfigDbPath);
        await SeedRuntimeAndFilesAsync(paths);
        await File.WriteAllTextAsync(
            Path.Combine(paths.SpoolDirectory, "pending.spool.json"),
            """{"MonthKey":"202609","Record":{"SerialNo":"S-SPOOL","PalletCode":"P-SPOOL","StationId":7,"StationCode":"ST007"},"Curves":[]}""");

        // 生成独立 HMAC 密钥环（位于 DataRoot 之外）
        var keyFile = workspace.Path("secrets", "backup-signing-keys.json");
        var keyRing = new BackupKeyRing(
            [new BackupEncryptionKey(1, RandomNumberGenerator.GetBytes(32), DateTimeOffset.UtcNow)],
            1);
        keyRing.SaveToFile(keyFile);

        var options = new StubBackupOptions(new BackupOptions { SigningKeyPath = keyFile });
        var backupService = new DatabaseBackupService(
            paths,
            options,
            new RuntimeDbFactory(paths.RuntimeDirectory),
            new DataMaintenanceBarrier(),
            NullLogger<DatabaseBackupService>.Instance);

        var backup = await backupService.RunBackupAsync();
        Assert.True(backup.Success, backup.Error);

        var manifestPath = Path.Combine(backup.BackupPath!, "manifest.json");
        var manifestDoc = JsonSerializer.Deserialize<BackupManifestDocument>(
            await File.ReadAllTextAsync(manifestPath), DatabaseBackupService.ManifestJsonOpts)!;
        Assert.NotNull(manifestDoc.Signature);
        Assert.Equal(BackupManifestSigner.HmacSha256Algorithm, manifestDoc.Signature!.Algorithm);
        Assert.True(manifestDoc.SpoolIncluded);
        Assert.Equal(1, manifestDoc.SpoolFileCount);
        Assert.True(manifestDoc.MesOutboxIncluded);
        Assert.True(manifestDoc.ReferenceIntegrityOk);
        Assert.NotNull(manifestDoc.ConfigMonthMapping);
        Assert.Single(manifestDoc.ConfigMonthMapping!.Months);

        var drill = new RestoreDrillService(paths, options, NullLogger<RestoreDrillService>.Instance);
        var okReport = await drill.RunAsync(new RestoreDrillRequest { BackupSetPath = backup.BackupPath });
        Assert.True(okReport.Success, okReport.FailureReason);
        Assert.True(okReport.SignatureVerified);
        Assert.Equal(BackupManifestSigner.HmacSha256Algorithm, okReport.SignatureAlgorithm);
        Assert.True(okReport.ConfigMonthMappingVerified);
        Assert.True(okReport.SpoolIncluded);
        Assert.Equal(1, okReport.SpoolFileCount);
        Assert.True(okReport.MesOutboxIncluded);
        Assert.True(okReport.TraceabilityChainVerified);
        Assert.True(okReport.RpoSloMet);
        Assert.True(okReport.RtoSloMet);

        var statusAfterSuccess = backupService.GetStatus();
        Assert.NotNull(statusAfterSuccess.LastSuccessfulRestoreDrillAt);
        var lastSuccessAt = statusAfterSuccess.LastSuccessfulRestoreDrillAt!.Value;

        // 篡改 manifest.json 中的 configVersion（未重签 HMAC），演练必须识别并失败，且保留上次成功演练时间
        manifestDoc.ConfigVersion = 999;
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifestDoc, DatabaseBackupService.ManifestJsonOpts));

        var tamperedReport = await drill.RunAsync(new RestoreDrillRequest { BackupSetPath = backup.BackupPath });
        Assert.False(tamperedReport.Success);
        Assert.False(tamperedReport.SignatureVerified);
        Assert.Contains("防篡改", tamperedReport.FailureReason);

        var statusAfterFailure = backupService.GetStatus();
        Assert.False(statusAfterFailure.LastRestoreDrillSuccess);
        Assert.Equal(lastSuccessAt, statusAfterFailure.LastSuccessfulRestoreDrillAt);
    }

    private sealed class StubBackupOptions(BackupOptions value) : IOptionsMonitor<BackupOptions>
    {
        public BackupOptions CurrentValue { get; } = value;
        public BackupOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BackupOptions, string?> listener) => null;
    }
}
