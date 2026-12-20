using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Events;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.Snapshots;
using DataTrace.Domain.Time;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DataTrace.Tests;

public class UnifiedEventIdentityTests
{
    [Fact]
    public void Event_identity_exposes_unified_model_and_round_trips_extended_fields()
    {
        var triggerUtc = new DateTimeOffset(2026, 12, 31, 16, 30, 0, TimeSpan.Zero);
        var identity = CollectEventIdentity.ForDeviceEvent(
            " P0001 ",
            stationId: 10,
            deviceId: 2,
            deviceEventId: 42,
            batch: "20261231-02",
            siteId: "SITE-A",
            triggerTimeUtc: triggerUtc,
            configurationRevisionId: 77,
            collectionAttemptId: "attempt-001");

        Assert.Equal("P0001", identity.PalletCode);
        Assert.Equal(42, identity.DeviceEventId);
        Assert.Equal("SITE-A", identity.SiteId);
        Assert.Equal(triggerUtc, identity.TriggerTimeUtc);
        Assert.Equal(77, identity.ConfigurationRevisionId);
        Assert.Equal("attempt-001", identity.CollectionAttemptId);

        var text = identity.Format();
        Assert.Contains("site=SITE-A", text);
        Assert.Contains("configRevision=77", text);
        Assert.Contains("attempt=attempt-001", text);
        Assert.True(CollectEventIdentity.TryParse(text, out var parsed));
        Assert.Equal(identity, parsed);

        // 本地批次来源没有设备事件号：统一模型中 DeviceEventId 必须为空。
        var local = CollectEventIdentity.ForLocalBatch(
            "P0001", 10, 2, new DateTime(2026, 12, 31, 23, 59, 0), "B1",
            siteId: "SITE-A", configurationRevisionId: 77, collectionAttemptId: "attempt-002");
        Assert.Null(local.DeviceEventId);
        Assert.True(CollectEventIdentity.TryParse(local.Format(), out var parsedLocal));
        Assert.Equal(local, parsedLocal);
    }

    [Fact]
    public void Unified_unique_keys_are_derived_from_record_fields()
    {
        var record = new CollectRecord
        {
            SiteId = " SITE-A ",
            StationId = 10,
            PalletCode = " P0001 ",
            DeviceEventId = 42,
            TriggerTime = new DateTime(2026, 12, 19, 8, 0, 0),
            SerialNo = " 20261219-0001 "
        };

        var keys = CollectionEventUniqueKeys.FromRecord(record);
        Assert.Equal("SITE-A", keys.SiteId);
        Assert.Equal(10, keys.StationId);
        Assert.Equal("P0001", keys.PalletCode);
        Assert.Equal(42, keys.DeviceEventId);
        Assert.Equal(record.TriggerTime, keys.TriggerTime);
        Assert.Equal("20261219-0001", keys.SerialNo);
    }

    [Fact]
    public void Database_models_declare_unified_unique_indexes()
    {
        var runtimeOptions = new DbContextOptionsBuilder<RuntimeDbContext>()
            .UseSqlite("Data Source=:memory:").Options;
        using (var runtime = new RuntimeDbContext(runtimeOptions))
        {
            var entity = runtime.Model.FindEntityType(typeof(CollectRecord))!;
            var indexes = entity.GetIndexes().ToList();

            Assert.Contains(indexes, index => index.IsUnique
                && index.Properties.Select(p => p.Name).SequenceEqual(["StationId", "DeviceEventId"]));
            Assert.Contains(indexes, index => index.IsUnique
                && index.Properties.Select(p => p.Name).SequenceEqual(["StationId", "PalletCode", "TriggerTime"]));
            Assert.Contains(indexes, index => index.IsUnique
                && index.Properties.Select(p => p.Name).SequenceEqual(["PalletCode", "StationId", "SerialNo"]));
        }

        var configOptions = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite("Data Source=:memory:").Options;
        using var config = new ConfigDbContext(configOptions);
        var outbox = config.Model.FindEntityType(typeof(MesOutboxItem))!;
        Assert.Contains(outbox.GetIndexes(), index => index.IsUnique
            && index.Properties.Select(p => p.Name).SequenceEqual(["IdempotencyKey"]));
    }

