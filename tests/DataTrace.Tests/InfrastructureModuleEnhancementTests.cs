using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DataTrace.Tests;

public class QueryPlanAndScaleEnhancementTests
{
    [Fact]
    public async Task Query_plan_analyzer_inspects_runtime_and_config_queries()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Root);
        using (var db = factory.Open("202612"))
        {
            var report = QueryPlanAnalyzer.Analyze(db, QueryPlanAnalyzer.RuntimeQueries);
            Assert.Equal(QueryPlanAnalyzer.RuntimeQueries.Count, report.Findings.Count);
            Assert.All(report.Findings, finding =>
            {
                Assert.NotEmpty(finding.Details);
                Assert.DoesNotContain("执行查询计划失败", string.Join(" ", finding.Details));
            });
            // 各查询结果中至少有一条命中索引或明确扫描详情
            Assert.Contains(report.Findings, f => f.Details.Count > 0);
        }

        await using var context = await InfrastructureContext.CreateAsync(seed: true);
        var configDb = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var configReport = QueryPlanAnalyzer.Analyze(configDb, QueryPlanAnalyzer.ConfigQueries);
        Assert.Equal(QueryPlanAnalyzer.ConfigQueries.Count, configReport.Findings.Count);
        Assert.All(configReport.Findings, f => Assert.DoesNotContain("执行查询计划失败", string.Join(" ", f.Details)));
    }

    [Fact]
    public void Query_performance_baselines_cover_required_scale_points()
    {
        Assert.Equal(3, QueryPerformanceBaselines.All.Count);
        Assert.Equal(1_000_000, QueryPerformanceBaselines.ForRecords(1_000_000).RecordCount);
        Assert.Equal(5_000_000, QueryPerformanceBaselines.ForRecords(5_000_000).RecordCount);
        Assert.Equal(10_000_000, QueryPerformanceBaselines.ForRecords(10_000_000).RecordCount);
        Assert.Empty(QueryPerformanceBaselines.Evaluate(QueryPerformanceBaselines.ForRecords(1_000_000), 100, 200));
        Assert.Equal(2, QueryPerformanceBaselines.Evaluate(QueryPerformanceBaselines.ForRecords(1_000_000), 300, 700).Count);
        Assert.Equal(36, QueryPerformanceBaselines.ThirtySixMonthBaseline.HistoricalMonthDatabases);
    }

    [Fact]
    public async Task Runtime_query_supports_readonly_archived_tier_bounded_guards_and_monthly_health_report()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datatrace-p19-{Guid.NewGuid():N}");
        var runtimeDir = Path.Combine(root, "runtime");
        var archiveDir = Path.Combine(root, "archive", "runtime");
        Directory.CreateDirectory(runtimeDir);
        Directory.CreateDirectory(archiveDir);
        try
        {
            var factory = new RuntimeDbFactory(runtimeDir, archiveRoot: archiveDir);
            await using (var hot = factory.Open("202612"))
            {
                hot.CollectRecords.Add(new CollectRecord
                {
                    StationId = 1,
                    StationCode = "ST01",
                    PalletCode = "P001",
                    SerialNo = "SN-HOT-1",
                    TriggerTime = new DateTime(2026, 12, 1, 10, 0, 0),
                    CompleteTime = new DateTime(2026, 12, 1, 10, 0, 1),
                    DurationMs = 100,
                    Judgement = Judgement.Ok,
                    ResultCode = 0
                });
                await hot.SaveChangesAsync();
            }

            await using (var coldSeed = factory.Open("202401"))
            {
                coldSeed.CollectRecords.Add(new CollectRecord
                {
                    StationId = 1,
                    StationCode = "ST01",
                    PalletCode = "P002",
                    SerialNo = "SN-COLD-1",
                    TriggerTime = new DateTime(2024, 1, 1, 10, 0, 0),
                    CompleteTime = new DateTime(2024, 1, 1, 10, 0, 1),
                    DurationMs = 100,
                    Judgement = Judgement.Ok,
                    ResultCode = 0
                });
                await coldSeed.SaveChangesAsync();
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Move(factory.GetPath("202401"), factory.GetArchivedPath("202401"));

            var service = new RuntimeQueryService(factory);
            Assert.Equal(["202612"], service.ListMonthKeys(tier: MonthStorageTier.Hot));
            Assert.Equal(["202401"], service.ListMonthKeys(tier: MonthStorageTier.Archived));
            Assert.Equal(["202401", "202612"], service.ListMonthKeys(tier: MonthStorageTier.All));

            // 归档库以只读模式打开，仍可追溯审计，但禁止写入。
            await using (var ro = factory.OpenForQuery("202401"))
            {
                var count = await ro.CollectRecords.CountAsync();
                Assert.Equal(1, count);
                ro.CollectRecords.Add(new CollectRecord
                {
                    StationId = 1,
                    StationCode = "ST01",
                    PalletCode = "P003",
                    SerialNo = "SN-FAIL",
                    TriggerTime = DateTime.Now,
                    CompleteTime = DateTime.Now
                });
                await Assert.ThrowsAnyAsync<Exception>(() => ro.SaveChangesAsync());
            }

            // 禁止无条件全表加载与深分页。
            Assert.Throws<ArgumentOutOfRangeException>(() => RuntimeQueryService.GuardBoundedQuery(1000, 0, true, false));
            Assert.Throws<InvalidOperationException>(() => RuntimeQueryService.GuardBoundedQuery(50, 60_000, true, false));
            Assert.Throws<InvalidOperationException>(() => RuntimeQueryService.GuardBoundedQuery(200, 2000, false, false));

            // 每月库容量与索引健康报告。
            var health = await service.GetMonthlyHealthReportAsync();
            Assert.Equal(2, health.TotalMonths);
            Assert.Equal(2, health.TotalCollectRecords);
            Assert.Contains(health.Months, m => m.MonthKey == "202401" && m.IsReadOnly && m.Tier == "Archived" && m.AllQueriesUseIndex);
            Assert.Contains(health.Months, m => m.MonthKey == "202612" && !m.IsReadOnly && m.Tier == "Hot" && m.AllQueriesUseIndex);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Sqlite_scale_assessor_detects_within_near_and_exceeded()
    {
        var within = SqliteScaleAssessor.Assess(new DatabaseScaleSnapshot(5, 2, 10_000, 500_000, 100_000, 2, 1));
        Assert.Equal(DatabaseScaleVerdict.WithinBoundary, within.Verdict);
        Assert.False(within.ShouldConsiderServerDatabase);

        var near = SqliteScaleAssessor.Assess(new DatabaseScaleSnapshot(18, 2, 10_000, 500_000, 100_000, 2, 1));
        Assert.Equal(DatabaseScaleVerdict.NearBoundary, near.Verdict);

        var exceeded = SqliteScaleAssessor.Assess(new DatabaseScaleSnapshot(30, 10, 200_000, 5_000_000, 3_000_000, 16, 5));
        Assert.Equal(DatabaseScaleVerdict.Exceeded, exceeded.Verdict);
        Assert.True(exceeded.ShouldConsiderServerDatabase);
        Assert.NotEmpty(exceeded.Recommendations);

        var adapter = new SqliteDialectAdapter();
        Assert.Equal("SQLite", adapter.ProviderName);
        Assert.False(adapter.SupportsConcurrentWriters);
        Assert.NotEmpty(SqliteScaleAssessor.DocumentedBoundaries);
    }
}

public class DatabaseUpgradeAndRepairEnhancementTests
{
    [Fact]
    public void Empty_database_initializes_at_current_schema_version()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Root);
        using var db = factory.Open("202612");
        Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(db));
        Assert.Empty(db.Database.GetPendingMigrations());
        Assert.True(File.Exists(factory.GetPath("202612")));
    }

    [Fact]
    public void Multiple_month_databases_upgrade_independently_and_keep_existing_data()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Root);

        using (var october = factory.Open("202610"))
        {
            october.PalletSessions.Add(SampleSession());
            october.SaveChanges();
            october.CollectRecords.Add(SampleRecord("OCT-1", "P-OCT"));
            october.SaveChanges();
        }

        using (var november = factory.Open("202611"))
        {
            november.PalletSessions.Add(SampleSession());
            november.SaveChanges();
            november.CollectRecords.Add(SampleRecord("NOV-1", "P-NOV"));
            november.SaveChanges();
        }

        // 模拟旧版本月库：把结构版本降到 1 并移除后续补丁列，重新打开应自动升级且保留旧数据。
        using (var old = factory.Open("202610"))
        {
            old.Database.ExecuteSqlRaw("""UPDATE "RuntimeSchemaVersion" SET "Version" = 1 WHERE "Id" = 1""");
        }

        var reopenedFactory = new RuntimeDbFactory(workspace.Root);
        using (var upgraded = reopenedFactory.Open("202610"))
        {
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(upgraded));
            Assert.Equal("OCT-1", upgraded.CollectRecords.Single().SerialNo);
            upgraded.CollectRecords.Add(SampleRecord("OCT-2", "P-OCT"));
            upgraded.SaveChanges();
            Assert.Equal(2, upgraded.CollectRecords.Count());
        }

        using var nov = reopenedFactory.Open("202611");
        Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(nov));
        Assert.Equal("NOV-1", nov.CollectRecords.Single().SerialNo);
        Assert.Equal(2, reopenedFactory.ListMonthKeys().Count);
    }

    [Fact]
    public void Interrupted_upgrade_and_corrupt_database_are_recoverable()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Root);
        using (var db = factory.Open("202612"))
        {
            db.PalletSessions.Add(SampleSession());
            db.SaveChanges();
            db.CollectRecords.Add(SampleRecord("SN-RECOVER", "P1"));
            db.SaveChanges();
        }

        // 模拟中断：版本表停在 7；重新打开应从断点继续升级到最新并保留数据。
        using (var db = factory.Open("202612"))
        {
            db.Database.ExecuteSqlRaw("""UPDATE "RuntimeSchemaVersion" SET "Version" = 7 WHERE "Id" = 1""");
        }

        using (var recovered = new RuntimeDbFactory(workspace.Root).Open("202612"))
        {
            Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(recovered));
            Assert.Equal("SN-RECOVER", recovered.CollectRecords.Single().SerialNo);
        }

        // 损坏月库被隔离并抛出，随后重新打开自动重建可用月库。
        var corruptMonthPath = factory.GetPath("202613");
        File.WriteAllText(corruptMonthPath, "not a sqlite database");
        var corruptFactory = new RuntimeDbFactory(workspace.Root);
        var error = Assert.Throws<MonthDatabaseCorruptException>(() => corruptFactory.Open("202613"));
        Assert.Equal("202613", error.MonthKey);
        Assert.DoesNotContain("202613", corruptFactory.ListMonthKeys());
        using var fresh = corruptFactory.Open("202613");
        Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(fresh));
    }

    [Fact]
    public void Backup_copy_restore_and_re_migration_preserve_data()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Root);
        string serial;
        using (var db = factory.Open("202612"))
        {
            db.PalletSessions.Add(SampleSession());
            db.SaveChanges();
            var record = SampleRecord("SN-BACKUP", "P1");
            db.CollectRecords.Add(record);
            db.SaveChanges();
            serial = record.SerialNo;
        }

        var backupDir = Path.Combine(workspace.Root, "test-backup");
        Directory.CreateDirectory(backupDir);
        var backupFile = Path.Combine(backupDir, "data_202612.db");
        SqliteConnection.ClearAllPools();
        File.Copy(factory.GetPath("202612"), backupFile, overwrite: true);

        // 模拟故障：当前月库删除后从备份文件恢复，回退到旧版本后再次迁移
        SqliteConnection.ClearAllPools();
        File.Delete(factory.GetPath("202612"));
        File.Copy(backupFile, factory.GetPath("202612"), overwrite: true);

        var restoredFactory = new RuntimeDbFactory(workspace.Root);
        using (var restored = restoredFactory.Open("202612"))
        {
            Assert.Equal(serial, restored.CollectRecords.Single().SerialNo);
            restored.Database.ExecuteSqlRaw("""UPDATE "RuntimeSchemaVersion" SET "Version" = 5 WHERE "Id" = 1""");
        }

        using var remigrated = new RuntimeDbFactory(workspace.Root).Open("202612");
        Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(remigrated));
        Assert.Equal(serial, remigrated.CollectRecords.Single().SerialNo);
        remigrated.PalletSessions.Add(SampleSession(2, "P2", "SN-2"));
        remigrated.SaveChanges();
        remigrated.CollectRecords.Add(SampleRecord("SN-NEW", "P2", sessionId: 2));
        remigrated.SaveChanges();
        Assert.Equal(2, remigrated.CollectRecords.Count());
    }

    [Fact]
    public async Task Repair_tool_diagnoses_dry_run_and_applies_controlled_fixes()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Root);
        using (var db = factory.Open("202612"))
        {
            db.PalletSessions.Add(new PalletSession
            {
                Id = 1,
                SerialNo = "SN-1",
                PalletCode = "P-1",
                StartTime = DateTime.UtcNow,
                Status = SessionStatus.Open
            });
            db.SaveChanges();

            using var conn = new SqliteConnection($"Data Source={factory.GetPath("202612")}");
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys = OFF;";
                pragma.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO "CurveRecords" ("CollectRecordId","CurveDefinitionId","CurveCode","CurveName","PositionIndex","PointCount","RelativePath","FileSize","Crc32")
                    VALUES (999999, 1, 'C1', '曲线1', 0, 10, 'missing.bin', 100, 0);
                    INSERT INTO "MesOutboxIntents" ("EventId","MonthKey","PalletSessionId","SerialNo","PalletCode","CreatedAt","PayloadJson")
                    VALUES ('evt-orphan','202612',999999,'SN-X','P-X','2026-12-19T00:00:00','{}');
                    """;
                cmd.ExecuteNonQuery();
            }
        }

        var service = new DataRepairService(factory);
        var dryRun = await service.RunAsync(new DataRepairOptions(DryRun: true, RepairOrphanCurves: true, RepairOrphanOutbox: true));
        Assert.True(dryRun.DryRun);
        Assert.Contains(dryRun.Issues, i => i.Kind == DataRepairIssueKind.OrphanCurve);
        Assert.Contains(dryRun.Issues, i => i.Kind == DataRepairIssueKind.OrphanOutbox);
        Assert.Empty(dryRun.Actions);

        var applied = await service.RunAsync(new DataRepairOptions(DryRun: false, RepairOrphanCurves: true, RepairOrphanOutbox: true));
        Assert.False(applied.DryRun);
        Assert.Equal(2, applied.Actions.Count);
        var after = await service.DiagnoseAsync();
        Assert.DoesNotContain(after.Issues, i => i.Kind is DataRepairIssueKind.OrphanCurve or DataRepairIssueKind.OrphanOutbox);

        // 损坏月库：只读诊断报告，经授权后隔离
        File.WriteAllText(factory.GetPath("202613"), "corrupt");
        var corruptDiagnose = await service.RunAsync(new DataRepairOptions(DryRun: true));
        Assert.Contains(corruptDiagnose.Issues, i => i.Kind == DataRepairIssueKind.CorruptMonthDatabase);
        var quarantined = await service.RunAsync(new DataRepairOptions(DryRun: false, QuarantineCorruptMonths: true));
        Assert.Contains(quarantined.Actions, a => a.Contains("202613"));
        Assert.DoesNotContain("202613", factory.ListMonthKeys());
    }

    private static PalletSession SampleSession(long id = 1, string palletCode = "P-1", string serialNo = "SN-1")
        => new()
        {
            Id = id,
            SerialNo = serialNo,
            PalletCode = palletCode,
            StartTime = new DateTime(2026, 12, 19, 8, 0, 0),
            Status = SessionStatus.Open
        };

    private static CollectRecord SampleRecord(string serialNo, string palletCode, long sessionId = 1)
        => new()
        {
            PalletSessionId = sessionId,
            SerialNo = serialNo,
            PalletCode = palletCode,
            StationId = 1,
            StationCode = "ST010",
            TriggerTime = new DateTime(2026, 12, 19, 8, 0, 0),
            CompleteTime = new DateTime(2026, 12, 19, 8, 0, 1),
            DurationMs = 1000,
            ResultCode = 0,
            Judgement = Judgement.Ok,
            RecipeCode = "R1"
        };
}
