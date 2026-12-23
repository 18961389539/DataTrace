using System.Text.Json;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

/// <summary>
/// 升级回归套件：每次数据库模型变化自动验证当前版本新库、上一版本与多个历史版本库、
/// 配置库、运行月库、备份恢复、数据保留与回滚。CI 的迁移检查与质量门禁都会运行本组用例。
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
    public void Previous_and_multiple_historical_runtime_schema_versions_upgrade_and_preserve_data()
    {
        using var workspace = new TempWorkspace();
        var versions = new List<int> { 0 };
        versions.AddRange(Enumerable.Range(1, RuntimeSchema.CurrentVersion - 1));
        foreach (var version in versions)
        {
            var root = Path.Combine(workspace.Root, $"v{version}");
            var factory = new RuntimeDbFactory(root);
            var monthKey = version % 2 == 0 ? "202610" : "202611";
            using (var db = factory.Open(monthKey))
            {
                var session = NewSession($"SN-V{version}", $"P-V{version}");
                db.PalletSessions.Add(session);
                db.SaveChanges();
                var record = NewRecord($"SN-V{version}", $"P-V{version}");
                record.PalletSessionId = session.Id;
                db.CollectRecords.Add(record);
                db.SaveChanges();

                if (version == 0)
                {
                    db.Database.ExecuteSqlRaw("""DELETE FROM "RuntimeSchemaVersion" """);
                }
                else
                {
                    db.Database.ExecuteSqlRaw("""UPDATE "RuntimeSchemaVersion" SET "Version" = {0} WHERE "Id" = 1""", version);
                }
            }

            SqliteConnection.ClearAllPools();
            var reopened = new RuntimeDbFactory(root);
            using var upgraded = reopened.Open(monthKey);
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(upgraded));
            Assert.Equal($"SN-V{version}", upgraded.CollectRecords.AsNoTracking().Single().SerialNo);
            Assert.Equal($"P-V{version}", upgraded.PalletSessions.AsNoTracking().Single().PalletCode);
        }
    }

    [Fact]
    public async Task Historical_config_databases_from_multiple_migration_points_upgrade_and_keep_settings()
    {
        using var workspace = new TempWorkspace();
        var migrations = GetConfigMigrations();
        Assert.True(migrations.Count >= 3, "配置库至少应有多个历史迁移点");
        var targets = new[]
        {
            migrations[0],
            migrations[migrations.Count / 2],
            migrations[^2]
        };

        foreach (var target in targets)
        {
            var path = Path.Combine(workspace.Root, $"config-{target}.db");
            var options = TestDatabase.ConfigOptions(path);
            await using (var old = new ConfigDbContext(options))
            {
                await old.GetService<IMigrator>().MigrateAsync(target);
                await old.Database.ExecuteSqlRawAsync(
                    """INSERT INTO "SystemSettings" ("Id","ScanIntervalMs","WriteRetryCount","WriteRetryDelayMs","RetentionYears","AuditRetentionYears","CurveRootPath","SpoolPath","RuntimeDbPath","CollectEnabled","MesEnabled","MesTimeoutSeconds","SimulatorAutoRun","SimulatorIntervalMs","SimulatorNgPercent","SimulatorPalletPool","ShiftStartHour","ShiftLengthHours") VALUES (1,321,3,50,3,0,'data/curves','data/spool','data/runtime',1,0,10,1,2500,8,20,8,12)""");
            }

            await using var upgraded = new ConfigDbContext(options);
            await upgraded.Database.MigrateAsync();
            Assert.Empty(await upgraded.Database.GetPendingMigrationsAsync());
            Assert.False(upgraded.Database.HasPendingModelChanges());
            var setting = await upgraded.SystemSettings.AsNoTracking().SingleAsync();
            Assert.Equal(321, setting.ScanIntervalMs);
            await upgraded.Database.ExecuteSqlRawAsync("""UPDATE "SystemSettings" SET "ScanIntervalMs" = 456 WHERE "Id" = 1""");
            await upgraded.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Historyless_config_databases_from_multiple_versions_are_taken_over_with_migration_defaults()
    {
        using var workspace = new TempWorkspace();
        var migrations = GetConfigMigrations();
        Assert.True(migrations.Count >= 3, "配置库至少应有多个历史迁移点");
        var targets = new[]
        {
            migrations[0],
            migrations[migrations.Count / 2],
            migrations[^2],
            migrations[^1]
        };

        foreach (var target in targets)
        {
            var caseRoot = Path.Combine(workspace.Root, "takeover-" + target);
            Directory.CreateDirectory(caseRoot);
            var configPath = Path.Combine(caseRoot, "config.db");
            var options = TestDatabase.ConfigOptions(configPath);
            await using (var legacy = new ConfigDbContext(options))
            {
                await legacy.GetService<IMigrator>().MigrateAsync(target);
                await legacy.Database.ExecuteSqlRawAsync(
                    """INSERT INTO "SystemSettings" ("Id","ScanIntervalMs","WriteRetryCount","WriteRetryDelayMs","RetentionYears","AuditRetentionYears","CurveRootPath","SpoolPath","RuntimeDbPath","CollectEnabled","MesEnabled","MesTimeoutSeconds","SimulatorAutoRun","SimulatorIntervalMs","SimulatorNgPercent","SimulatorPalletPool","ShiftStartHour","ShiftLengthHours") VALUES (1,321,3,50,3,0,'data/curves','data/spool','data/runtime',1,0,10,1,2500,8,20,8,12)""");
                // 模拟现场丢失迁移历史的库：结构停留在某个历史版本，启动时必须走接管路径。
                await legacy.Database.ExecuteSqlRawAsync("""DROP TABLE "__EFMigrationsHistory" """);
                await legacy.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            }

            SqliteConnection.ClearAllPools();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataTraceInfrastructure(caseRoot);
            await using (var provider = services.BuildServiceProvider())
            {
                using (var scope = provider.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>()
                        .SeedAsync(seedDemoLine: false);
                }
            }

            SqliteConnection.ClearAllPools();

            await using (var upgraded = new ConfigDbContext(options))
            {
                Assert.Empty(await upgraded.Database.GetPendingMigrationsAsync());
                var setting = await upgraded.SystemSettings.AsNoTracking().SingleAsync();
                Assert.Equal(321, setting.ScanIntervalMs);
                // 新列必须拿到迁移声明的默认值，而不是 CLR 的 0，否则配置修订校验会拒绝启动。
                Assert.Equal(30, setting.MesAcceptedTimeoutMinutes);
                Assert.Equal(MesReceiptMode.LegacyHttp2xx, setting.MesReceiptMode);
                Assert.Equal("success", setting.MesSuccessField);
                Assert.Equal("", setting.BusinessTimeZoneId);
                var tables = await upgraded.Database
                    .SqlQueryRaw<string>("""SELECT "name" AS "Value" FROM sqlite_master WHERE "type" = 'table'""")
                    .ToListAsync();
                foreach (var table in new[]
                         {
                             "ConfigurationReviewEntries",
                             "RecipeRecalculationRuns",
                             "CurveBaselineVersions",
                             "FaultKnowledgeCases"
                         })
                {
                    Assert.Contains(table, tables);
                }
            }
        }
    }

    [Fact]
    public async Task Backup_restore_and_rollback_preserve_runtime_and_config_data_after_upgrade()
    {
        using var workspace = new TempWorkspace();
        var root = Path.Combine(workspace.Root, "data");
        var paths = new DataRootPaths(root);
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(paths.RuntimeDirectory);
        var runtimeFactory = new RuntimeDbFactory(paths.RuntimeDirectory);

        // 1) 老版本运行月库 + 配置库备份
        using (var db = runtimeFactory.Open("202611"))
        {
            var session = NewSession("SN-ROLLBACK", "P-ROLLBACK");
            db.PalletSessions.Add(session);
            db.SaveChanges();
            var record = NewRecord("SN-ROLLBACK", "P-ROLLBACK");
            record.PalletSessionId = session.Id;
            db.CollectRecords.Add(record);
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("""UPDATE "RuntimeSchemaVersion" SET "Version" = {0} WHERE "Id" = 1""", RuntimeSchema.CurrentVersion - 1);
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

        // 2) 升级（运行月库自动迁移到最新、配置库写入新值）
        using (var upgraded = new RuntimeDbFactory(paths.RuntimeDirectory).Open("202611"))
        {
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(upgraded));
            Assert.Equal("SN-ROLLBACK", upgraded.CollectRecords.Single().SerialNo);
        }
        await using (var config = new ConfigDbContext(TestDatabase.ConfigOptions(configFile)))
        {
            await config.Database.ExecuteSqlRawAsync("""UPDATE "SystemSettings" SET "ScanIntervalMs" = 999 WHERE "Id" = 1""");
        }
        SqliteConnection.ClearAllPools();

        // 3) 回滚：从升级前备份恢复并验证旧数据/配置完整、仍可再次升级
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

    private static List<string> GetConfigMigrations()
    {
        var options = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        using var db = new ConfigDbContext(options);
        return db.Database.GetMigrations().ToList();
    }
}