    [Fact]
    public async Task Database_unique_indexes_block_duplicate_events_across_all_three_keys()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        var trigger = new DateTime(2026, 12, 19, 8, 0, 0);
        await using var db = factory.Open("202612");
        var session = new PalletSession
        {
            SerialNo = "S1",
            PalletCode = "P1",
            StartTime = trigger,
            Status = SessionStatus.Open
        };
        db.PalletSessions.Add(session);
        await db.SaveChangesAsync();
        db.CollectRecords.Add(NewRecord(session.Id, "S1", "P1", 10, 101, trigger, "event-A"));
        await db.SaveChangesAsync();

        // 1) StationId + DeviceEventId 冲突（其他键均不同）
        db.CollectRecords.Add(NewRecord(session.Id, "S2", "P2", 10, 101, trigger.AddMinutes(1), "event-B"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        // EF 在失败后仍跟踪冲突实体，拆离后再验证下一个唯一键。
        foreach (var entry in db.ChangeTracker.Entries<CollectRecord>().Where(e => e.State == EntityState.Added).ToList())
        {
            entry.State = EntityState.Detached;
        }

        // 2) StationId + PalletCode + TriggerTime 冲突（事件身份和设备事件号均不同）
        db.CollectRecords.Add(NewRecord(session.Id, "S3", "P1", 10, 102, trigger, "event-C"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        foreach (var entry in db.ChangeTracker.Entries<CollectRecord>().Where(e => e.State == EntityState.Added).ToList())
        {
            entry.State = EntityState.Detached;
        }

        // 3) PalletCode + StationId + SerialNo 冲突（触发时刻和设备事件号均不同）
        db.CollectRecords.Add(NewRecord(session.Id, "S1", "P1", 10, 103, trigger.AddMinutes(2), "event-D"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Runtime_store_commit_is_idempotent_for_duplicate_event_identity()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        var curves = new CurveFileStore(workspace.Path("curves"));
        var sessions = new ActiveSessionStore(config, TestDatabase.FactoryFor(config));
        var store = new RuntimeStore(factory, curves, sessions);
        var trigger = new DateTime(2026, 12, 19, 8, 0, 0);

        CollectSaveRequest Build(string serial, string eventIdentity) => new()
        {
            MonthKey = "202612",
            RequiresWriteBack = false,
            UpsertSession = new PalletSession
            {
                SerialNo = serial,
                PalletCode = "P-DUP",
                StartTime = trigger,
                StartTimeUtc = DateTime.SpecifyKind(trigger.ToUniversalTime(), DateTimeKind.Utc),
                BusinessTimeZoneId = "UTC",
                ShiftCode = "20261219-0800",
                Status = SessionStatus.Open
            },
            Record = NewRecord(0, serial, "P-DUP", 10, 201, trigger, eventIdentity, DateTimeKind.Utc)
        };

        var first = await store.CommitRecordAsync(Build("S-DUP-1", "dup-event"));
        Assert.False(first.Duplicate);
        var second = await store.CommitRecordAsync(Build("S-DUP-1", "dup-event"));
        Assert.True(second.Duplicate);
        Assert.True(second.ExistingRecordId is > 0);

        await using var db = factory.Open("202612");
        var saved = Assert.Single(await db.CollectRecords.ToListAsync());
        Assert.Equal(saved.Id, second.ExistingRecordId);
    }

    private static CollectRecord NewRecord(
        long sessionId,
        string serial,
        string pallet,
        int stationId,
        long? deviceEventId,
        DateTime trigger,
        string eventIdentity,
        DateTimeKind utcKind = DateTimeKind.Unspecified)
    {
        var triggerUtc = utcKind == DateTimeKind.Utc
            ? DateTime.SpecifyKind(trigger, DateTimeKind.Utc)
            : (DateTime?)null;
        return new CollectRecord
        {
            PalletSessionId = sessionId,
            SerialNo = serial,
            PalletCode = pallet,
            StationId = stationId,
            StationCode = $"ST{stationId:000}",
            TriggerTime = trigger,
            TriggerTimeUtc = triggerUtc,
            CompleteTime = trigger.AddMilliseconds(50),
            CompleteTimeUtc = triggerUtc?.AddMilliseconds(50),
            DurationMs = 50,
            ResultCode = ResultCodes.Success,
            Judgement = Judgement.Ok,
            RecipeCode = "R1",
            SiteId = "SITE-A",
            DeviceEventId = deviceEventId,
            CollectionAttemptId = "attempt-" + eventIdentity,
            EventIdentity = eventIdentity,
            BusinessTimeZoneId = "UTC",
            ShiftCode = "20261219-0800"
        };
    }
}

public class UnifiedTimeModelTests
{
    private static readonly BusinessTimeZone NewYorkLike = BusinessTimeZone.From(BuildDstZone());

    private static TimeZoneInfo BuildDstZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2020, 1, 1),
            new DateTime(2030, 12, 31),
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("Test-DST-Stamp", TimeSpan.FromHours(-5), "Test DST", "Test STD", "Test DST",
            [rule]);
    }

    [Fact]
    public void Stamp_captures_utc_local_shift_timezone_and_dst_adjustment()
    {
        var winter = NewYorkLike.StampFromLocal(new DateTime(2026, 1, 15, 7, 0, 0), startHour: 20, lengthHours: 12);
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero), winter.Utc);
        Assert.Equal(new DateTime(2026, 1, 15, 7, 0, 0), winter.Local);
        Assert.Equal("20260114-2000", winter.ShiftCode);
        Assert.Equal("Test-DST-Stamp", winter.TimeZoneId);
        Assert.False(winter.IsDaylightSaving);
        Assert.Equal(0, winter.DstAdjustmentMinutes);
        Assert.Equal(-300, winter.UtcOffsetMinutes);

        var summer = NewYorkLike.StampFromLocal(new DateTime(2026, 7, 15, 7, 0, 0), startHour: 20, lengthHours: 12);
        Assert.Equal(new DateTimeOffset(2026, 7, 15, 11, 0, 0, TimeSpan.Zero), summer.Utc);
        Assert.Equal(60, summer.DstAdjustmentMinutes);
        Assert.True(summer.IsDaylightSaving);
        Assert.Equal(-240, summer.UtcOffsetMinutes);
    }

    [Fact]
    public void Stamp_handles_cross_year_cross_month_and_dst_transitions()
    {
        // 跨年夜班：2026-12-31 20:00 开始的班次跨入 2027-01-01，编号仍按班次起点。
        var beforeMidnight = NewYorkLike.StampFromLocal(new DateTime(2026, 12, 31, 23, 30, 0), 20, 12);
        var afterMidnight = NewYorkLike.StampFromLocal(new DateTime(2027, 1, 1, 1, 30, 0), 20, 12);
        Assert.Equal("20261231-2000", beforeMidnight.ShiftCode);
        Assert.Equal("20261231-2000", afterMidnight.ShiftCode);
        Assert.Equal("202612", NewYorkLike.MonthKey(beforeMidnight.Utc));
        Assert.Equal("202701", NewYorkLike.MonthKey(afterMidnight.Utc));

        // 春季跳时：02:30 不存在，按“向后找到第一个有效本地时刻”收敛到 03:00 而不是抛异常。
        var gap = NewYorkLike.StampFromLocal(new DateTime(2026, 3, 8, 2, 30, 0), 20, 12);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero), gap.Utc);
        Assert.Equal(new DateTime(2026, 3, 8, 3, 0, 0), gap.Local);

