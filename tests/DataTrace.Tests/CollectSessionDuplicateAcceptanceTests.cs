using System.Diagnostics;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>任务 06：托盘会话、设备事件早查重、设备批次与可恢复会话替换验收。</summary>
public sealed class CollectSessionDuplicateAcceptanceTests
{
    private static CollectAssessment Assessment(double force, double temp = 40)
        => new()
        {
            TagValues =
            [
                new TagValue { TagName = "压力", NumericValue = force },
                new TagValue { TagName = "工站温度", NumericValue = temp }
            ],
            Products = [],
            Curves = []
        };

    private static CollectSessionCoordinator Coordinator(CollectHarness harness)
        => new(harness.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);

    private static async Task<IReadOnlyList<CollectRecord>> RecordsAsync(
        CollectHarness harness, string palletCode, DateTime around)
    {
        var result = await harness.RuntimeStore.QueryAsync(new CollectQueryRequest
        {
            From = around.AddDays(-2),
            To = around.AddDays(3),
            PalletCode = palletCode,
            Take = 50
        });
        return result.Items.Select(item => item.Record).ToList();
    }

    private static Task<PersistedCollect> PersistAsync(
        CollectHarness harness,
        CollectSessionCoordinator coordinator,
        Station station,
        string palletCode,
        DateTime triggerTime,
        CollectAssessment assessment,
        long? deviceEventId,
        AppConfigurationSnapshot? snapshot = null)
        => coordinator.PersistAsync(
            station,
            snapshot ?? harness.Snapshot,
            palletCode,
            triggerTime,
            Stopwatch.StartNew(),
            null,
            assessment,
            null,
            CancellationToken.None,
            deviceEventId: deviceEventId);

    [Fact]
    public async Task Duplicate_first_station_event_preserves_original_serial_judgement_session_and_traces_difference()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        var coordinator = Coordinator(harness);
        var trigger = new DateTime(2026, 5, 12, 8, 0, 0);
        var first = await PersistAsync(harness, coordinator, station, "P0601", trigger, Assessment(12.5), 9001);
        Assert.Null(first.Duplicate);
        Assert.True(first.Record.Id > 0);
        var originalSerial = first.Record.SerialNo;
        var originalJudgement = first.Record.Judgement;

        // 模拟原事件已完成确认：会话记录确认，待确认留证销账。
        var pendingStore = harness.Provider.GetRequiredService<IPendingWriteBackStore>();
        await harness.RuntimeStore.RecordSessionConfirmationAsync(
            first.MonthKey, first.Record.PalletSessionId, ResultCodes.Success, trigger.AddSeconds(1));
        await pendingStore.DeleteByRecordIdAsync(first.MonthKey, first.Record.Id);

        // 第二次同一设备事件，改变测量值并切换配方：必须返回原记录并阻止自动确认。
        var switched = new AppConfigurationSnapshot
        {
            Settings = harness.Snapshot.Settings,
            PlcConnections = harness.Snapshot.PlcConnections,
            Stations = harness.Snapshot.Stations,
            Recipes = harness.Snapshot.Recipes,
            ActiveRecipe = new Recipe { Id = 999, Code = "B200", Name = "B200", Enabled = true },
            Version = harness.Snapshot.Version,
            ConfigurationRevisionId = harness.Snapshot.ConfigurationRevisionId
        };
        var second = await PersistAsync(
            harness, coordinator, station, "P0601", trigger.AddSeconds(5), Assessment(99), 9001, switched);

        Assert.NotNull(second.Duplicate);
        var dup = second.Duplicate!;
        Assert.True(dup.Conflict);
        Assert.Equal(first.MonthKey, dup.OriginalMonthKey);
        Assert.Equal(first.Record.Id, dup.RecordId);
        Assert.Equal(originalSerial, dup.SerialNo);
        Assert.Equal(first.Record.ResultCode, dup.ResultCode);
        Assert.Equal(originalJudgement, dup.Judgement);
        Assert.True(dup.Confirmed);
        Assert.Contains("已确认", dup.ConfirmationStatus);
        Assert.Contains("配方", dup.ConflictReason);
        Assert.Contains("关键测量值", dup.ConflictReason);
        Assert.Contains("12.5", dup.DifferenceSummary);
        Assert.Contains("99", dup.DifferenceSummary);

