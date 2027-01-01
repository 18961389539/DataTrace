using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

/// <summary>
/// 启动建库回归：验证空库能经当前迁移链建到当前结构，并覆盖备份恢复与数据保留。
/// </summary>
public class UpgradeRegressionTests
{
    private static PalletSession NewSession(string serial, string pallet) => new()
    {
        SerialNo = serial,
        PalletCode = pallet,
        StartTime = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        Status = SessionStatus.Open
    };

    private static CollectRecord NewRecord(string serial, string pallet, int stationId = 1) => new()
    {
        SerialNo = serial,
        PalletCode = pallet,
        StationId = stationId,
        StationCode = $"ST{stationId:D3}",
        TriggerTime = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
        CompleteTime = new DateTime(2026, 12, 1, 8, 0, 1, DateTimeKind.Utc),
        DurationMs = 1000,
        ResultCode = 0,
        Judgement = Judgement.Ok,
        RecipeCode = "UPGRADE-REG"
    };

    [Fact]
    public async Task Current_version_fresh_config_and_runtime_databases_have_no_pending_migrations()
    {
        using var workspace = new TempWorkspace();
        var runtimeFactory = new RuntimeDbFactory(Path.Combine(workspace.Root, "runtime"));
        await using (var runtime = runtimeFactory.Open("202612"))
        {
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(runtime));
            Assert.Empty(runtime.Database.GetPendingMigrations());
            Assert.False(runtime.Database.HasPendingModelChanges());
        }

        await using var context = await InfrastructureContext.CreateAsync(seed: true);
        var config = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        Assert.Empty(await config.Database.GetPendingMigrationsAsync());
        Assert.False(config.Database.HasPendingModelChanges());
        // 当前版本新库必须可以直接承载配置与运行月库数据。
        Assert.True(await config.SystemSettings.AnyAsync());
        using var month = runtimeFactory.Open("202612");
        var session = NewSession("SN-NEW-DB", "P-NEW-DB");
        month.PalletSessions.Add(session);
        await month.SaveChangesAsync();
        var record = NewRecord("SN-NEW-DB", "P-NEW-DB");
        record.PalletSessionId = session.Id;
        month.CollectRecords.Add(record);
        await month.SaveChangesAsync();
        Assert.Equal(1, await month.CollectRecords.CountAsync());
    }

    [Fact]
    public async Task Backup_restore_and_rollback_preserve_runtime_and_config_data()
    {
        using var workspace = new TempWorkspace();
        var root = Path.Combine(workspace.Root, "data");
        var paths = new DataRootPaths(root);
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(paths.RuntimeDirectory);
        var runtimeFactory = new RuntimeDbFactory(paths.RuntimeDirectory);

        using (var db = runtimeFactory.Open("202611"))
        {
            var session = NewSession("SN-ROLLBACK", "P-ROLLBACK");
            db.PalletSessions.Add(session);
            db.SaveChanges();
            var record = NewRecord("SN-ROLLBACK", "P-ROLLBACK");
            record.PalletSessionId = session.Id;
            db.CollectRecords.Add(record);
            db.SaveChanges();
        }

        var backupDir = Path.Combine(workspace.Root, "rollback-backup");
        Directory.CreateDirectory(backupDir);
        SqliteConnection.ClearAllPools();
        var runtimeFile = runtimeFactory.GetPath("202611");
        File.Copy(runtimeFile, Path.Combine(backupDir, "data_202611.db"), overwrite: true);
        var configFile = paths.ConfigDbPath;
        await using (var configSeed = new ConfigDbContext(TestDatabase.ConfigOptions(configFile)))
        {
            await configSeed.Database.MigrateAsync();
            await configSeed.Database.ExecuteSqlRawAsync(
                """INSERT INTO "SystemSettings" ("Id","ScanIntervalMs","WriteRetryCount","WriteRetryDelayMs","RetentionYears","AuditRetentionYears","CurveRootPath","SpoolPath","RuntimeDbPath","CollectEnabled","MesEnabled","MesTimeoutSeconds","SimulatorAutoRun","SimulatorIntervalMs","SimulatorNgPercent","SimulatorPalletPool","ShiftStartHour","ShiftLengthHours") VALUES (1,777,3,50,3,0,'data/curves','data/spool','data/runtime',1,0,10,1,2500,8,20,8,12)""");
            await configSeed.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);");
        }
        SqliteConnection.ClearAllPools();
        File.Copy(configFile, Path.Combine(backupDir, "config.db"), overwrite: true);

        using (var opened = new RuntimeDbFactory(paths.RuntimeDirectory).Open("202611"))
        {
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(opened));
            Assert.Equal("SN-ROLLBACK", opened.CollectRecords.Single().SerialNo);
        }
        await using (var config = new ConfigDbContext(TestDatabase.ConfigOptions(configFile)))
        {
            await config.Database.ExecuteSqlRawAsync("""UPDATE "SystemSettings" SET "ScanIntervalMs" = 999 WHERE "Id" = 1""");
        }
        SqliteConnection.ClearAllPools();

        File.Copy(Path.Combine(backupDir, "data_202611.db"), runtimeFile, overwrite: true);
        File.Copy(Path.Combine(backupDir, "config.db"), configFile, overwrite: true);
        SqliteConnection.ClearAllPools();
        using (var restored = new RuntimeDbFactory(paths.RuntimeDirectory).Open("202611"))
        {
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(restored));
            Assert.Equal("SN-ROLLBACK", restored.CollectRecords.Single().SerialNo);
        }
        await using (var restoredConfig = new ConfigDbContext(TestDatabase.ConfigOptions(configFile)))
        {
            var setting = await restoredConfig.SystemSettings.AsNoTracking().SingleAsync();
            Assert.Equal(777, setting.ScanIntervalMs);
        }
    }

    [Fact]
    public void Retention_preview_identifies_expired_month_but_protects_referenced_data()
    {
        using var workspace = new TempWorkspace();
        var root = Path.Combine(workspace.Root, "data");
        var runtimeDir = Path.Combine(root, "runtime");
        Directory.CreateDirectory(runtimeDir);
        var expired = Path.Combine(runtimeDir, "data_202001.db");
        var recent = Path.Combine(runtimeDir, "data_202612.db");
        File.WriteAllBytes(expired, new byte[2048]);
        File.WriteAllBytes(recent, new byte[1024]);
        var curveDir = Path.Combine(root, "curves", "202001");
        Directory.CreateDirectory(curveDir);
        File.WriteAllBytes(Path.Combine(curveDir, "c1.bin"), new byte[512]);

        var service = new RetentionPreviewService(root);
        var report = service.Preview(new RetentionPreviewOptions
        {
            RetentionDays = 365,
            NowUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero)
        });
        Assert.Contains(report.MonthsToDelete, i => i.MonthKey == "2020-01");
        Assert.DoesNotContain(report.MonthsToDelete, i => i.MonthKey == "2026-12");
        Assert.True(report.EstimatedFreedBytes >= 2048);
        Assert.True(File.Exists(expired));

        var protectedReport = service.Preview(new RetentionPreviewOptions
        {
            RetentionDays = 365,
            NowUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero),
            ProtectedMonths = ["2020-01"]
        });
        Assert.DoesNotContain(protectedReport.MonthsToDelete, i => i.MonthKey == "2020-01");
        Assert.Contains(protectedReport.ReferencedSkipped, i => i.MonthKey == "2020-01");
        Assert.True(File.Exists(expired));
    }
}