        // 秋季重叠：同一墙钟按 Earlier / Later 分别映射到两个不同 UTC 瞬间。
        var earlier = NewYorkLike.StampFromLocal(new DateTime(2026, 11, 1, 1, 30, 0), 20, 12, AmbiguousTimeResolution.Earlier);
        var later = NewYorkLike.StampFromLocal(new DateTime(2026, 11, 1, 1, 30, 0), 20, 12, AmbiguousTimeResolution.Later);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), earlier.Utc);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero), later.Utc);
        Assert.Equal("20261031-2000", earlier.ShiftCode);
        Assert.Equal("20261031-2000", later.ShiftCode);
    }

    [Fact]
    public void Monotonic_clock_measures_elapsed_time_and_clamps_negative()
    {
        var start = MonotonicClock.Timestamp();
        Thread.Sleep(15);
        Assert.True(MonotonicClock.ElapsedMilliseconds(start) >= 10);
        Assert.True(MonotonicClock.ElapsedSince(start) > TimeSpan.Zero);
        Assert.Equal(0, MonotonicClock.ElapsedMilliseconds(long.MaxValue));
        Assert.Equal(0, MonotonicClock.TicksSince(long.MaxValue));
    }

    [Fact]
    public async Task Collected_record_persists_utc_shift_zone_explanation_and_raises_domain_events()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-TIME-1",
            new SimulatedCycleOptions { Random = new Random(7) });
        Assert.Equal(ResultCodes.Success, await harness.RunAsync(station));

        var item = Assert.Single((await harness.QueryAsync("P-TIME-1")).Items);
        var record = (await harness.RuntimeStore.GetRecordAsync(item.MonthKey, item.Record.Id))!;
        Assert.NotNull(record.TriggerTimeUtc);
        Assert.NotNull(record.CompleteTimeUtc);
        Assert.NotNull(record.CompleteTimeUtc);
        Assert.False(string.IsNullOrWhiteSpace(record.BusinessTimeZoneId));
        Assert.False(string.IsNullOrWhiteSpace(record.ShiftCode));
        Assert.NotNull(record.UtcOffsetMinutes);
        Assert.NotNull(record.DstAdjustmentMinutes);
        Assert.False(string.IsNullOrWhiteSpace(record.EventIdentity));
        Assert.Equal(SiteIdentity.Current, record.SiteId);
        Assert.False(string.IsNullOrWhiteSpace(record.CollectionAttemptId));
        Assert.True(record.DurationMs >= 0);

        // 规则解释随记录和点位落库，现场可直接查看为什么合格/超限。
        Assert.False(string.IsNullOrWhiteSpace(record.ExplanationJson));
        Assert.Contains("\"rule\"", record.ExplanationJson);
        Assert.Contains("\"ruleVersion\"", record.ExplanationJson);
        var pressure = Assert.Single(record.TagValues, tag => tag.TagName == "压力");
        Assert.False(string.IsNullOrWhiteSpace(pressure.ExplanationJson));
        var explanation = RuleExplanation.FromJson(pressure.ExplanationJson!);
        Assert.Equal("InSpec", explanation.Rule);
        Assert.Equal("Ok", explanation.Result);
        Assert.Equal(pressure.NumericValue!.Value, explanation.Actual!.Value, 3);

        var publisher = Assert.IsType<InMemoryDomainEventPublisher>(
            harness.Provider.GetRequiredService<IDomainEventPublisher>());
        var events = publisher.Snapshot();
        Assert.Contains(events, e => e is PalletEnteredStationEvent);
        Assert.Contains(events, e => e is PalletLeftStationEvent);
        Assert.Contains(events, e => e is CollectionSucceededEvent);
        Assert.All(events, e => Assert.NotEqual(default, e.OccurredAtUtc));
    }
}

