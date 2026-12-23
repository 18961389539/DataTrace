using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

namespace DataTrace.Tests;

/// <summary>
/// 数据库与存储模块测试：会话游标分页、跨月并发闸门、容量预测、自动分级归档/恢复、
/// 按客户/产线/数据类型保留策略、完整性检查、低负载维护与可选远程数据库能力报告。
/// </summary>
public sealed class StorageGovernanceTests
{
    private static readonly DateTime FixedNow = new(2026, 12, 20, 4, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime localNow) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow()
            => new(DateTime.SpecifyKind(localNow, DateTimeKind.Utc));
    }

    private static PalletSession ClosedSession(string pallet, DateTime start)
        => new()
        {
            SerialNo = $"SN-{pallet}",
            PalletCode = pallet,
            StartTime = start,
            EndTime = start.AddMinutes(2),
            Status = SessionStatus.Closed,
            Judgement = Judgement.Ok
        };

    private static async Task SeedSessionAsync(RuntimeDbFactory factory, string month, string pallet, DateTime start)
    {
        await using var db = factory.Open(month);
        db.PalletSessions.Add(ClosedSession(pallet, start));
        await db.SaveChangesAsync();
    }

    // ---------- 会话游标分页 ----------

    [Fact]
    public async Task Session_query_cursor_paginates_across_months_without_duplicates_or_omissions()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        var curves = new CurveFileStore(workspace.Path("curves"));
        var sessions = new ActiveSessionStore(config, TestDatabase.FactoryFor(config));
        var queries = new RuntimeQueryService(factory);
        var store = new RuntimeStore(factory, curves, sessions, queries);

        await SeedSessionAsync(factory, "202601", "P1", new DateTime(2026, 1, 10, 10, 0, 0));
        await SeedSessionAsync(factory, "202601", "P2", new DateTime(2026, 1, 10, 10, 0, 0));
        await SeedSessionAsync(factory, "202601", "P3", new DateTime(2026, 1, 9, 10, 0, 0));
        await SeedSessionAsync(factory, "202602", "P4", new DateTime(2026, 2, 5, 9, 0, 0));
        await SeedSessionAsync(factory, "202602", "P5", new DateTime(2026, 2, 4, 9, 0, 0));

        var baseRequest = new SessionQueryRequest
        {
            From = new DateTime(2026, 1, 1),
            To = new DateTime(2026, 2, 28, 23, 59, 59),
            Take = 2
        };

        var page1 = await store.QuerySessionsAsync(baseRequest);
        Assert.Equal(5, page1.Total);
        Assert.Equal(2, page1.Items.Count);
        Assert.NotNull(page1.NextCursor);

        var page2 = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = baseRequest.From,
            To = baseRequest.To,
            Take = 2,
            AfterCursor = page1.NextCursor
        });
        Assert.Equal(5, page2.Total);
        Assert.Equal(2, page2.Items.Count);
        Assert.NotNull(page2.NextCursor);

        var page3 = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = baseRequest.From,
            To = baseRequest.To,
            Take = 2,
            AfterCursor = page2.NextCursor
        });
        Assert.Equal(5, page3.Total);
        Assert.Single(page3.Items);
        Assert.Null(page3.NextCursor);

        var all = page1.Items.Concat(page2.Items).Concat(page3.Items).ToList();
        Assert.Equal(5, all.Select(x => x.Session.PalletCode).Distinct().Count());
        Assert.Equal(["P4", "P5", "P2", "P1", "P3"], all.Select(x => x.Session.PalletCode).ToList());

        // 游标与过滤条件绑定：换过滤条件后旧游标失效，不会泄漏其它筛选结果。
        var differentFilter = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = baseRequest.From,
            To = baseRequest.To,
            SerialNo = "P4",
            Take = 2,
            AfterCursor = page1.NextCursor
        });
        Assert.Equal(1, differentFilter.Total);
        Assert.Equal("P4", Assert.Single(differentFilter.Items).Session.PalletCode);

        // 游标损坏/失效时回退到第一页，并继续下发新游标以便恢复翻页。
        var invalidCursor = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = baseRequest.From,
            To = baseRequest.To,
            Take = 2,
            AfterCursor = "invalid-cursor"
        });
        Assert.Equal(["P4", "P5"], invalidCursor.Items.Select(x => x.Session.PalletCode).ToList());
        Assert.NotNull(invalidCursor.NextCursor);

        // 旧页码分页方式保持兼容。
        var skipPage = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = baseRequest.From,
            To = baseRequest.To,
            Skip = 2,
            Take = 2
        });
        Assert.Equal(["P2", "P1"], skipPage.Items.Select(x => x.Session.PalletCode).ToList());
    }

    [Fact]
    public async Task Cross_month_reads_are_bounded_by_max_concurrent_month_reads()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        await SeedSessionAsync(factory, "202601", "A", new DateTime(2026, 1, 2, 8, 0, 0));
        await SeedSessionAsync(factory, "202602", "B", new DateTime(2026, 2, 2, 8, 0, 0));
        var service = new RuntimeQueryService(factory, options: new RuntimeQueryOptions
        {
            MaxConcurrentMonthReads = 1
        });

        var active = 0;
        var maxActive = 0;
        var gate = new object();
        async Task Work(string operation)
        {
            await service.ForEachMonthAsync(operation, async (_, _, token) =>
            {
                var current = Interlocked.Increment(ref active);
                lock (gate)
                {
                    maxActive = Math.Max(maxActive, current);
                }

                await Task.Delay(40, token);
                Interlocked.Decrement(ref active);
            });
        }

        await Task.WhenAll(Work("gate.a"), Work("gate.b"));
        Assert.Equal(1, maxActive);
    }

    // ---------- 容量预测、分级归档与保留策略 ----------

    [Fact]
    public async Task Forecast_reports_growth_projection_and_disk_status()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        Directory.CreateDirectory(paths.RuntimeDirectory);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
        // 给历史月份写入实际文件大小，形成增长趋势。
        var previous = new DateTime(2026, 11, 1);
        for (var i = 0; i < 3; i++)
        {
            var month = previous.AddMonths(i - 2).ToString("yyyyMM");
            File.WriteAllBytes(Path.Combine(paths.RuntimeDirectory, $"data_{month}.db"),
                new byte[(i + 1) * 1024 * 1024]);
        }

        var service = new StorageGovernanceService(
            paths, runtime, options: new StorageLifecycleOptions
            {
                ForecastHistoryMonths = 6,
                ForecastWarningDays = 30,
                ForecastCriticalDays = 7
            }, clock: new FixedTimeProvider(FixedNow));

        var forecast = await service.ForecastCapacityAsync();

        Assert.True(forecast.UsedBytes >= 6L * 1024 * 1024);
        Assert.True(forecast.MonthlyGrowthBytes > 0);
        Assert.True(forecast.DailyGrowthBytes > 0);
        Assert.NotEmpty(forecast.History);
        Assert.Contains(forecast.History, x => x.Bytes > 0);
        Assert.True(forecast.Projected90DaysBytes >= forecast.Projected30DaysBytes);
        Assert.True(forecast.Projected30DaysBytes >= forecast.UsedBytes);
        Assert.InRange(forecast.Status, StorageForecastStatus.Healthy, StorageForecastStatus.Critical);
        Assert.False(string.IsNullOrWhiteSpace(forecast.Summary));
    }

    [Fact]
    public async Task Tiering_archives_closed_old_months_skips_blocked_and_restores_bundle()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
        var clock = new FixedTimeProvider(FixedNow);
        var options = new StorageLifecycleOptions
        {
            HotMonths = 2,
            ArchiveDirectory = "storage-archive"
        };
        var service = new StorageGovernanceService(paths, runtime, options: options, clock: clock);

        await SeedSessionAsync(runtime, "202609", "OLD1", new DateTime(2026, 9, 2, 8, 0, 0));
        await SeedSessionAsync(runtime, "202610", "OLD2", new DateTime(2026, 10, 2, 8, 0, 0));
        // 开放会话月份必须跳过，不能归档。
        await using (var blocked = runtime.Open("202608"))
        {
            blocked.PalletSessions.Add(new PalletSession
            {
                SerialNo = "SN-OPEN",
                PalletCode = "OPEN",
                StartTime = new DateTime(2026, 8, 2, 8, 0, 0),
                Status = SessionStatus.Open
            });
            await blocked.SaveChangesAsync();
        }

        // 添加待归档曲线目录。
        var curveDir = Path.Combine(paths.CurvesDirectory, "2026", "09");
        Directory.CreateDirectory(curveDir);
        File.WriteAllText(Path.Combine(curveDir, "curve.dtcurve"), "data");

        var preview = await service.RunTieringAsync(dryRun: true);
        Assert.True(preview.DryRun);
        Assert.Contains(preview.Moves, m => m.MonthKey == "202609");
        Assert.Contains(preview.Moves, m => m.MonthKey == "202610");
        Assert.Contains(preview.SkippedMonths, x => x.StartsWith("202608", StringComparison.Ordinal));
        Assert.True(File.Exists(runtime.GetPath("202609")));

        var executed = await service.RunTieringAsync(dryRun: false);
        Assert.Contains(executed.Moves, m => m.MonthKey == "202609" && m.Operation == StorageTierOperation.Archive);
        Assert.False(File.Exists(runtime.GetPath("202609")));
        Assert.False(File.Exists(runtime.GetPath("202610")));
        Assert.True(File.Exists(runtime.GetPath("202608")));
        var archiveRoot = Path.Combine(root, "storage-archive");
        Assert.True(File.Exists(Path.Combine(archiveRoot, "runtime", "data_202609.db")));
        Assert.True(File.Exists(Path.Combine(archiveRoot, "curves", "2026", "09", "curve.dtcurve")));

        var archived = await service.ListArchivedAsync();
        Assert.Equal(2, archived.Count);
        Assert.Contains(archived, x => x.MonthKey == "202609" && x.Bytes > 0);

        var restored = await service.RestoreArchivedMonthAsync("202609");
        Assert.Contains(restored.Moves, m => m.MonthKey == "202609" && m.Operation == StorageTierOperation.Restore);
        Assert.True(File.Exists(runtime.GetPath("202609")));
        Assert.False(File.Exists(Path.Combine(archiveRoot, "runtime", "data_202609.db")));
        var remaining = await service.ListArchivedAsync();
        Assert.Equal("202610", Assert.Single(remaining).MonthKey);
    }

    [Fact]
    public async Task Retention_policy_prefers_data_type_then_line_then_customer_and_purges_expired_archive()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
        var clock = new FixedTimeProvider(FixedNow);
        var options = new StorageLifecycleOptions
        {
            CustomerId = "CUST-A",
            LineName = "LINE-1",
            HotMonths = 2,
            DefaultRetentionDays = 365,
            RetentionRules =
            [
                new StorageRetentionRule { Scope = StorageRetentionScope.Default, Target = "*", RetentionDays = 730 },
                new StorageRetentionRule { Scope = StorageRetentionScope.Customer, Target = "CUST-A", RetentionDays = 500 },
                new StorageRetentionRule { Scope = StorageRetentionScope.Line, Target = "LINE-1", RetentionDays = 200 },
                new StorageRetentionRule { Scope = StorageRetentionScope.DataType, Target = "Curve", RetentionDays = 90 },
                new StorageRetentionRule { Scope = StorageRetentionScope.DataType, Target = "MonthDatabase", RetentionDays = 100 },
                new StorageRetentionRule { Scope = StorageRetentionScope.DataType, Target = "ArchivedMonth", RetentionDays = 30 }
            ]
        };
        var service = new StorageGovernanceService(paths, runtime, options: options, clock: clock);

        var policy = await service.GetRetentionPolicyAsync();
        Assert.Equal(90, policy.EffectiveRules.Single(x => x.DataType == StorageDataType.Curve).RetentionDays);
        Assert.Equal(100, policy.EffectiveRules.Single(x => x.DataType == StorageDataType.MonthDatabase).RetentionDays);
        Assert.Equal(30, policy.EffectiveRules.Single(x => x.DataType == StorageDataType.ArchivedMonth).RetentionDays);
        Assert.Equal(200, policy.EffectiveRules.Single(x => x.DataType == StorageDataType.Archive).RetentionDays);
        Assert.Equal(200, policy.EffectiveRules.Single(x => x.DataType == StorageDataType.Backup).RetentionDays);
        Assert.Contains("Curve", policy.EffectiveRules.Single(x => x.DataType == StorageDataType.Curve).Source);

        // 构造一个早已过期的归档月份与独立过期曲线目录。
        await SeedSessionAsync(runtime, "202001", "ARCH", new DateTime(2020, 1, 2, 8, 0, 0));
        var curveDir = Path.Combine(paths.CurvesDirectory, "2019", "01");
        Directory.CreateDirectory(curveDir);
        File.WriteAllText(Path.Combine(curveDir, "old.dtcurve"), "old");
        var archive = await service.RunTieringAsync(dryRun: false);
        Assert.Contains(archive.Moves, m => m.MonthKey == "202001");

        var preview = await service.RunRetentionAsync(dryRun: true);
        Assert.True(preview.DryRun);
        Assert.Contains(preview.Candidates, x => x.DataType == StorageDataType.ArchivedMonth && x.MonthKey == "202001" && !x.Protected);
        Assert.Contains(preview.Candidates, x => x.DataType == StorageDataType.Curve && x.MonthKey == "201901" && !x.Protected);
        Assert.Single(await service.ListArchivedAsync());
        Assert.True(Directory.Exists(curveDir));

        var executed = await service.RunRetentionAsync(dryRun: false);
        Assert.Contains(executed.Deleted, x => x.Contains("202001", StringComparison.Ordinal));
        Assert.Contains(executed.Deleted, x => x.Contains("Curve/201901", StringComparison.Ordinal));
        Assert.Empty(await service.ListArchivedAsync());
        Assert.False(Directory.Exists(curveDir));
        Assert.True(File.Exists(runtime.GetPath("202001")) == false);
    }

    // ---------- 完整性检查与维护 ----------

    [Fact]
    public async Task Integrity_check_detects_missing_curve_and_archive_files_and_reports_counts()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
        var clock = new FixedTimeProvider(FixedNow);
        var service = new StorageGovernanceService(paths, runtime, options: new StorageLifecycleOptions(), clock: clock);

        await using (var db = runtime.Open("202611"))
        {
            var session = ClosedSession("P-INT", new DateTime(2026, 11, 2, 8, 0, 0));
            db.PalletSessions.Add(session);
            await db.SaveChangesAsync();
            var record = new CollectRecord
            {
                PalletSessionId = session.Id,
                SerialNo = "SN-P-INT",
                PalletCode = "P-INT",
                StationId = 10,
                StationCode = "OP10",
                TriggerTime = new DateTime(2026, 11, 2, 8, 0, 0),
                CompleteTime = new DateTime(2026, 11, 2, 8, 0, 1),
                DurationMs = 1000,
                ResultCode = 0,
                Judgement = Judgement.Ok,
                RecipeCode = "R-A",
                ArchivePath = "2026/11/missing.jpg"
            };
            db.CollectRecords.Add(record);
            await db.SaveChangesAsync();
            db.CurveRecords.Add(new CurveRecord
            {
                CollectRecordId = record.Id,
                CurveDefinitionId = 1,
                CurveCode = "C1",
                CurveName = "压力曲线",
                RelativePath = "2026/11/missing.dtcurve",
                PointCount = 10
            });
            await db.SaveChangesAsync();
        }

        var report = await service.CheckIntegrityAsync();

        Assert.False(report.IsHealthy);
        Assert.Equal(1, report.DatabaseCount);
        Assert.Equal(1, report.CurveCount);
        Assert.Equal(1, report.ArchiveCount);
        Assert.True(report.IndexAssociationCount > 0);
        Assert.Contains(report.Findings, x => x.Kind == "curve-file-missing");
        Assert.Contains(report.Findings, x => x.Kind == "archive-file-missing");
        Assert.DoesNotContain(report.Findings, x => x.Severity == "Critical");
    }

    [Fact]
    public async Task Maintenance_checkpoints_wal_and_optimizes_runtime_databases()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
        var barrier = new DataMaintenanceBarrier();
        var clock = new FixedTimeProvider(FixedNow);
        var service = new StorageGovernanceService(paths, runtime, barrier: barrier,
            options: new StorageLifecycleOptions { MaintenanceWindowStart = "03:00", MaintenanceWindowEnd = "05:00" },
            clock: clock);

        await SeedSessionAsync(runtime, "202611", "M1", new DateTime(2026, 11, 2, 8, 0, 0));
        await SeedSessionAsync(runtime, "202612", "M2", new DateTime(2026, 12, 2, 8, 0, 0));

        var preview = await service.RunMaintenanceAsync(dryRun: true, trigger: "test");
        Assert.True(preview.DryRun);
        Assert.Equal(2, preview.Databases.Count);
        Assert.All(preview.Databases, x => Assert.Equal("dry-run", x.CheckpointResult));

        var executed = await service.RunMaintenanceAsync(dryRun: false, trigger: "test");
        Assert.False(executed.DryRun);
        Assert.Equal("test", executed.Trigger);
        Assert.Equal(2, executed.Databases.Count);
        Assert.All(executed.Databases, x => Assert.True(
            x.CheckpointResult == "ok" || x.CheckpointResult.StartsWith("busy=", StringComparison.Ordinal),
            $"unexpected checkpoint result: {x.CheckpointResult}"));
        Assert.All(executed.Databases, x => Assert.Equal("ok", x.OptimizeResult));
        Assert.True(executed.ReclaimedBytes >= 0);
        Assert.Contains(executed.Notes, x => x.Contains("写屏障", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Provider_report_exposes_optional_postgresql_and_sql_server_capabilities()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);

        var sqlite = new StorageGovernanceService(paths, runtime);
        var sqliteReport = sqlite.GetProviderReport();
        Assert.Equal("SQLite", sqliteReport.ActiveProvider);
        Assert.False(sqliteReport.IsRemoteProviderConfigured);
        Assert.Contains(sqliteReport.Providers, p => p.Provider == "SQLite" && p.Active);
        Assert.Contains(sqliteReport.Providers, p => p.Provider == "PostgreSQL" && p.Implemented && p.SupportsServerSideBackup);
        Assert.Contains(sqliteReport.Providers, p => p.Provider == "SQL Server" && p.SupportsConcurrentWriters);

        var remote = new StorageGovernanceService(
            paths, runtime,
            activeProvider: "PostgreSQL",
            remoteConnectionString: "Host=db.local;Database=datatrace;Username=dt;Password=secret");
        var remoteReport = remote.GetProviderReport();
        Assert.Equal("PostgreSQL", remoteReport.ActiveProvider);
        Assert.True(remoteReport.IsRemoteProviderConfigured);
        Assert.DoesNotContain(remoteReport.Warnings, w => w.Contains("连接字符串为空", StringComparison.Ordinal));
        Assert.DoesNotContain(remoteReport.Warnings, w => w.Contains("缺少 Host=", StringComparison.Ordinal));
        Assert.Contains(remoteReport.Warnings, w => w.Contains("SQLite 月库为主存储", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lifecycle_hosted_service_respects_disabled_switches_and_runs_tiering_when_enabled()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("root");
        Directory.CreateDirectory(root);
        var paths = new DataRootPaths(root);
        var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
        var clock = new FixedTimeProvider(FixedNow);
        var options = new StorageLifecycleOptions
        {
            AutoTieringEnabled = true,
            HotMonths = 2,
            MaintenanceEnabled = false
        };
        var governance = new StorageGovernanceService(paths, runtime, options: options, clock: clock);
        await SeedSessionAsync(runtime, "202609", "HOST", new DateTime(2026, 9, 2, 8, 0, 0));
        var hosted = new StorageLifecycleHostedService(governance, options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<StorageLifecycleHostedService>.Instance, clock);

        await hosted.RunOnceAsync(FixedNow);
        Assert.False(File.Exists(runtime.GetPath("202609")));
        Assert.Single(await governance.ListArchivedAsync());
    }
}