        // 原记录、原流水、原判定和原在制关系保持不变；没有第二条记录/新会话。
        Assert.Equal(first.Record.Id, second.Record.Id);
        Assert.Equal(originalSerial, second.Record.SerialNo);
        Assert.Equal(originalJudgement, second.Record.Judgement);
        var records = await RecordsAsync(harness, "P0601", trigger);
        Assert.Single(records);
        var session = await harness.RuntimeStore.GetSessionAsync(first.MonthKey, first.Record.PalletSessionId);
        Assert.NotNull(session);
        Assert.Equal(SessionStatus.Open, session!.Status);
        var active = await harness.Provider.GetRequiredService<IActiveSessionStore>().FindByPalletAsync("P0601");
        Assert.NotNull(active);
        Assert.Equal(originalSerial, active!.SerialNo);
        Assert.Equal(first.MonthKey, active.MonthKey);

        // 新事件（事件号变化）能正常进入新会话、新流水。
        var third = await PersistAsync(harness, coordinator, station, "P0601", trigger.AddMinutes(1), Assessment(13), 9002);
        Assert.Null(third.Duplicate);
        Assert.NotEqual(originalSerial, third.Record.SerialNo);
        Assert.NotEqual(first.Record.Id, third.Record.Id);
        Assert.Equal(2, (await RecordsAsync(harness, "P0601", trigger)).Count);
        var oldSession = await harness.RuntimeStore.GetSessionAsync(first.MonthKey, first.Record.PalletSessionId);
        Assert.NotNull(oldSession);
        Assert.Equal(SessionStatus.Abnormal, oldSession!.Status);
        var newActive = await harness.Provider.GetRequiredService<IActiveSessionStore>().FindByPalletAsync("P0601");
        Assert.NotNull(newActive);
        Assert.Equal(third.Record.SerialNo, newActive!.SerialNo);
    }

    [Fact]
    public async Task Cross_month_restart_duplicate_returns_original_month_and_does_not_create_second_piece()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        var coordinator = Coordinator(harness);
        var january = new DateTime(2026, 1, 31, 23, 59, 50);
        var first = await PersistAsync(harness, coordinator, station, "P0602", january, Assessment(12.5), 777);
        Assert.Null(first.Duplicate);
        Assert.Equal("202601", first.MonthKey);

        // 跨月重启后同一设备事件再次提交：必须命中 1 月原记录，不在 2 月重复建件。
        var february = new DateTime(2026, 2, 1, 0, 0, 5);
        var duplicate = await PersistAsync(harness, coordinator, station, "P0602", february, Assessment(12.5), 777);
        Assert.NotNull(duplicate.Duplicate);
        Assert.Equal("202601", duplicate.Duplicate!.OriginalMonthKey);
        Assert.Equal(first.Record.Id, duplicate.Duplicate.RecordId);
        Assert.Equal(first.Record.SerialNo, duplicate.Duplicate.SerialNo);
        Assert.False(duplicate.Duplicate.Conflict);
        Assert.Single(await RecordsAsync(harness, "P0602", january));
        var active = await harness.Provider.GetRequiredService<IActiveSessionStore>().FindByPalletAsync("P0602");
        Assert.NotNull(active);
        Assert.Equal("202601", active!.MonthKey);
        Assert.Equal(first.Record.SerialNo, active.SerialNo);

        // 同托盘新事件跨月正常入线：新会话落在 2 月，旧 1 月会话被替换为异常。
        var newEvent = await PersistAsync(harness, coordinator, station, "P0602", february.AddMinutes(1), Assessment(12.8), 778);
        Assert.Null(newEvent.Duplicate);
        Assert.Equal("202602", newEvent.MonthKey);
        Assert.NotEqual(first.Record.SerialNo, newEvent.Record.SerialNo);
        var oldSession = await harness.RuntimeStore.GetSessionAsync(first.MonthKey, first.Record.PalletSessionId);
        Assert.NotNull(oldSession);
        Assert.Equal(SessionStatus.Abnormal, oldSession!.Status);
        var newActive = await harness.Provider.GetRequiredService<IActiveSessionStore>().FindByPalletAsync("P0602");
        Assert.NotNull(newActive);
        Assert.Equal("202602", newActive!.MonthKey);
        Assert.Equal(newEvent.Record.SerialNo, newActive.SerialNo);
    }

    [Fact]
    public async Task Device_event_number_reset_creates_new_traceable_batch_and_same_number_is_not_cross_batch_duplicate()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        var coordinator = Coordinator(harness);
        var trigger = new DateTime(2026, 6, 1, 9, 0, 0);
        var first = await PersistAsync(harness, coordinator, station, "P0603", trigger, Assessment(12.5), 50);
        Assert.Null(first.Duplicate);
        var batch1 = first.Record.DeviceBatch;
        Assert.False(string.IsNullOrWhiteSpace(batch1));
        Assert.Equal(harness.Plc.Id, first.Record.DeviceId);

        // 设备事件号归零后重新计数到 2（小于上一事件 50）：必须生成新设备批次，不能判成旧事件重复。
        var afterReset = await PersistAsync(harness, coordinator, station, "P0604", trigger.AddMinutes(1), Assessment(13), 2);
        Assert.Null(afterReset.Duplicate);
        Assert.False(string.IsNullOrWhiteSpace(afterReset.Record.DeviceBatch));
        Assert.NotEqual(batch1, afterReset.Record.DeviceBatch);
        Assert.True(afterReset.Record.Id > 0);

        // 新批次计数追平旧批次曾出现的事件号 50：属于新批次的新事件，不能误判成旧批次重复。
        var sameNumberNextBatch = await PersistAsync(
            harness, coordinator, station, "P0605", trigger.AddMinutes(2), Assessment(13), 50);
        Assert.Null(sameNumberNextBatch.Duplicate);
        Assert.Equal(batch1, first.Record.DeviceBatch);
        Assert.NotEqual(batch1, sameNumberNextBatch.Record.DeviceBatch);
        Assert.Equal(afterReset.Record.DeviceBatch, sameNumberNextBatch.Record.DeviceBatch);
        Assert.NotEqual(first.Record.Id, sameNumberNextBatch.Record.Id);

        // 新批次内再次提交同一事件号 50：命中新批次原记录，而不是旧批次。
        var duplicate = await PersistAsync(
            harness, coordinator, station, "P0605", trigger.AddMinutes(3), Assessment(13), 50);
        Assert.NotNull(duplicate.Duplicate);
        Assert.Equal(sameNumberNextBatch.Record.Id, duplicate.Duplicate!.RecordId);
        Assert.Equal(sameNumberNextBatch.Record.SerialNo, duplicate.Duplicate.SerialNo);
        Assert.Equal(sameNumberNextBatch.Record.DeviceBatch, duplicate.Record.DeviceBatch);
    }

    [Fact]
    public async Task Duplicate_last_station_event_keeps_single_mes_intent()
    {
        await using var harness = await CollectHarness.CreateAsync(configureMes: true);
        var lineStations = harness.Stations
            .Where(s => s.Code is "ST010" or "ST020" or "ST030" or "ST050" or "ST060")
            .OrderBy(s => s.Sequence)
            .ToList();
        var lineSnapshot = new AppConfigurationSnapshot
        {
            Settings = harness.Snapshot.Settings,
            PlcConnections = harness.Snapshot.PlcConnections,
            Stations = lineStations,
            Recipes = harness.Snapshot.Recipes,
            ActiveRecipe = harness.Snapshot.ActiveRecipe,
            Version = harness.Snapshot.Version,
            ConfigurationRevisionId = harness.Snapshot.ConfigurationRevisionId
        };
        var lastStation = lineStations.Last(s => s.IsLastStation);
        var coordinator = Coordinator(harness);
        var trigger = new DateTime(2026, 7, 1, 10, 0, 0);
        var lastEventId = 0L;
        PersistedCollect? first = null;
        var step = 0;
        foreach (var station in lineStations)
        {
            lastEventId = 31000 + step++;
            var persisted = await PersistAsync(
                harness, coordinator, station, "P0605", trigger.AddSeconds(step), Assessment(12.5), lastEventId, lineSnapshot);
            Assert.Null(persisted.Duplicate);
            if (station.Id == lastStation.Id)
            {
                first = persisted;
            }
        }

        Assert.NotNull(first);
        Assert.True(harness.Snapshot.Settings.MesEnabled);
        Assert.True(lastStation.IsLastStation);
        Assert.Equal(ResultCodes.Success, first!.Record.ResultCode);

        var second = await PersistAsync(
            harness, coordinator, lastStation, "P0605", trigger.AddSeconds(30), Assessment(15), lastEventId, lineSnapshot);
        Assert.NotNull(second.Duplicate);
        Assert.True(second.Duplicate!.Conflict);

        var factory = harness.Provider.GetRequiredService<DataTrace.Infrastructure.Persistence.RuntimeDbFactory>();
        await using var monthDb = factory.Open(first.MonthKey);
        var count = await monthDb.MesOutboxIntents.CountAsync();
        Assert.Equal(1, count);
        Assert.Equal(lineStations.Count, (await RecordsAsync(harness, "P0605", trigger)).Count);
    }
}