public class RuleExplanationTests
{
    [Fact]
    public void Limit_evaluator_explains_ng_and_warning_with_rule_version()
    {
        var limits = new TagLimits(Lower: 5, Upper: 12, WarningLower: 6, WarningUpper: 11, Target: 8.5);

        var upperNg = LimitEvaluator.Explain(limits, 12.48, isRequired: true);
        Assert.Equal(LimitStatus.OutOfSpec, upperNg.Status);
        Assert.Equal("UpperLimit", upperNg.Explanation.Rule);
        Assert.Equal(12.48, upperNg.Explanation.Actual);
        Assert.Equal(12, upperNg.Explanation.UpperLimit);
        Assert.Equal("Ng", upperNg.Explanation.Result);
        Assert.Equal("2026.12.1", upperNg.Explanation.RuleVersion);

        using var json = JsonDocument.Parse(upperNg.Explanation.ToJson());
        Assert.Equal("UpperLimit", json.RootElement.GetProperty("rule").GetString());
        Assert.Equal(12.48, json.RootElement.GetProperty("actual").GetDouble(), 3);
        Assert.Equal(12, json.RootElement.GetProperty("upperLimit").GetDouble());
        Assert.Equal("Ng", json.RootElement.GetProperty("result").GetString());
        Assert.Equal("2026.12.1", json.RootElement.GetProperty("ruleVersion").GetString());

        var lowerNg = LimitEvaluator.Explain(limits, 4.9, isRequired: true);
        Assert.Equal("LowerLimit", lowerNg.Explanation.Rule);

        var warning = LimitEvaluator.Explain(limits, 11.5, isRequired: true);
        Assert.Equal(LimitStatus.Warning, warning.Status);
        Assert.Equal("WarningUpperLimit", warning.Explanation.Rule);
        Assert.Equal("Warning", warning.Explanation.Result);

        var missing = LimitEvaluator.Explain(limits, null, isRequired: true);
        Assert.Equal(LimitStatus.OutOfSpec, missing.Status);
        Assert.Equal("Required", missing.Explanation.Rule);
        Assert.Equal("Ng", missing.Explanation.Result);

        var nonFinite = LimitEvaluator.Explain(limits, double.NaN, isRequired: true);
        Assert.Equal(LimitStatus.OutOfSpec, nonFinite.Status);
        Assert.Equal("NonFinite", nonFinite.Explanation.Rule);
        Assert.Null(nonFinite.Explanation.Actual);

        var ok = LimitEvaluator.Explain(limits, 8.5, isRequired: true);
        Assert.Equal(LimitStatus.InSpec, ok.Status);
        Assert.Equal("InSpec", ok.Explanation.Rule);
        Assert.Equal("Ok", ok.Explanation.Result);
    }

