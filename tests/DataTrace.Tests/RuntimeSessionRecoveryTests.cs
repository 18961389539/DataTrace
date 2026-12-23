using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Storage;
using DataTrace.Plc.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// 2.5 运行时与托盘会话模块：状态机、稳定事件身份、设备目标指纹、启动恢复屏障。
/// </summary>
public class RuntimeSessionRecoveryTests
{
    private static readonly DateTime Day1 = new(2026, 9, 19, 8, 0, 0, DateTimeKind.Local);

    // ── 领域：托盘会话状态机 ─────────────────────────────────────────
    [Fact]
    public void Last_station_completion_closes_session_with_reason_and_normal_outcome()
    {
        var session = PalletSessionStateMachine.Create("P0001", Day1, palletIdentity: "pallet:P0001");
        session.SerialNo = "20260919-000001";

        var completed = PalletSessionStateMachine.CompleteLastStation(
            session,
            Day1.AddMinutes(3),
            ackValue: ResultCodes.Success,
            confirmedAt: Day1.AddMinutes(3).AddSeconds(1),
            eventIdentity: "pallet:pallet:P0001;station=60;device=1;event=42;batch=S1;source=device");

        Assert.True(completed);
        Assert.Equal(SessionStatus.Closed, session.Status);
        Assert.Equal(Day1.AddMinutes(3), session.EndTime);
        Assert.Equal(PalletSessionCloseReasons.LastStationCompleted, session.CloseReason);
        Assert.Equal(ResultCodes.Success, session.AckValue);
        Assert.Equal(Day1.AddMinutes(3).AddSeconds(1), session.LastConfirmedAt);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(session));
        Assert.Equal(PalletSessionOutcome.CompletedNormally, PalletSessionStateMachine.Classify(session));
        Assert.Equal("正常完成", PalletSessionStateMachine.OutcomeText(session.Status, session.CloseReason));
        Assert.False(PalletSessionStateMachine.IsUnfinished(session));

        // 正常结束是终态：重复完成或迟到的异常标记都不能把它改回未结束/异常。
        var endTime = session.EndTime;
        Assert.False(PalletSessionStateMachine.CompleteLastStation(session, Day1.AddHours(2)));
        Assert.Equal(endTime, session.EndTime);

