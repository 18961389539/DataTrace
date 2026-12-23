using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class ShiftHandoverServiceTests
{
    private static readonly DateTime Shift1Start = new(2026, 12, 22, 8, 0, 0, DateTimeKind.Local);
    private static readonly DateTime Shift1End = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Local);

    [Fact]
    public async Task Generate_creates_one_draft_with_metrics_anomalies_auto_items_and_audit()
    {
        await using var harness = new Harness();
        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 5, 0, DateTimeKind.Local);

        var draft = await harness.Service.GenerateDraftAsync(Shift1Start, Shift1End, "operator1");

        Assert.True(draft.Id > 0);
        Assert.Equal("20261222-0800", draft.ShiftCode);
        Assert.Equal("2026-12-22 白班", draft.ShiftLabel);
        Assert.Equal("白班", draft.ShiftName);
        Assert.Equal(ShiftHandoverStatus.Draft, draft.Status);
        Assert.Equal("operator1", draft.GeneratedBy);
        Assert.Equal(harness.Clock.LocalNow, draft.GeneratedAt);
        Assert.Equal(1200, draft.Metrics.PlannedQuantity);
        Assert.Equal(1168, draft.Metrics.ActualQuantity);
        Assert.Equal(1142, draft.Metrics.GoodQuantity);
        Assert.Equal(26, draft.Metrics.DefectQuantity);
        Assert.Equal(2, draft.Metrics.UnresolvedAlarmCount);
        Assert.Equal(5, draft.Metrics.PendingMesCount);
        Assert.Equal(1142d / 1168, draft.Metrics.PassRate, 6);
        Assert.Equal("测试摘要", draft.AutoSummary);
        Assert.Equal(3, draft.Anomalies.Count);
        Assert.Equal("ST020 通信超时（12 次）", draft.Anomalies[0].Title);
        Assert.Equal("/alarms", draft.Anomalies[0].LinkUrl);
        Assert.Equal(2, draft.Items.Count);
        Assert.All(draft.Items, item =>
        {
            Assert.Equal(ShiftHandoverItemOrigin.Auto, item.Origin);
            Assert.Equal(ShiftHandoverItemStatus.Open, item.Status);
        });
        Assert.Equal(1, harness.Generator.Calls);
        Assert.Contains(harness.Audits, item => item == "operator1:Generate:20261222-0800");

        var again = await harness.Service.GenerateDraftAsync(Shift1Start, Shift1End, "operator2");
        Assert.Equal(draft.Id, again.Id);
        Assert.Equal("operator1", again.GeneratedBy);
        Assert.Equal(1, harness.Generator.Calls);
        Assert.Equal(1, harness.Audits.Count(item => item.StartsWith("operator1:Generate:", StringComparison.Ordinal)));
        await using var verify = harness.Factory.CreateDbContext();
        Assert.Equal(1, await verify.ShiftHandoverReports.CountAsync());
        Assert.Equal(3, await verify.ShiftHandoverAnomalies.CountAsync());
        Assert.Equal(2, await verify.ShiftHandoverItems.CountAsync());

        var byShift = await harness.Service.GetByShiftAsync("20261222-0800");
        Assert.NotNull(byShift);
        Assert.Equal(draft.Id, byShift!.Id);
        Assert.Equal(draft.Metrics, byShift.Metrics);
        Assert.Equal(draft.Anomalies.Select(item => item.Title), byShift.Anomalies.Select(item => item.Title));
    }

    [Fact]
    public async Task Manual_supplement_add_complete_delete_and_acknowledge_persist_and_lock_the_report()
    {
        await using var harness = new Harness();
        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 5, 0, DateTimeKind.Local);
        var draft = await harness.Service.GenerateDraftAsync(Shift1Start, Shift1End, "operator1");

        var supplemented = await harness.Service.UpdateManualSupplementAsync(draft.Id, "  现场补充说明  ", "operator1");
        Assert.Equal("现场补充说明", supplemented.ManualSupplement);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.AddItemAsync(draft.Id, "   ", null, "operator1"));
        var added = await harness.Service.AddItemAsync(draft.Id, " 手动事项 A ", "/quality/incidents/7", "operator1");
        var manual = added.Items.Single(item => item.Text == "手动事项 A");
        Assert.Equal(ShiftHandoverItemOrigin.Manual, manual.Origin);
        Assert.Equal(ShiftHandoverItemStatus.Open, manual.Status);
        Assert.Equal("operator1", manual.CreatedBy);
        Assert.Equal("/quality/incidents/7", manual.LinkUrl);

        var addedSecond = await harness.Service.AddItemAsync(draft.Id, "手动事项 B", "javascript:alert(1)", "operator1");
        var second = addedSecond.Items.Single(item => item.Text == "手动事项 B");
        Assert.Null(second.LinkUrl);
        var deleted = await harness.Service.DeleteItemAsync(draft.Id, second.Id, "operator1");
        Assert.DoesNotContain(deleted.Items, item => item.Id == second.Id);

        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 10, 0, DateTimeKind.Local);
        var completed = await harness.Service.SetItemStatusAsync(draft.Id, manual.Id, ShiftHandoverItemStatus.Completed, "operator1");
        var completedItem = completed.Items.Single(item => item.Id == manual.Id);
        Assert.Equal(ShiftHandoverItemStatus.Completed, completedItem.Status);
        Assert.Equal("operator1", completedItem.CompletedBy);
        Assert.Equal(harness.Clock.LocalNow, completedItem.CompletedAt);

        var reopened = await harness.Service.SetItemStatusAsync(draft.Id, manual.Id, ShiftHandoverItemStatus.Open, "operator1");
        Assert.Null(reopened.Items.Single(item => item.Id == manual.Id).CompletedAt);
        await harness.Service.SetItemStatusAsync(draft.Id, manual.Id, ShiftHandoverItemStatus.Completed, "operator1");

        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 15, 0, DateTimeKind.Local);
        var acknowledged = await harness.Service.AcknowledgeAsync(draft.Id, "next_shift", "  已核对并接收  ");
        Assert.Equal(ShiftHandoverStatus.Acknowledged, acknowledged.Status);
        Assert.True(acknowledged.IsAcknowledged);
        Assert.False(acknowledged.CanEdit);
        Assert.Equal("next_shift", acknowledged.AcknowledgedBy);
        Assert.Equal(harness.Clock.LocalNow, acknowledged.AcknowledgedAt);
        Assert.Equal("已核对并接收", acknowledged.AcknowledgeNote);
        Assert.Contains(acknowledged.Items, item => item.Text == "手动事项 A" && item.Status == ShiftHandoverItemStatus.Completed);

        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 20, 0, DateTimeKind.Local);
        var repeated = await harness.Service.AcknowledgeAsync(draft.Id, "someone_else", "changed");
        Assert.Equal("next_shift", repeated.AcknowledgedBy);
        Assert.Equal("已核对并接收", repeated.AcknowledgeNote);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.UpdateManualSupplementAsync(draft.Id, "锁定后修改", "operator1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.AddItemAsync(draft.Id, "锁定后新增", null, "operator1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.SetItemStatusAsync(draft.Id, manual.Id, ShiftHandoverItemStatus.Open, "operator1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.DeleteItemAsync(draft.Id, manual.Id, "operator1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.RefreshDraftAsync(draft.Id, "operator1"));
        Assert.Contains(harness.Audits, item => item == "operator1:UpdateManualSupplement:20261222-0800");
        Assert.Contains(harness.Audits, item => item == "operator1:AddItem:20261222-0800");
        Assert.Contains(harness.Audits, item => item == "next_shift:Acknowledge:20261222-0800");
        Assert.Equal(1, harness.Audits.Count(item => item.StartsWith("next_shift:Acknowledge:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Next_shift_draft_carries_over_only_open_items_and_does_not_duplicate_same_source()
    {
        await using var harness = new Harness();
        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 5, 0, DateTimeKind.Local);
        harness.Generator.Factory = (_, _, _) => Content(
            autoItems:
            [
                new ShiftHandoverItemDraft("检查 ST020 网络连接与通信状态", "/alarms", "查看报警记录", "alarm:20:comm"),
                new ShiftHandoverItemDraft("复核 ST030 压装工装", "/quality/trend-prediction", "查看趋势预测", "trend:30")
            ]);
        var first = await harness.Service.GenerateDraftAsync(Shift1Start, Shift1End, "day_operator");
        var firstTrend = first.Items.Single(item => item.Text == "复核 ST030 压装工装");
        await harness.Service.SetItemStatusAsync(first.Id, firstTrend.Id, ShiftHandoverItemStatus.Completed, "day_operator");
        await harness.Service.AddItemAsync(first.Id, "未完成事项 A", null, "day_operator");
        first = await harness.Service.AcknowledgeAsync(first.Id, "next_shift", "已接收");

        var shift2Start = Shift1End;
        var shift2End = Shift1End.AddHours(12);
        harness.Clock.LocalNow = shift2Start.AddMinutes(5);
        harness.Generator.Factory = (_, _, _) => Content(
            planned: 900, autoItems:
            [
                new ShiftHandoverItemDraft("核对夜班首件", "/reports", "查看报表", "night:first-piece")
            ]);
        var second = await harness.Service.GenerateDraftAsync(shift2Start, shift2End, "night_operator");

        Assert.Equal("2026-12-22 夜班", second.ShiftLabel);
        var carriedAlarm = second.Items.Single(item => item.Text == "检查 ST020 网络连接与通信状态");
        Assert.Equal(ShiftHandoverItemOrigin.CarriedOver, carriedAlarm.Origin);
        Assert.Equal(ShiftHandoverItemStatus.Open, carriedAlarm.Status);
        Assert.Equal(first.Id, carriedAlarm.CarriedOverFromReportId);
        Assert.Equal("2026-12-22 白班", carriedAlarm.CarriedOverFromShiftLabel);
        Assert.Equal("night_operator", carriedAlarm.CreatedBy);
        var carriedManual = second.Items.Single(item => item.Text == "未完成事项 A");
        Assert.Equal(ShiftHandoverItemOrigin.CarriedOver, carriedManual.Origin);
        Assert.Equal("2026-12-22 白班", carriedManual.CarriedOverFromShiftLabel);
        Assert.DoesNotContain(second.Items, item => item.Text == "复核 ST030 压装工装");
        Assert.Contains(second.Items, item => item.Text == "核对夜班首件" && item.Origin == ShiftHandoverItemOrigin.Auto);
        Assert.Equal(2, second.CarriedOverItemCount);

        var shift3Start = shift2End;
        harness.Clock.LocalNow = shift3Start.AddMinutes(5);
        harness.Generator.Factory = (_, _, _) => Content(
            planned: 1000, autoItems:
            [
                new ShiftHandoverItemDraft("检查 ST020 网络连接与通信状态", "/alarms", "查看报警记录", "alarm:20:comm"),
                new ShiftHandoverItemDraft("核对白班首件", "/reports", "查看报表", "day:first-piece")
            ]);
        var third = await harness.Service.GenerateDraftAsync(shift3Start, shift3Start.AddHours(12), "day_operator2");

        Assert.Single(third.Items, item => item.Text == "检查 ST020 网络连接与通信状态");
        var continuedManual = third.Items.Single(item => item.Text == "未完成事项 A");
        Assert.Equal(ShiftHandoverItemOrigin.CarriedOver, continuedManual.Origin);
        Assert.Equal(second.Id, continuedManual.CarriedOverFromReportId);
        Assert.Equal("2026-12-22 夜班", continuedManual.CarriedOverFromShiftLabel);
        Assert.Contains(third.Items, item => item.Text == "核对夜班首件" && item.Origin == ShiftHandoverItemOrigin.CarriedOver);
        Assert.Contains(third.Items, item => item.Text == "核对白班首件" && item.Origin == ShiftHandoverItemOrigin.Auto);
    }

    [Fact]
    public async Task Refresh_updates_metrics_and_auto_items_while_preserving_manual_content_and_auto_status()
    {
        await using var harness = new Harness();
        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 5, 0, DateTimeKind.Local);
        harness.Generator.Factory = (_, _, _) => new GeneratedShiftHandoverContent(
            new ShiftHandoverMetrics(1200, 1168, 1142, 26, 2, 5),
            "首次摘要",
            [new ShiftHandoverAnomalyDraft(ShiftHandoverAnomalyKind.Alarm, "ST020 通信超时（12 次）", "旧详情", "/alarms", "查看报警记录", 95)],
            [
                new ShiftHandoverItemDraft("自动事项 A", "/alarms", "查看报警记录", "key:a"),
                new ShiftHandoverItemDraft("自动事项 B", null, null, "key:b")
            ]);
        var draft = await harness.Service.GenerateDraftAsync(Shift1Start, Shift1End, "operator1");
        var autoA = draft.Items.Single(item => item.Text == "自动事项 A");
        await harness.Service.SetItemStatusAsync(draft.Id, autoA.Id, ShiftHandoverItemStatus.Completed, "operator1");
        await harness.Service.UpdateManualSupplementAsync(draft.Id, "人工补充保留", "operator1");
        await harness.Service.AddItemAsync(draft.Id, "人工事项保留", "/quality/incidents/7", "operator1");

        harness.Generator.Factory = (_, _, _) => new GeneratedShiftHandoverContent(
            new ShiftHandoverMetrics(1300, 1250, 1210, 40, 1, 2),
            "刷新后的摘要",
            [new ShiftHandoverAnomalyDraft(ShiftHandoverAnomalyKind.Trend, "ST030 压装压力均值持续上升", "新详情", "/quality/trend-prediction", "查看趋势预测", 98)],
            [
                new ShiftHandoverItemDraft("自动事项 A（更新）", "/alarms", "查看报警记录", "key:a"),
                new ShiftHandoverItemDraft("自动事项 C", "/quality/defect-analysis", "查看分析", "key:c")
            ]);
        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 30, 0, DateTimeKind.Local);

        var refreshed = await harness.Service.RefreshDraftAsync(draft.Id, "engineer1");

        Assert.Equal(1300, refreshed.Metrics.PlannedQuantity);
        Assert.Equal(1250, refreshed.Metrics.ActualQuantity);
        Assert.Equal(1210, refreshed.Metrics.GoodQuantity);
        Assert.Equal(40, refreshed.Metrics.DefectQuantity);
        Assert.Equal(1, refreshed.Metrics.UnresolvedAlarmCount);
        Assert.Equal(2, refreshed.Metrics.PendingMesCount);
        Assert.Equal("刷新后的摘要", refreshed.AutoSummary);
        var anomaly = Assert.Single(refreshed.Anomalies);
        Assert.Equal("ST030 压装压力均值持续上升", anomaly.Title);
        Assert.Equal("人工补充保留", refreshed.ManualSupplement);
        Assert.Contains(refreshed.Items, item => item.Text == "人工事项保留" && item.Origin == ShiftHandoverItemOrigin.Manual);
        var updatedA = refreshed.Items.Single(item => item.Text == "自动事项 A（更新）");
        Assert.Equal(autoA.Id, updatedA.Id);
        Assert.Equal(ShiftHandoverItemStatus.Completed, updatedA.Status);
        Assert.Equal("operator1", updatedA.CompletedBy);
        Assert.DoesNotContain(refreshed.Items, item => item.Text == "自动事项 B");
        Assert.Contains(refreshed.Items, item => item.Text == "自动事项 C" && item.Origin == ShiftHandoverItemOrigin.Auto && item.Status == ShiftHandoverItemStatus.Open);
        Assert.Contains(harness.Audits, item => item == "engineer1:Refresh:20261222-0800");
    }

    [Fact]
    public async Task Ensure_completed_shift_draft_and_list_shifts_use_configured_shift_boundaries()
    {
        await using var harness = new Harness();
        harness.Clock.LocalNow = new DateTime(2026, 12, 22, 20, 5, 0, DateTimeKind.Local);
        var now = harness.Clock.LocalNow;

        var before = await harness.Service.ListShiftsAsync(now, 3);
        Assert.Equal(3, before.Count);
        Assert.Equal("20261222-2000", before[0].ShiftCode);
        Assert.Equal("2026-12-22 夜班", before[0].ShiftLabel);
        Assert.False(before[0].IsCompleted);
        Assert.Null(before[0].ReportId);
        Assert.Equal("20261222-0800", before[1].ShiftCode);
        Assert.Equal("2026-12-22 白班", before[1].ShiftLabel);
        Assert.True(before[1].IsCompleted);
        Assert.Equal("20261221-2000", before[2].ShiftCode);
        Assert.Equal("2026-12-21 夜班", before[2].ShiftLabel);

        var ensured = await harness.Service.EnsureCompletedShiftDraftAsync(now, "系统");
        Assert.NotNull(ensured);
        Assert.Equal("20261222-0800", ensured!.ShiftCode);
        Assert.Equal("系统", ensured.GeneratedBy);
        var again = await harness.Service.EnsureCompletedShiftDraftAsync(now, "系统");
        Assert.Equal(ensured.Id, again!.Id);
        Assert.Equal(1, harness.Generator.Calls);

        var after = await harness.Service.ListShiftsAsync(now, 3);
        Assert.Equal(ensured.Id, after[1].ReportId);
        Assert.Equal(ShiftHandoverStatus.Draft, after[1].Status);
        Assert.Null(after[0].ReportId);

        var boundary = new DateTime(2026, 12, 22, 20, 0, 0, DateTimeKind.Local);
        var atBoundary = await harness.Service.ListShiftsAsync(boundary, 2);
        Assert.Equal("20261222-2000", atBoundary[0].ShiftCode);
        Assert.Equal("20261222-0800", atBoundary[1].ShiftCode);
        Assert.Equal(ensured.Id, atBoundary[1].ReportId);
    }

    [Fact]
    public async Task Service_validates_windows_actors_and_missing_reports()
    {
        await using var harness = new Harness();
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.GenerateDraftAsync(Shift1End, Shift1Start, "operator1"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.GenerateDraftAsync(Shift1Start, Shift1Start, "operator1"));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Service.GenerateDraftAsync(Shift1Start, Shift1End, "  "));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.UpdateManualSupplementAsync(999, "x", "operator1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Service.AcknowledgeAsync(999, "operator1", null));
        Assert.Null(await harness.Service.GetByShiftAsync(""));
    }

    [Fact]
    public async Task Auto_draft_background_service_ensures_completed_shift_draft_with_system_actor()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(_serviceForHost.Object)
            .BuildServiceProvider();
        var hosted = new ShiftHandoverAutoDraftService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            null,
            TimeSpan.FromMilliseconds(10));

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && _serviceForHost.Invocations.Count == 0)
            {
                await Task.Delay(20);
            }
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
            hosted.Dispose();
        }

        _serviceForHost.Verify(
            item => item.EnsureCompletedShiftDraftAsync(It.IsAny<DateTime>(), "系统", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }

    private readonly Mock<IShiftHandoverService> _serviceForHost = CreateHostServiceMock();

    private static Mock<IShiftHandoverService> CreateHostServiceMock()
    {
        var mock = new Mock<IShiftHandoverService>();
        mock.Setup(item => item.EnsureCompletedShiftDraftAsync(It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ShiftHandoverReportDetail?)null);
        return mock;
    }

    private static GeneratedShiftHandoverContent Content(
        int planned = 1200,
        IReadOnlyList<ShiftHandoverItemDraft>? autoItems = null)
        => new(
            new ShiftHandoverMetrics(planned, 1168, 1142, 26, 2, 5),
            "测试摘要",
            [
                new ShiftHandoverAnomalyDraft(ShiftHandoverAnomalyKind.Alarm, "ST020 通信超时（12 次）", "详情", "/alarms", "查看报警记录", 95),
                new ShiftHandoverAnomalyDraft(ShiftHandoverAnomalyKind.Trend, "ST030 压装压力均值持续上升", "详情", "/quality/trend-prediction", "查看趋势预测", 90),
                new ShiftHandoverAnomalyDraft(ShiftHandoverAnomalyKind.DefectCause, "零部件批次 B024 不良率偏高", "详情", "/quality/defect-analysis", "查看分析", 85)
            ],
            autoItems ??
            [
                new ShiftHandoverItemDraft("检查 ST020 网络连接", "/alarms", "查看报警记录", "alarm:20"),
                new ShiftHandoverItemDraft("复核 ST030 压装工装", "/quality/trend-prediction", "查看趋势预测", "trend:30")
            ]);

    private sealed class MutableClock : TimeProvider
    {
        public DateTime LocalNow { get; set; } = Shift1End;

        public override DateTimeOffset GetUtcNow()
            => new DateTimeOffset(DateTime.SpecifyKind(LocalNow, DateTimeKind.Local)).ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
    }

    private sealed class StubGenerator : IShiftHandoverContentGenerator
    {
        public Func<DateTime, DateTime, DateTime, GeneratedShiftHandoverContent> Factory { get; set; }
            = (_, _, _) => Content();

        public int Calls { get; private set; }

        public Task<GeneratedShiftHandoverContent> GenerateAsync(
            DateTime shiftStart,
            DateTime shiftEnd,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Factory(shiftStart, shiftEnd, now));
        }
    }

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"dt-handover-service-{Guid.NewGuid():N}.db");

        public Harness()
        {
            Factory = new TestFactory(_path);
            using (var db = Factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
            }

            Config = new FakeConfigRepository
            {
                Snapshot = new AppConfigurationSnapshot
                {
                    Settings = new SystemSettings { ShiftStartHour = 8, ShiftLengthHours = 12 }
                }
            };
            Clock = new MutableClock { LocalNow = Shift1End };
            Audit = new Mock<IAuditLogger>();
            Audit.Setup(item => item.WriteAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .Callback<string, string, string, string?, string?, string?, CancellationToken, string, string, string?, string?>(
                    (actor, action, _, key, _, _, _, _, _, _, _) => Audits.Add($"{actor}:{action}:{key}"))
                .Returns(Task.CompletedTask);
            Generator = new StubGenerator();
            Service = new ShiftHandoverService(Factory, Generator, Config, Audit.Object, Clock);
        }

        public TestFactory Factory { get; }
        public FakeConfigRepository Config { get; }
        public MutableClock Clock { get; }
        public Mock<IAuditLogger> Audit { get; }
        public List<string> Audits { get; } = [];
        public StubGenerator Generator { get; }
        public ShiftHandoverService Service { get; }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch
                {
                    // 临时测试文件清理失败不影响结论。
                }
            }

            return ValueTask.CompletedTask;
        }
    }
}