    [Fact]
    public void Rule_explanation_list_round_trips_json()
    {
        var list = new List<RuleExplanation>
        {
            new()
            {
                Rule = "UpperLimit",
                TagName = "压力",
                Actual = 12.48,
                UpperLimit = 12,
                Result = "Ng",
                RuleVersion = "2026.12.1",
                Message = "实测值 12.48 高于规格上限 12"
            },
            new() { Rule = "InSpec", TagName = "温度", Actual = 40, Result = "Ok" }
        };

        var json = RuleExplanation.SerializeList(list);
        var parsed = RuleExplanation.DeserializeList(json);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("UpperLimit", parsed[0].Rule);
        Assert.Equal("压力", parsed[0].TagName);
        Assert.Equal(12.48, parsed[0].Actual);
        Assert.Equal("2026.12.1", parsed[0].RuleVersion);
        Assert.Equal("", RuleExplanation.SerializeList([]));
        Assert.Empty(RuleExplanation.DeserializeList(""));
    }

    [Fact]
    public void Spc_evaluator_attaches_rule_explanations_to_violations()
    {
        var values = new List<double> { 10, 10.1, 10.2, 10.1, 10.0, 10.05, 10.1, 10.2, 10.15, 10.0, 15.0 };
        var summary = new SpcSummary
        {
            Count = values.Count,
            Mean = values.Average(),
            CenterLine = 10,
            OverallStdDev = 1,
            WithinStdDev = 1,
            UpperControlLimit = 13,
            LowerControlLimit = 7,
            Max = values.Max(),
            Min = values.Min()
        };

        var violations = SpcRuleEvaluator.Evaluate(values, summary);
        var beyond = Assert.Single(violations, v => v.Rule == SpcRule.BeyondControlLimit);
        Assert.NotNull(beyond.Explanation);
        Assert.Equal("SpcBeyondControlLimit", beyond.Explanation!.Rule);
        Assert.Equal(15.0, beyond.Explanation.Actual);
        Assert.Equal(13, beyond.Explanation.UpperLimit);
        Assert.Equal(7, beyond.Explanation.LowerLimit);
        Assert.Equal("Ng", beyond.Explanation.Result);
        Assert.Equal(EvaluationVersions.SpcRules, beyond.Explanation.RuleVersion);

        var explanations = SpcRuleEvaluator.Explain(values, summary);
        Assert.Contains(explanations, e => e.Rule == "SpcBeyondControlLimit");
        Assert.All(explanations, e => Assert.Equal("Ng", e.Result));
    }
}

public class DomainEventsTests
{
    [Fact]
    public void In_memory_publisher_records_safe_events_and_swallows_subscriber_failures()
    {
        var publisher = new InMemoryDomainEventPublisher(capacity: 16);
        var raised = new AlarmRaisedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = "test",
            AlarmKey = "A1",
            Kind = 1,
            Severity = AlarmSeverity.High,
            StationId = 10,
            Message = "超温"
        };
        publisher.Publish(raised);
        Assert.Single(publisher.OfType(DomainEventType.AlarmRaised));
        Assert.Single(publisher.Snapshot());

        var failing = new ThrowingPublisher();
        failing.TryPublish(raised); // 事件订阅异常不能影响业务主流程
        IDomainEventPublisher? nullPublisher = null;
        nullPublisher.TryPublish(raised);

        publisher.Clear();
        Assert.Empty(publisher.Snapshot());
    }

    [Fact]
    public void Collection_outcome_rules_map_success_and_quality_rejection()
    {
        Assert.True(CollectionOutcomeRules.IsSucceeded(ResultCodes.Success));
        Assert.True(CollectionOutcomeRules.IsSucceeded(ResultCodes.QualityRejected));
        Assert.False(CollectionOutcomeRules.IsSucceeded(ResultCodes.DataValidationFailed));
        Assert.False(CollectionOutcomeRules.IsSucceeded(ResultCodes.PlcReadFailed));
    }

    private sealed class ThrowingPublisher : IDomainEventPublisher
    {
        public void Publish(DomainEvent domainEvent) => throw new InvalidOperationException("subscriber failed");
    }
}
