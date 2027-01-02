using DataTrace.Application.Configuration;
using DataTrace.Application.DataQuality;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Diagnostics;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

public sealed class DataQualityCenterTests
{
    [Fact]
    public void Scorer_computes_line_and_station_scores_and_excludes_ignored_or_repaired()
    {
        var summary = DataQualityScorer.Compute(
        [
            new DataQualityScoreInput(
                "Line-A", 1, "ST01", "压装站", 20,
                [(DataQualitySeverity.Error, DataQualityIssueStatus.Open), (DataQualitySeverity.Warning, DataQualityIssueStatus.Ignored)]),
            new DataQualityScoreInput(
                "Line-A", 2, "ST02", "终检站", 20,
                [(DataQualitySeverity.Critical, DataQualityIssueStatus.Repaired)]),
            new DataQualityScoreInput(
                "Line-B", 3, "ST03", "包装站", 40,
                [(DataQualitySeverity.Warning, DataQualityIssueStatus.Quarantined)])
        ]);

        Assert.Equal(2, summary.LineScores.Count);
        Assert.Equal(3, summary.StationScores.Count);

        var st01 = summary.StationScores.Single(s => s.StationCode == "ST01");
        Assert.Equal(92.0, st01.Score);
        Assert.Equal(1, st01.IssueCount);

        var st02 = summary.StationScores.Single(s => s.StationCode == "ST02");
        Assert.Equal(100.0, st02.Score);
        Assert.Equal(0, st02.IssueCount);

        var lineA = summary.LineScores.Single(l => l.LineName == "Line-A");
        Assert.Equal(96.0, lineA.Score);

        var lineB = summary.LineScores.Single(l => l.LineName == "Line-B");
        Assert.Equal(98.5, lineB.Score);
    }

    [Fact]
    public void DetectorRules_resolve_line_and_detect_basic_conditions()
    {
        var plc = new PlcConnection { Id = 1, Name = "PLC-Main" };
        var stWithLine = new Station { Code = "ST01", LineName = "装配一线", PlcConnection = plc };
        var stFallback = new Station { Code = "ST02", LineName = null, PlcConnection = plc };
        var stDefault = new Station { Code = "ST03", LineName = null, PlcConnection = null };

        Assert.Equal("装配一线", DataQualityDetectorRules.ResolveLineName(stWithLine, plc));
        Assert.Equal("PLC-Main", DataQualityDetectorRules.ResolveLineName(stFallback, plc));
        Assert.Equal(DataQualityDetectorRules.DefaultLineName, DataQualityDetectorRules.ResolveLineName(stDefault, null));

        var utc = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(DataQualityDetectorRules.HasPlcClockSkew(utc.AddSeconds(45), utc, 30, out var skew));
        Assert.Equal(45.0, skew, 1);
        Assert.False(DataQualityDetectorRules.HasPlcClockSkew(utc.AddSeconds(10), utc, 30, out _));

        Assert.True(DataQualityDetectorRules.IsTimeRollback(utc, utc.AddSeconds(-5)));
        Assert.True(DataQualityDetectorRules.IsTimeRollback(utc, utc.AddSeconds(5), utc.AddSeconds(2)));
        Assert.False(DataQualityDetectorRules.IsTimeRollback(utc, utc.AddSeconds(5), utc.AddSeconds(6)));

        Assert.True(DataQualityDetectorRules.IsUnitInconsistent("mm", "cm"));
        Assert.False(DataQualityDetectorRules.IsUnitInconsistent("mm", "MM"));
    }