        Assert.False(PalletSessionStateMachine.MarkAbnormal(session, Day1.AddHours(3), PalletSessionCloseReasons.SupersededByNextPallet));
        Assert.Equal(SessionStatus.Closed, session.Status);
        Assert.Equal(endTime, session.EndTime);
        Assert.Equal(PalletSessionCloseReasons.LastStationCompleted, session.CloseReason);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(session));

        // 已结束会话不接受迟到事件改写。
        var before = PalletSessionStateSnapshot.From(session);
        Assert.False(PalletSessionStateMachine.RecordEvent(session, "late-event", 1, "late-fp", Day1.AddHours(4)));
        Assert.Equal(before, PalletSessionStateSnapshot.From(session));
    }

    [Fact]
    public void Open_session_marked_abnormal_keeps_reason_and_can_be_completed_by_recovery()
    {
        var session = PalletSessionStateMachine.Create("P0002", Day1);
        Assert.Equal(SessionStatus.Open, session.Status);
        Assert.Equal(PalletSessionOutcome.InProgress, PalletSessionStateMachine.Classify(session));

        Assert.True(PalletSessionStateMachine.MarkAbnormal(session, Day1.AddMinutes(1), PalletSessionCloseReasons.SupersededByNextPallet));
        Assert.Equal(SessionStatus.Abnormal, session.Status);
        Assert.Equal(PalletSessionCloseReasons.SupersededByNextPallet, session.CloseReason);
        Assert.Equal(Day1.AddMinutes(1), session.EndTime);
        Assert.StartsWith("异常中断（", PalletSessionStateMachine.OutcomeText(session.Status, session.CloseReason));
        Assert.False(PalletSessionStateMachine.IsCompletedNormally(session));

        Assert.True(PalletSessionStateMachine.CompleteLastStation(
            session,
            Day1.AddMinutes(2),
            ackValue: ResultCodes.Success,
            closeReason: PalletSessionCloseReasons.RecoveryLastStationCompleted));
        Assert.Equal(SessionStatus.Closed, session.Status);
        Assert.Equal(PalletSessionCloseReasons.RecoveryLastStationCompleted, session.CloseReason);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(session));
        Assert.Equal("正常完成", PalletSessionStateMachine.OutcomeText(session.Status, session.CloseReason));
    }

    [Fact]
    public void Session_snapshot_describes_all_nine_identity_and_boundary_fields()
    {
        var session = new PalletSession
        {
            PalletCode = "P0009",
            PalletIdentity = "pallet:P0009",
            EventIdentity = "evt-9",
            TriggerValue = 1,
            AckValue = ResultCodes.Success,
            DeviceTargetFingerprint = "ABCDEF0123456789",
            StartTime = Day1,
            EndTime = Day1.AddMinutes(2),
            CloseReason = PalletSessionCloseReasons.LastStationCompleted,
            LastConfirmedAt = Day1.AddMinutes(2).AddSeconds(3),
            Status = SessionStatus.Closed
        };

        var text = PalletSessionStateSnapshot.From(session).Describe();

        Assert.Contains("P0009 · 正常完成", text);
        Assert.Contains("托盘身份=pallet:P0009", text);
        Assert.Contains("事件身份=evt-9", text);
        Assert.Contains("触发值=1", text);
        Assert.Contains("确认值=2", text);
        Assert.Contains("设备指纹=ABCDEF012345", text);
        Assert.Contains("2026-09-19 08:00:00", text);
        Assert.Contains("2026-09-19 08:02:00", text);
        Assert.Contains("最后确认=2026-09-19 08:02:03", text);
    }

    // ── 领域：稳定事件身份 / 设备指纹 / 身份规则 ──────────────────────
    [Fact]
    public void Event_identity_round_trips_and_requires_positive_device_event()
    {
        var deviceEvent = CollectEventIdentity.ForDeviceEvent(" P0001 ", stationId: 10, deviceId: 2, deviceEventId: 42, batch: "20260919-01");
        var text = deviceEvent.Format();

        Assert.Contains("pallet=pallet:P0001", text);
        Assert.Contains("station=10", text);
        Assert.Contains("device=2", text);
        Assert.Contains("event=42", text);
        Assert.Contains("batch=20260919-01", text);
        Assert.Contains("source=device", text);
        Assert.True(CollectEventIdentity.TryParse(text, out var parsed));
        Assert.Equal(deviceEvent, parsed);

        var local = CollectEventIdentity.ForLocalBatch("P0001", 10, 2, Day1, " ");
        Assert.False(local.FromDeviceEvent);
        Assert.Equal(Day1.Ticks, local.EventNumber);
        Assert.Equal("unbatched", local.Batch);
        Assert.True(CollectEventIdentity.TryParse(local.Format(), out var parsedLocal));
        Assert.Equal(local, parsedLocal);

        Assert.NotEqual(
            CollectEventIdentity.ForDeviceEvent("P0001", 10, 2, 42, "B1"),
            CollectEventIdentity.ForDeviceEvent("P0001", 10, 3, 42, "B1"));
        Assert.NotEqual(
            CollectEventIdentity.ForDeviceEvent("P0001", 10, 2, 42, "B1"),
            CollectEventIdentity.ForDeviceEvent("P0001", 10, 2, 43, "B1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => CollectEventIdentity.ForDeviceEvent("P0001", 10, 2, 0, "B1"));
        Assert.False(CollectEventIdentity.TryParse("not-an-identity", out _));
    }

    [Fact]
    public void Device_target_fingerprint_changes_when_device_or_trigger_target_changes()
    {
        var connection = new PlcConnection { Id = 1, Name = "PLC-1", Host = "10.0.0.1", Port = 6000, Brand = PlcBrand.SiemensS7 };
        var station = new Station
        {
            Id = 10,
            Code = "ST010",
            PlcConnectionId = 1,
            TriggerAddress = "D100",
            TriggerValue = 1,
            EventIdAddress = "D300",
            ConfirmationRequestAddress = "D310",
            ConfirmationAckAddress = "D320"
        };

        var baseline = DeviceTargetFingerprint.Of(connection, station);
        Assert.NotEmpty(baseline);
        Assert.Equal(baseline, DeviceTargetFingerprint.Of(connection, station));

        var replacedDevice = new PlcConnection { Id = 1, Name = "PLC-1", Host = "10.0.0.1", Port = 6001, Brand = PlcBrand.SiemensS7 };
        Assert.NotEqual(baseline, DeviceTargetFingerprint.Of(replacedDevice, station));

        var renamedBrand = new PlcConnection { Id = 1, Name = "PLC-1", Host = "10.0.0.1", Port = 6000, Brand = PlcBrand.ModbusTcp };
        Assert.NotEqual(baseline, DeviceTargetFingerprint.Of(renamedBrand, station));

        var movedTrigger = new Station
        {
            Id = 10,
            Code = "ST010",
            PlcConnectionId = 1,
            TriggerAddress = "D102",
            TriggerValue = 1,
            EventIdAddress = "D300",
            ConfirmationRequestAddress = "D310",
            ConfirmationAckAddress = "D320"
        };
        Assert.NotEqual(baseline, DeviceTargetFingerprint.Of(connection, movedTrigger));

        var changedEventAddress = new Station
        {
            Id = 10,
            Code = "ST010",
            PlcConnectionId = 1,
            TriggerAddress = "D100",
            TriggerValue = 1,
            EventIdAddress = "D304",
            ConfirmationRequestAddress = "D310",
            ConfirmationAckAddress = "D320"
        };
        Assert.NotEqual(baseline, DeviceTargetFingerprint.Of(connection, changedEventAddress));
    }

    [Fact]
    public void Database_state_alone_never_proves_device_identity_even_within_24_hours()
    {
        var checkedAt = Day1.AddHours(30);
        var lastConfirmed = Day1; // 30 小时前
        Assert.False(DeviceIdentityRules.DatabaseStateAloneProvesDeviceIdentity(checkedAt, lastConfirmed));
        Assert.True(DeviceIdentityRules.RequiresCurrentPlcObservation(checkedAt, lastConfirmed));

        var justNow = Day1.AddHours(30);
        Assert.False(DeviceIdentityRules.DatabaseStateAloneProvesDeviceIdentity(checkedAt, justNow));
        Assert.True(DeviceIdentityRules.RequiresCurrentPlcObservation(checkedAt, justNow));

        Assert.False(DeviceIdentityRules.DatabaseStateAloneProvesDeviceIdentity(checkedAt, null));
        Assert.Equal(TimeSpan.Zero, DeviceIdentityRules.DatabaseOnlyTrustWindow);
    }

    [Fact]
    public async Task Confirmation_recovery_refuses_old_result_when_pallet_code_is_reused_by_new_session()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var pending = new StubPendingStore();
        pending.ManualReview.Add(new PendingWriteBack
        {
            Id = 1,
            MonthKey = "202609",
            PalletCode = "P-REUSED",
            SerialNo = "OLD-SERIAL",
            StationId = 10,
            StationCode = "ST010",
            PalletSessionId = 1,
            PlcConnectionId = 1,
            TriggerAddress = "D100",
            TriggerValue = 1,
            ConnectionFingerprint = "fp-old",
            ResultCode = ResultCodes.Success,
            ManualReviewRequired = true
        });
        var active = new StubActiveSessions();
        active.Rows["P-REUSED"] = new ActiveSessionIndex
        {
            PalletCode = "P-REUSED",
            SerialNo = "NEW-SERIAL",
            SessionId = 2,
            MonthKey = "202609",
            StartTime = Day1
        };
        var service = new ConfirmationRecoveryService(
            pending,
            new AllowAllAuthorizer(),
            env.Config,
            new NoQueueAccess(),
            sessions: active);

        var result = await service.ResolveAsync(
            "202609",
            1,
            "engineer",
            "核对原事件",
            "现场确认旧托盘已离开",
            PendingConfirmationResolutionMode.SameEventConfirmed);

        Assert.False(result.Resolved);
        Assert.Contains("新托盘", result.Error);
        Assert.Empty(pending.ResolvedCalls);
    }

    // ── 运行库：会话落库/关闭/异常/确认/恢复读取 ─────────────────────
    [Fact]
    public async Task Session_trace_persists_identity_trigger_ack_fingerprint_and_start_time()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var eventIdentity = "pallet:pallet:P-TRACE;station=10;device=1;event=101;batch=S1;source=device";
        var request = env.FirstRequest("P-TRACE", "S-TRACE", Day1, new SessionEventTrace(
            0, "pallet:P-TRACE", eventIdentity, 1, ResultCodes.Success, "fp-trace", Day1));

        await env.Store.SaveAsync(request);

        var session = await env.Store.GetSessionAsync("202609", request.Record.PalletSessionId);
        Assert.NotNull(session);
        Assert.Equal("pallet:P-TRACE", session!.PalletIdentity);
        Assert.Equal(eventIdentity, session.EventIdentity);
        Assert.Equal((short)1, session.TriggerValue);
        Assert.Equal(ResultCodes.Success, session.AckValue);
        Assert.Equal("fp-trace", session.DeviceTargetFingerprint);
        Assert.Equal(Day1, session.StartTime);
        Assert.Equal(eventIdentity, request.Record.EventIdentity);
    }

    [Fact]
    public async Task Closing_last_station_records_reason_and_abnormal_marking_does_not_downgrade_it()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var first = env.FirstRequest("P-CLOSE", "S-CLOSE", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        var last = env.FollowingRequest("P-CLOSE", "S-CLOSE", Day1.AddMinutes(2), sessionId, close: true, stationId: 60, stationCode: "ST060",
            sessionTrace: new SessionEventTrace(sessionId, "pallet:P-CLOSE", "evt-close", 1, ResultCodes.Success, "fp", Day1));
        await env.Store.SaveAsync(last);

        var closed = await env.Store.GetSessionAsync("202609", sessionId);
        Assert.NotNull(closed);
        Assert.Equal(SessionStatus.Closed, closed!.Status);
        Assert.Equal(last.Record.CompleteTime, closed.EndTime);
        Assert.Equal(PalletSessionCloseReasons.LastStationCompleted, closed.CloseReason);
        Assert.Equal(ResultCodes.Success, closed.AckValue);
        Assert.NotNull(closed.LastConfirmedAt);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(closed));

        // 迟到的异常标记（例如下一件同托盘码覆盖）不能把已正常结束的会话降级。
        await env.Store.MarkSessionAbnormalAsync("202609", sessionId, Day1.AddHours(1));
        var after = await env.Store.GetSessionAsync("202609", sessionId);
        Assert.Equal(SessionStatus.Closed, after!.Status);
        Assert.Equal(PalletSessionCloseReasons.LastStationCompleted, after.CloseReason);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(after));
    }

    [Fact]
    public async Task Marking_open_session_abnormal_records_reason_and_recovery_can_complete_it()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var first = env.FirstRequest("P-ABN", "S-ABN", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        await env.Store.MarkSessionAbnormalAsync("202609", sessionId, Day1.AddMinutes(1));
        var abnormal = await env.Store.GetSessionAsync("202609", sessionId);
        Assert.NotNull(abnormal);
        Assert.Equal(SessionStatus.Abnormal, abnormal!.Status);
        Assert.Equal(PalletSessionCloseReasons.SupersededByNextPallet, abnormal.CloseReason);
        Assert.Equal(Day1.AddMinutes(1), abnormal.EndTime);

        var completed = await env.Store.CompleteRecoveredSessionAsync(
            "202609",
            sessionId,
            Day1.AddMinutes(2),
            PalletSessionCloseReasons.RecoveryLastStationCompleted,
            "evt-recovered",
            ResultCodes.Success);

        Assert.True(completed);
        var recovered = await env.Store.GetSessionAsync("202609", sessionId);
        Assert.Equal(SessionStatus.Closed, recovered!.Status);
        Assert.Equal(PalletSessionCloseReasons.RecoveryLastStationCompleted, recovered.CloseReason);
        Assert.Equal("evt-recovered", recovered.EventIdentity);
        Assert.Equal(ResultCodes.Success, recovered.AckValue);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(recovered));
    }

    [Fact]
    public async Task Session_confirmation_backfills_ack_value_and_last_confirmed_time()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var first = env.FirstRequest("P-ACK", "S-ACK", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        await env.Store.RecordSessionConfirmationAsync("202609", sessionId, 5, Day1.AddSeconds(5));
        var session = await env.Store.GetSessionAsync("202609", sessionId);

        Assert.NotNull(session);
        Assert.Equal((short)5, session!.AckValue);
        Assert.Equal(Day1.AddSeconds(5), session.LastConfirmedAt);
    }

    [Fact]
    public async Task Recovery_store_lists_only_unfinished_sessions_and_returns_progress()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var open = env.FirstRequest("P-OPEN", "S-OPEN", Day1);
        await env.Store.SaveAsync(open);

        var toClose = env.FirstRequest("P-CLOSED", "S-CLOSED", Day1);
        await env.Store.SaveAsync(toClose);
        await env.Store.SaveAsync(env.FollowingRequest("P-CLOSED", "S-CLOSED", Day1.AddMinutes(1),
            toClose.Record.PalletSessionId, close: true, stationId: 60, stationCode: "ST060"));

        var unfinished = await env.Store.ListUnfinishedSessionsAsync();
        var item = Assert.Single(unfinished);
        Assert.Equal("P-OPEN", item.PalletCode);
        Assert.Equal(SessionStatus.Open, item.Status);
        Assert.Equal(10, item.LastStationId);
        Assert.Equal("ST010", item.LastStationCode);
        Assert.Equal("", item.RecipeCode);

        var progress = await env.Store.ListSessionProgressAsync(item.MonthKey, item.SessionId);
        Assert.Single(progress);
        Assert.Equal(10, progress[0].StationId);
        Assert.Equal(ResultCodes.Success, progress[0].ResultCode);

        var state = await env.Store.FindSessionAsync(item.MonthKey, item.SessionId);
        Assert.Equal(SessionStatus.Open, state!.Status);
    }

    // ── 启动恢复屏障 ────────────────────────────────────────────────
    [Fact]
    public async Task Barrier_runs_seven_steps_in_order_and_publishes_recovering_until_ready()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var first = env.FirstRequest("P-BARRIER", "S-BARRIER", Day1);
        await env.Store.SaveAsync(first);
        await env.Sessions.RemoveByPalletAsync("P-BARRIER");

        var status = new RuntimeStatusHub();
        CollectionReadinessStatus? observedDuringProbe = null;
        var barrier = env.CreateBarrier(status);
        var probe = new StubPlcProbe((snapshot, ct) =>
        {
            observedDuringProbe = status.CollectionReadiness;
            return Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "PLC 已确认：触发有效 0 站", 0));
        });

        var report = await barrier.RunAsync(probe);

        Assert.True(report.IsReady);
        Assert.Equal(RecoveryPhase.Ready, report.Phase);
        Assert.Equal("运行中", report.DisplayText);
        Assert.Equal(7, report.Steps.Count);
        Assert.Equal(
            [
                RecoveryStep.LoadUnfinishedSessions,
                RecoveryStep.LoadPendingConfirmations,
                RecoveryStep.LoadReplayQueue,
                RecoveryStep.ReconcileIndexes,
                RecoveryStep.CheckConfigurationVersion,
                RecoveryStep.ConfirmPlcState,
                RecoveryStep.CompleteRecovery
            ],
            report.Steps.Select(x => x.Step).ToArray());
        Assert.All(report.Steps, step => Assert.True(step.Ok));

        // 恢复推进期间页面必须看到“恢复中 · <步骤>”，完成后才变为“运行中”。
        Assert.NotNull(observedDuringProbe);
        Assert.True(observedDuringProbe!.IsRecovering);
        Assert.Equal(RecoveryPhase.InProgress, observedDuringProbe.Phase);
        Assert.Equal(RecoveryStep.ConfirmPlcState, observedDuringProbe.CurrentStep);
        Assert.Contains("恢复中 · 确认 PLC 当前状态", observedDuringProbe.StatusText);

        Assert.False(status.CollectionReadiness.Ready == false);
        Assert.True(status.CollectionReadiness.Ready);
        Assert.Equal(RecoveryPhase.Ready, status.CollectionReadiness.Phase);
        Assert.Equal("运行中", status.CollectionReadiness.StatusText);
        Assert.True(barrier.Current.IsReady);

        // 断电遗留的 Open 会话仍在制：恢复屏障必须补回在制索引。
        var active = await env.Sessions.FindByPalletAsync("P-BARRIER");
        Assert.NotNull(active);
        Assert.Equal(first.Record.PalletSessionId, active!.SessionId);
    }

    [Fact]
    public async Task Barrier_completes_session_whose_last_station_record_was_committed_before_crash()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var first = env.FirstRequest("P-CRASH", "S-CRASH", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        // 末站记录已入库，但会话关闭尚未落（模拟提交后硬退出）。
        var last = env.FollowingRequest("P-CRASH", "S-CRASH", Day1.AddMinutes(2), sessionId, close: false,
            stationId: 60, stationCode: "ST060", sessionTrace: new SessionEventTrace(
                sessionId, "pallet:P-CRASH", "evt-last", 1, ResultCodes.Success, "fp", Day1));
        await env.Store.SaveAsync(last);

        var status = new RuntimeStatusHub();
        var barrier = env.CreateBarrier(status);
        var report = await barrier.RunAsync(new StubPlcProbe((_, _) =>
            Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "ok", 0))));

        Assert.True(report.IsReady);
        var session = await env.Store.GetSessionAsync("202609", sessionId);
        Assert.Equal(SessionStatus.Closed, session!.Status);
        Assert.Equal(PalletSessionCloseReasons.RecoveryLastStationCompleted, session.CloseReason);
        Assert.Equal(last.Record.CompleteTime, session.EndTime);
        Assert.True(PalletSessionStateMachine.IsCompletedNormally(session));
        Assert.Contains(report.Steps, step => step.Step == RecoveryStep.CompleteRecovery && step.Summary.Contains("补齐关闭 1 条"));

        // 已关闭会话的在制索引必须被清理。
        Assert.Null(await env.Sessions.FindByPalletAsync("P-CRASH"));
    }

    [Fact]
    public async Task Barrier_removes_stale_active_index_and_restores_open_session_index()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var open = env.FirstRequest("P-OPEN2", "S-OPEN2", Day1);
        await env.Store.SaveAsync(open);
        await env.Sessions.RemoveByPalletAsync("P-OPEN2");

        await env.Sessions.UpsertAsync(new ActiveSessionIndex
        {
            PalletCode = "P-STALE",
            SerialNo = "S-STALE",
            SessionId = 999999,
            MonthKey = "202609",
            StartTime = Day1,
            LastActivityAt = Day1
        });

        var status = new RuntimeStatusHub();
        var barrier = env.CreateBarrier(status);
        var report = await barrier.RunAsync(new StubPlcProbe((_, _) =>
            Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "ok", 0))));

        Assert.True(report.IsReady);
        var restored = await env.Sessions.FindByPalletAsync("P-OPEN2");
        Assert.NotNull(restored);
        Assert.Equal(open.Record.PalletSessionId, restored!.SessionId);
        Assert.Null(await env.Sessions.FindByPalletAsync("P-STALE"));
        Assert.Contains(report.Steps, step => step.Step == RecoveryStep.CompleteRecovery
            && step.Summary.Contains("恢复在制索引 1 条")
            && step.Summary.Contains("清理过期索引 1 条"));
    }

    [Fact]
    public async Task Barrier_is_blocked_when_plc_state_cannot_be_confirmed()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var status = new RuntimeStatusHub();
        var barrier = env.CreateBarrier(status);
        var probe = new StubPlcProbe((_, _) =>
            Task.FromResult(RecoveryStepResult.Failure(RecoveryStep.ConfirmPlcState, "PLC 连接未建立")));

        var report = await barrier.RunAsync(probe);

        Assert.Equal(RecoveryPhase.Blocked, report.Phase);
        Assert.False(report.IsReady);
        Assert.Equal("恢复未完成", report.DisplayText);
        Assert.Equal(RecoveryStep.ConfirmPlcState, report.Steps[^1].Step);
        Assert.False(report.Steps[^1].Ok);
        Assert.Contains("PLC 连接未建立", report.BlockedReason);
        Assert.Equal(RecoveryPhase.Blocked, barrier.Current.Phase);

        var readiness = status.CollectionReadiness;
        Assert.False(readiness.Ready);
        Assert.False(readiness.IsRecovering);
        Assert.Equal(RecoveryPhase.Blocked, readiness.Phase);
        Assert.Equal("启动核对未完成", readiness.StatusText);
        Assert.Contains("PLC 连接未建立", readiness.Reason);
    }

    [Fact]
    public async Task Barrier_blocks_at_step_six_when_no_plc_probe_is_supplied()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var status = new RuntimeStatusHub();
        var barrier = env.CreateBarrier(status);

        var report = await barrier.RunAsync(null);

        Assert.Equal(RecoveryPhase.Blocked, report.Phase);
        Assert.Equal(6, report.Steps.Count);
        Assert.Equal(RecoveryStep.ConfirmPlcState, report.Steps[^1].Step);
        Assert.Contains("未提供 PLC 当前状态探针", report.BlockedReason);
        Assert.False(status.CollectionReadiness.Ready);
        Assert.Equal(RecoveryPhase.Blocked, status.CollectionReadiness.Phase);
    }

    [Fact]
    public async Task Barrier_blocks_when_index_relay_makes_no_progress()
    {
        await using var env = await RecoveryEnv.CreateAsync();
        var relay = new StubIndexRelay { Pending = 5, AppliedPerCall = 0 };
        env.Relay = relay;
        var status = new RuntimeStatusHub();
        var barrier = env.CreateBarrier(status);

        var report = await barrier.RunAsync(new StubPlcProbe((_, _) =>
            Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "ok", 0))));

        Assert.Equal(RecoveryPhase.Blocked, report.Phase);
        Assert.Equal(RecoveryStep.ReconcileIndexes, report.Steps[^1].Step);
        Assert.Contains("未决意图", report.Steps[^1].Error);
        Assert.False(status.CollectionReadiness.Ready);
        Assert.Equal(RecoveryPhase.Blocked, status.CollectionReadiness.Phase);
    }

    // ── 测试夹具与替身 ─────────────────────────────────────────────
    private sealed class RecoveryEnv : IAsyncDisposable
    {
        private readonly TempWorkspace _workspace;
        private readonly ConfigDbContext _configDb;

        private RecoveryEnv(TempWorkspace workspace, ConfigDbContext configDb, RuntimeStore store,
            ActiveSessionStore sessions, ConfigRepository config)
        {
            _workspace = workspace;
            _configDb = configDb;
            Store = store;
            Sessions = sessions;
            Config = config;
        }

        public RuntimeStore Store { get; }
        public ActiveSessionStore Sessions { get; }
        public ConfigRepository Config { get; }
        public StubIndexRelay Relay { get; set; } = new();

        public static async Task<RecoveryEnv> CreateAsync()
        {
            var workspace = new TempWorkspace();
            var configDb = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
            configDb.ConfigVersions.Add(new ConfigVersion { Version = 3 });
            configDb.PlcConnections.Add(new PlcConnection { Id = 1, Name = "PLC-1", Brand = PlcBrand.SiemensS7, Host = "127.0.0.1", Port = 6000, Enabled = true });
            configDb.Stations.Add(new Station
            {
                Id = 10,
                Code = "ST010",
                Name = "首站",
                Sequence = 1,
                IsFirstStation = true,
                Enabled = true,
                PlcConnectionId = 1,
                TriggerAddress = "D100",
                TriggerValue = 1
            });
            configDb.Stations.Add(new Station
            {
                Id = 60,
                Code = "ST060",
                Name = "末站",
                Sequence = 6,
                IsLastStation = true,
                Enabled = true,
                PlcConnectionId = 1,
                TriggerAddress = "D200",
                TriggerValue = 1
            });
            await configDb.SaveChangesAsync();
            configDb.ChangeTracker.Clear();

            var repo = new ConfigRepository(configDb, TestDatabase.FactoryFor(configDb));
            var factory = new RuntimeDbFactory(workspace.Path("runtime"));
            var curves = new CurveFileStore(workspace.Path("curves"));
            var sessions = new ActiveSessionStore(configDb);
            var store = new RuntimeStore(factory, curves, sessions);

            return new RecoveryEnv(workspace, configDb, store, sessions, repo);
        }

        public CollectionRecoveryBarrier CreateBarrier(RuntimeStatusHub status)
        {
            var services = new ServiceCollection();
            services.AddSingleton<IPalletSessionRecoveryStore>(Store);
            services.AddSingleton<IActiveSessionStore>(Sessions);
            services.AddSingleton<IConfigRepository>(Config);
            services.AddSingleton<IPendingWriteBackStore>(new StubPendingStore());
            services.AddSingleton<ISpoolStore>(new StubSpoolStore());
            services.AddSingleton<ISessionIndexRelay>(Relay);
            var provider = services.BuildServiceProvider();
            return new CollectionRecoveryBarrier(
                provider.GetRequiredService<IServiceScopeFactory>(),
                status,
                NullLogger.Instance);
        }

        public CollectSaveRequest FirstRequest(string palletCode, string serialNo, DateTime triggerTime,
            SessionEventTrace? sessionTrace = null)
            => new()
            {
                MonthKey = "202609",
                UpsertSession = new PalletSession
                {
                    SerialNo = serialNo,
                    PalletCode = palletCode,
                    StartTime = triggerTime,
                    Status = SessionStatus.Open
                },
                ActiveSession = new ActiveSessionIndex
                {
                    PalletCode = palletCode,
                    SerialNo = serialNo,
                    MonthKey = "202609",
                    StartTime = triggerTime
                },
                Record = BuildRecord(palletCode, serialNo, triggerTime, 10, "ST010"),
                SessionTrace = sessionTrace
            };

        public CollectSaveRequest FollowingRequest(string palletCode, string serialNo, DateTime triggerTime,
            long sessionId, bool close, int stationId, string stationCode, SessionEventTrace? sessionTrace = null)
            => new()
            {
                MonthKey = "202609",
                CloseSession = close,
                RemoveActiveSession = close,
                Record = BuildRecord(palletCode, serialNo, triggerTime, stationId, stationCode, sessionId),
                SessionTrace = sessionTrace
            };

        private static CollectRecord BuildRecord(string palletCode, string serialNo, DateTime triggerTime,
            int stationId, string stationCode, long sessionId = 0)
            => new()
            {
                PalletSessionId = sessionId,
                SerialNo = serialNo,
                PalletCode = palletCode,
                StationId = stationId,
                StationCode = stationCode,
                TriggerTime = triggerTime,
                CompleteTime = triggerTime.AddMilliseconds(120),
                DurationMs = 120,
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                Products =
                [
                    new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok }
                ],
                TagValues = []
            };

        public async ValueTask DisposeAsync()
        {
            await _configDb.DisposeAsync();
            _workspace.Dispose();
        }
    }

    private sealed class StubPlcProbe : IRecoveryPlcProbe
    {
        private readonly Func<AppConfigurationSnapshot, CancellationToken, Task<RecoveryStepResult>> _handler;

        public StubPlcProbe(Func<AppConfigurationSnapshot, CancellationToken, Task<RecoveryStepResult>> handler)
            => _handler = handler;

        public Task<RecoveryStepResult> ConfirmCurrentStateAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default)
            => _handler(snapshot, cancellationToken);
    }

    private sealed class StubIndexRelay : ISessionIndexRelay
    {
        public int Pending { get; set; }
        public int AppliedPerCall { get; set; } = 200;
        public int Relayed { get; private set; }

        public Task<int> RelayPendingAsync(int takePerMonth, CancellationToken cancellationToken = default)
        {
            var applied = Math.Min(Pending, AppliedPerCall);
            Pending -= applied;
            Relayed += applied;
            return Task.FromResult(applied);
        }

        public Task<int> CountPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Pending);
    }

    private sealed class StubSpoolStore : ISpoolStore
    {
        public Task<string> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);
        public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListPageAsync(int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);
        public Task<bool> HasMonthEntriesAsync(string monthKey, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> HasPendingForStationAsync(int stationId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task DeleteAsync(string fileName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<CollectSaveRequest?> ReadOneAsync(string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult<CollectSaveRequest?>(null);
        public Task<SpoolBacklog> DescribeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new SpoolBacklog(0, null));
        public Task<IReadOnlyList<SpoolEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SpoolEntry>>([]);
        public Task NoteFailureAsync(string fileName, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubPendingStore : IPendingWriteBackStore
    {
        public List<PendingWriteBack> Pending { get; } = [];
        public List<PendingWriteBack> ManualReview { get; } = [];
        public List<long> ResolvedCalls { get; } = [];
        public Task SaveAsync(PendingWriteBack pending, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<PendingWriteBack?> FindOldestUnconfirmedAsync(int stationId, CancellationToken cancellationToken = default)
            => Task.FromResult<PendingWriteBack?>(null);
        public Task<IReadOnlyList<PendingWriteBack>> ListManualReviewAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PendingWriteBack>>(ManualReview.ToArray());
        public Task<IReadOnlyList<PendingWriteBack>> ListUnconfirmedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PendingWriteBack>>(Pending.ToArray());
        public Task DeleteAsync(string monthKey, long id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteByRecordIdAsync(string monthKey, long collectRecordId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordFailedAttemptAsync(string monthKey, long id, int attempts, DateTime nextAttemptAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequireManualReviewAsync(string monthKey, long id, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequireManualReviewByRecordIdAsync(string monthKey, long collectRecordId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ResolveManualReviewAsync(string monthKey, long id, string operatorName, string reason, string deviceStateEvidence, DateTime resolvedAt, CancellationToken cancellationToken = default)
        {
            ResolvedCalls.Add(id);
            return Task.FromResult(true);
        }
    }

    private sealed class AllowAllAuthorizer : IConfigurationAuthorizer
    {
        public Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthorizeRoleAsync(string actor, IReadOnlyCollection<string> allowedRoles, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthorizeCurrentRoleAsync(IReadOnlyCollection<string> allowedRoles, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoQueueAccess : IPlcQueueAccess
    {
        public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue queue, out string? reason)
        {
            queue = null!;
            reason = "测试未提供队列";
            return false;
        }
    }

    private sealed class StubActiveSessions : IActiveSessionStore
    {
        public Dictionary<string, ActiveSessionIndex> Rows { get; } = new(StringComparer.Ordinal);
        public Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => Task.FromResult(Rows.TryGetValue(palletCode, out var row) ? row : null);
        public Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default)
        {
            Rows[session.PalletCode] = session;
            return Task.CompletedTask;
        }
        public Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
        {
            Rows.Remove(palletCode);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ActiveSessionIndex>>(Rows.Values.ToArray());
    }
}
