using System.Diagnostics;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>P1-1 统一时间模型验收测试。</summary>
public class UnifiedTimeModelAcceptanceTests
{
    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public async Task Plc_server_and_display_time_sources_are_explicitly_labeled_and_stored_as_pure_utc()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var settings = harness.Snapshot.Settings.Clone();
        settings.BusinessTimeZoneId = "Asia/Shanghai";
        settings.ShiftStartHour = 8;
        settings.ShiftLengthHours = 12;
        await harness.ConfigRepository.SaveSettingsAsync(settings);
        await harness.RefreshSnapshotAsync();

        var snapshot = harness.Snapshot;
        var station = snapshot.Stations.Single(s => s.Code == "ST010");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 6, 15, 2, 30, 0, TimeSpan.Zero));
        var coordinator = new CollectSessionCoordinator(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger.Instance,
            clock);

        static CollectAssessment CreateAssessment() => new()
        {
            TagValues = [],
            Products = [new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok }],
            Curves = []
        };

        // 1. 带 PLC 时钟采集：来源标识为 PlcClock，同时保留 ServerTimeUtc 与 PlcClockTimeUtc
        var plcWall = new DateTime(2026, 6, 15, 10, 29, 55, DateTimeKind.Unspecified);
        var plcResult = await coordinator.PersistAsync(
            station, snapshot, "PALLET-PLC", plcWall, Stopwatch.StartNew(), null,
            CreateAssessment(), null, CancellationToken.None, plcClockWallTime: plcWall);

        Assert.Equal(TimeSource.PlcClock, plcResult.Record.TriggerTimeSource);
        Assert.Equal(new DateTime(2026, 6, 15, 2, 29, 55, DateTimeKind.Utc), plcResult.Record.PlcClockTimeUtc);
        Assert.Equal(new DateTime(2026, 6, 15, 2, 30, 0, DateTimeKind.Utc), plcResult.Record.ServerTimeUtc);
        Assert.Equal(DateTimeKind.Utc, plcResult.Record.TriggerTime.Kind);
        Assert.Equal(plcResult.Record.TriggerTimeUtc, plcResult.Record.TriggerTime);

        // 2. 无 PLC 时钟采集：来源标识为 ServerUtc
        clock.Advance(TimeSpan.FromMinutes(1));
        var serverTriggerUtc = clock.GetUtcNow().UtcDateTime;
        var serverResult = await coordinator.PersistAsync(
            station, snapshot, "PALLET-SRV", serverTriggerUtc, Stopwatch.StartNew(), null,
            CreateAssessment(), null, CancellationToken.None);

        Assert.True(plcResult.Record.Id > 0);
        Assert.True(serverResult.Record.Id > 0);
        Assert.Equal(TimeSource.ServerUtc, serverResult.Record.TriggerTimeSource);
        Assert.Null(serverResult.Record.PlcClockTimeUtc);
        Assert.Equal(serverTriggerUtc, serverResult.Record.ServerTimeUtc);
        Assert.Equal(DateTimeKind.Utc, serverResult.Record.TriggerTime.Kind);

        // 3. 查询结果统一从纯 UTC 实时换算为 DisplayTime，并分别标识来源
        var query = await harness.RuntimeStore.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 6, 15, 0, 0, 0),
            To = new DateTime(2026, 6, 15, 23, 59, 59),
            Take = 50
        });

        Assert.Equal("Asia/Shanghai", query.BusinessTimeZoneId);
        Assert.Equal(2, query.Total);

        var plcItem = query.Items.Single(i => i.Record.PalletCode == "PALLET-PLC");
        Assert.Equal(TimeSource.PlcClock, plcItem.TriggerTimeSource);
        Assert.NotNull(plcItem.DisplayTriggerTime);
        Assert.Equal(TimeSource.DisplayLocal, plcItem.DisplayTriggerTime!.Source);
        Assert.Equal(TimeSource.PlcClock, plcItem.DisplayTriggerTime.OriginSource);
        Assert.Equal(plcWall, plcItem.DisplayTriggerTime.LocalWallTime);

        var srvItem = query.Items.Single(i => i.Record.PalletCode == "PALLET-SRV");
        Assert.Equal(TimeSource.ServerUtc, srvItem.TriggerTimeSource);
        Assert.Equal(TimeSource.DisplayLocal, srvItem.DisplayTriggerTime!.Source);
        Assert.Equal(TimeSource.ServerUtc, srvItem.DisplayTriggerTime.OriginSource);
        Assert.Equal(new DateTime(2026, 6, 15, 10, 31, 0), srvItem.DisplayTriggerTime.LocalWallTime);
    }

    [Fact]
    public async Task Dst_and_cross_midnight_analytics_and_queries_are_invariant_to_server_timezone()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var settings = harness.Snapshot.Settings.Clone();
        // 使用带夏令时的纽约业务时区，夜班 20:00 → 次日 08:00 跨午夜且跨越 2026-03-08 02:00 春季跳时
        settings.BusinessTimeZoneId = "America/New_York";
        settings.ShiftStartHour = 20;
        settings.ShiftLengthHours = 12;
        await harness.ConfigRepository.SaveSettingsAsync(settings);
        await harness.RefreshSnapshotAsync();

        var snapshot = harness.Snapshot;
        var station = snapshot.Stations.Single(s => s.Code == "ST010");
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 3, 8, 6, 30, 0, TimeSpan.Zero)); // 纽约 01:30 EST
        var coordinator = new CollectSessionCoordinator(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger.Instance,
            clock);

        static CollectAssessment CreateAssessment() => new()
        {
            TagValues = [],
            Products = [new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok }],
            Curves = []
        };

        // 2026-03-08 06:30 UTC (纽约 01:30 EST) 与 2026-03-08 07:30 UTC (纽约 03:30 EDT，跳时后)
        await coordinator.PersistAsync(
            station, snapshot, "PALLET-DST-1", clock.GetUtcNow().UtcDateTime, Stopwatch.StartNew(), null,
            CreateAssessment(), null, CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(1));
        await coordinator.PersistAsync(
            station, snapshot, "PALLET-DST-2", clock.GetUtcNow().UtcDateTime, Stopwatch.StartNew(), null,
            CreateAssessment(), null, CancellationToken.None);

        // 查询：业务墙钟 2026-03-07 20:00 ~ 2026-03-08 08:00
        var counts = await harness.RuntimeStore.CountJudgementsAsync(
            new DateTime(2026, 3, 7, 20, 0, 0),
            new DateTime(2026, 3, 8, 8, 0, 0),
            station.Id);

        Assert.Equal(2, counts.Sum(c => c.Count));
        Assert.Contains(counts, c => c.Day == new DateTime(2026, 3, 8) && c.Hour == 1);
        Assert.Contains(counts, c => c.Day == new DateTime(2026, 3, 8) && c.Hour == 3);

        // 显式指定不同查询口径（UTC vs 业务墙钟），结果均一致且不依赖宿主本地时区
        var byLocalQuery = await harness.RuntimeStore.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 3, 7, 20, 0, 0),
            To = new DateTime(2026, 3, 8, 8, 0, 0),
            BusinessTimeZoneId = "America/New_York",
            Take = 50
        });
        var byUtcQuery = await harness.RuntimeStore.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 3, 8, 1, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2026, 3, 8, 12, 0, 0, DateTimeKind.Utc),
            BusinessTimeZoneId = "America/New_York",
            Take = 50
        });

        Assert.Equal(2, byLocalQuery.Total);
        Assert.Equal(2, byUtcQuery.Total);
        Assert.All(byLocalQuery.Items, item => Assert.Equal("20260307-2000", item.Record.ShiftCode));
    }
}