    [Fact]
    public async Task Service_detects_all_11_kinds_generates_daily_reports_and_preserves_raw_records_with_audit()
    {
        var root = Path.Combine(Path.GetTempPath(), "dt-dq-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new DataRootPaths(root);
            Directory.CreateDirectory(paths.CurvesDirectory);
            Directory.CreateDirectory(paths.RuntimeDirectory);

            var options = new DbContextOptionsBuilder<ConfigDbContext>()
                .UseSqlite($"Data Source={paths.ConfigDbPath}")
                .Options;

            var factory = new TestConfigDbContextFactory(options);
            await using (var initDb = await factory.CreateDbContextAsync())
            {
                await initDb.Database.MigrateAsync();
            }

            var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
            var targetDay = new DateOnly(2026, 12, 24);
            var monthKey = "202612";
            var baseUtc = new DateTime(2026, 12, 24, 8, 0, 0, DateTimeKind.Utc);

            await SeedConfigAndRuntimeAsync(factory, paths, monthKey, baseUtc);

            var runtimeFactory = new RuntimeDbFactory(paths.RuntimeDirectory);
            await using var repoDb = await factory.CreateDbContextAsync();
            var configRepo = new ConfigRepository(repoDb, factory);
            var service = new DataQualityService(
                factory,
                runtimeFactory,
                configRepo,
                paths,
                gapReportService: null,
                mesReconciliation: null,
                options: new DataQualityDetectionOptions(PlcClockSkewThresholdSeconds: 30, StaleOpenSessionHours: 12),
                timeProvider: fakeTime);

            // 1. 自动生成昨日日报
            var created = await service.EnsureDailyReportsAsync();
            Assert.Equal(1, created);
            // 幂等：再次调用不重复生成
            Assert.Equal(0, await service.EnsureDailyReportsAsync());

            var report = await service.GetReportByDateAsync("2026-12-24");
            Assert.NotNull(report);
            Assert.NotEmpty(report.LineScores);
            Assert.NotEmpty(report.StationScores);
            Assert.Contains(report.LineScores, l => l.LineName == "产线A");

            var issuesPage = await service.QueryIssuesAsync(new DataQualityIssueFilter(Take: 200));
            var kinds = issuesPage.Items.Select(i => i.Kind).ToHashSet();

            Assert.Contains(DataQualityIssueKind.MissingCollection, kinds);
            Assert.Contains(DataQualityIssueKind.DuplicateCollection, kinds);
            Assert.Contains(DataQualityIssueKind.OutOfOrderCollection, kinds);
            Assert.Contains(DataQualityIssueKind.TimeRollback, kinds);
            Assert.Contains(DataQualityIssueKind.PlcClockSkew, kinds);
            Assert.Contains(DataQualityIssueKind.UnitInconsistency, kinds);
            Assert.Contains(DataQualityIssueKind.TagDataTypeChanged, kinds);
            Assert.Contains(DataQualityIssueKind.DuplicateSerialNo, kinds);
            Assert.Contains(DataQualityIssueKind.BrokenPalletChain, kinds);
            Assert.Contains(DataQualityIssueKind.MissingCurveFile, kinds);
            Assert.Contains(DataQualityIssueKind.MesLocalStateMismatch, kinds);

            // 2. 测试隔离、忽略、修复与前后审计
            var skewIssue = issuesPage.Items.First(i => i.Kind == DataQualityIssueKind.PlcClockSkew);
            var qRes = await service.QuarantineAsync(skewIssue.Id, "engineer1", "时钟偏差待排查");
            Assert.True(qRes.Success);
            Assert.Equal(DataQualityIssueStatus.Quarantined, qRes.Issue!.Status);

            var unitIssue = issuesPage.Items.First(i => i.Kind == DataQualityIssueKind.UnitInconsistency);
            var iRes = await service.IgnoreAsync(unitIssue.Id, "engineer1", "历史单位变更已确认");
            Assert.True(iRes.Success);
            Assert.Equal(DataQualityIssueStatus.Ignored, iRes.Issue!.Status);

            var mesIssue = issuesPage.Items.First(i => i.Kind == DataQualityIssueKind.MesLocalStateMismatch && i.MesOutboxItemId.HasValue);
            var rRes = await service.RepairAsync(mesIssue.Id, "admin", "重推 MES 出站");
            Assert.True(rRes.Success);
            Assert.Equal(DataQualityIssueStatus.Repaired, rRes.Issue!.Status);
            Assert.NotNull(rRes.BeforeSnapshotJson);
            Assert.NotNull(rRes.AfterSnapshotJson);

            await using (var verifyConfig = await factory.CreateDbContextAsync())
            {
                var audits = await verifyConfig.AuditLogs.AsNoTracking().ToListAsync();
                Assert.Contains(audits, a => a.Action == "DataQuality.Quarantine");
                Assert.Contains(audits, a => a.Action == "DataQuality.Ignore");
                Assert.Contains(audits, a => a.Action == "DataQuality.Repair.Before");
                Assert.Contains(audits, a => a.Action == "DataQuality.Repair.After");
            }

            // 3. 验证原始月库记录未被任何修改
            await using (var verifyRuntime = runtimeFactory.Open(monthKey))
            {
                var rawRecords = await verifyRuntime.CollectRecords.AsNoTracking().ToListAsync();
                Assert.All(rawRecords, r => Assert.False(string.IsNullOrEmpty(r.StationCode)));
                var rawSkew = rawRecords.First(r => r.Id == skewIssue.CollectRecordId);
                Assert.Equal(baseUtc.AddSeconds(120), rawSkew.PlcClockTimeUtc);
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task SeedConfigAndRuntimeAsync(
        IDbContextFactory<ConfigDbContext> factory,
        DataRootPaths paths,
        string monthKey,
        DateTime baseUtc)
    {
        await using var configDb = await factory.CreateDbContextAsync();
        configDb.SystemSettings.Add(new SystemSettings { MesEnabled = true, BusinessTimeZoneId = "UTC" });
        var plc = new PlcConnection { Name = "PLC-1", Host = "127.0.0.1", Port = 502 };
        configDb.PlcConnections.Add(plc);
        await configDb.SaveChangesAsync();

        var st1 = new Station { PlcConnectionId = plc.Id, Code = "ST01", Name = "首站", LineName = "产线A", Sequence = 1, IsFirstStation = true, Enabled = true };
        var st2 = new Station { PlcConnectionId = plc.Id, Code = "ST02", Name = "末站", LineName = "产线A", Sequence = 2, IsLastStation = true, Enabled = true };
        configDb.Stations.AddRange(st1, st2);
        await configDb.SaveChangesAsync();

        var tag1 = new TagDefinition
        {
            StationId = st1.Id,
            Name = "Force",
            Address = "D100",
            DataType = PlcDataType.Float,
            Unit = "N",
            Enabled = true
        };
        configDb.Tags.Add(tag1);
        await configDb.SaveChangesAsync();

        var runtimeFactory = new RuntimeDbFactory(paths.RuntimeDirectory);
        await using var runtimeDb = runtimeFactory.Open(monthKey);
        // 现行月库对会话流水号有唯一索引；质量扫描仍要能识别历史脏数据里的重复流水号。
        await runtimeDb.Database.ExecuteSqlRawAsync("""DROP INDEX IF EXISTS "IX_PalletSessions_SerialNo";""");

        // 会话 1：已闭环但缺 ST02（MissingCollection），且无 MES 出站（MesLocalStateMismatch）
        var ses1 = new PalletSession
        {
            SerialNo = "SN-001",
            PalletCode = "P-01",
            StartTime = baseUtc,
            StartTimeUtc = baseUtc,
            EndTime = baseUtc.AddMinutes(5),
            EndTimeUtc = baseUtc.AddMinutes(5),
            Status = SessionStatus.Closed,
            RouteSnapshot = "[{\"Code\":\"ST01\"},{\"Code\":\"ST02\"}]"
        };
        // 会话 2：流水号与 ses1 重复（DuplicateSerialNo），且包含乱序/重复/时钟偏差/时间回拨
        var ses2 = new PalletSession
        {
            SerialNo = "SN-001",
            PalletCode = "P-02",
            StartTime = baseUtc.AddMinutes(10),
            StartTimeUtc = baseUtc.AddMinutes(10),
            EndTime = baseUtc.AddMinutes(15),
            EndTimeUtc = baseUtc.AddMinutes(15),
            Status = SessionStatus.Closed
        };
        // 会话 3：长期 Open（BrokenPalletChain）
        var ses3 = new PalletSession
        {
            SerialNo = "SN-003",
            PalletCode = "P-03",
            StartTime = baseUtc.AddHours(-2),
            StartTimeUtc = baseUtc.AddHours(-2),
            Status = SessionStatus.Open
        };
        runtimeDb.PalletSessions.AddRange(ses1, ses2, ses3);
        await runtimeDb.SaveChangesAsync();

        // ses1 在 ST01 的记录：带 PLC 时钟偏差 + 单位不一致 + 类型变化 + 缺失曲线文件
        var rec1 = new CollectRecord
        {
            PalletSessionId = ses1.Id,
            SerialNo = "SN-001",
            PalletCode = "P-01",
            StationId = st1.Id,
            StationCode = st1.Code,
            TriggerTime = baseUtc,
            TriggerTimeUtc = baseUtc,
            CompleteTime = baseUtc.AddSeconds(1),
            CompleteTimeUtc = baseUtc.AddSeconds(1),
            ServerTimeUtc = baseUtc,
            PlcClockTimeUtc = baseUtc.AddSeconds(120)
        };
        // ses2 先 ST02 后 ST01（OutOfOrderCollection）且 ST01 触发时间早于 rec1（TimeRollback）
        var rec2 = new CollectRecord
        {
            PalletSessionId = ses2.Id,
            SerialNo = "SN-001",
            PalletCode = "P-02",
            StationId = st2.Id,
            StationCode = st2.Code,
            TriggerTime = baseUtc.AddSeconds(-30),
            TriggerTimeUtc = baseUtc.AddSeconds(-30),
            CompleteTime = baseUtc.AddSeconds(-29),
            CompleteTimeUtc = baseUtc.AddSeconds(-29)
        };
        var rec3 = new CollectRecord
        {
            PalletSessionId = ses2.Id,
            SerialNo = "SN-001",
            PalletCode = "P-02",
            StationId = st1.Id,
            StationCode = st1.Code,
            TriggerTime = baseUtc.AddSeconds(-10),
            TriggerTimeUtc = baseUtc.AddSeconds(-10),
            CompleteTime = baseUtc.AddSeconds(-9),
            CompleteTimeUtc = baseUtc.AddSeconds(-9)
        };
        // ses2 在 ST01 重复采集（DuplicateCollection）
        var rec4 = new CollectRecord
        {
            PalletSessionId = ses2.Id,
            SerialNo = "SN-001",
            PalletCode = "P-02",
            StationId = st1.Id,
            StationCode = st1.Code,
            TriggerTime = baseUtc.AddSeconds(5),
            TriggerTimeUtc = baseUtc.AddSeconds(5),
            CompleteTime = baseUtc.AddSeconds(6),
            CompleteTimeUtc = baseUtc.AddSeconds(6)
        };
        runtimeDb.CollectRecords.AddRange(rec1, rec2, rec3, rec4);
        await runtimeDb.SaveChangesAsync();

        runtimeDb.TagValues.Add(new TagValue
        {
            CollectRecordId = rec1.Id,
            TagId = tag1.Id,
            TagName = tag1.Name,
            UnitSnapshot = "kN",
            DataType = PlcDataType.Int32,
            NumericValue = 100
        });

        runtimeDb.CurveRecords.Add(new CurveRecord
        {
            CollectRecordId = rec1.Id,
            CurveCode = "PRESS-01",
            CurveName = "压装曲线",
            RelativePath = "202612/missing-curve.curve",
            FileSize = 1024
        });
        await runtimeDb.SaveChangesAsync();

        // ses2 的 MES Outbox 处于 DeadLetter（MesLocalStateMismatch）
        configDb.MesOutbox.Add(new MesOutboxItem
        {
            MonthKey = monthKey,
            PalletSessionId = ses2.Id,
            SerialNo = ses2.SerialNo,
            PalletCode = ses2.PalletCode,
            PayloadJson = "{}",
            Status = MesOutboxStatus.DeadLetter,
            LastError = "HTTP 500",
            CreatedAt = baseUtc,
            LastAttemptAt = baseUtc
        });
        await configDb.SaveChangesAsync();
    }

    private sealed class TestConfigDbContextFactory(DbContextOptions<ConfigDbContext> options)
        : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext() => new(options);
        public Task<ConfigDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ConfigDbContext(options));
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
