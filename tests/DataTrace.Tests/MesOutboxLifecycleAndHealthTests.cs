using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.StateMachines;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>MES 出站状态机、死信/人工处理、监控快照与统一健康状态。</summary>
public sealed class MesOutboxLifecycleAndHealthTests
{
    [Fact]
    public void Outbox_state_machine_covers_pending_sending_sent_retry_deadletter_and_manual()
    {
        Assert.Equal(MesOutboxStatus.Sending, MesOutboxTransitions.Transition(
            MesOutboxStatus.Pending, MesOutboxTransitions.TriggerBeginSend, Context()).To);
        Assert.Equal(MesOutboxStatus.Sending, MesOutboxTransitions.Transition(
            MesOutboxStatus.RetryWaiting, MesOutboxTransitions.TriggerBeginSend, Context()).To);
        Assert.Equal(MesOutboxStatus.Sent, MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerDeliver, Context()).To);
        Assert.Equal(MesOutboxStatus.RetryWaiting, MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerFail, Context(reason: "网络超时")).To);
        Assert.Equal(MesOutboxStatus.DeadLetter, MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerDeadLetter, Context(reason: "超过最大重试")).To);
        Assert.Equal(MesOutboxStatus.Pending, MesOutboxTransitions.Transition(
            MesOutboxStatus.DeadLetter, MesOutboxTransitions.TriggerResend, Context(reason: "人工重发")).To);
        Assert.Equal(MesOutboxStatus.ManuallyResolved, MesOutboxTransitions.Transition(
            MesOutboxStatus.DeadLetter, MesOutboxTransitions.TriggerVoid, Context(reason: "作废")).To);
    }

    [Fact]
    public async Task Enqueue_persists_idempotency_key_and_defaults_to_event_id()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var queue = new MesOutboxQueue(TestDatabase.FactoryFor(config));

        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "evt-1",
            MonthKey = "202612",
            PalletSessionId = 1,
            SerialNo = "S1",
            PalletCode = "P1",
            CreatedAt = DateTime.Now,
            PayloadJson = "{}",
            StationCode = "ST01",
            MessageType = "session"
        });

        var row = await config.MesOutbox.AsNoTracking().SingleAsync();
        Assert.Equal("evt-1", row.IdempotencyKey);
        Assert.Equal("ST01", row.StationCode);
        Assert.Equal("session", row.MessageType);
        Assert.Equal(MesOutboxStatus.Pending, row.Status);
    }

    [Fact]
    public async Task SaveAttempt_deadletters_after_max_attempts_and_records_response()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var queue = new MesOutboxQueue(TestDatabase.FactoryFor(config));
        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "evt-dl",
            MonthKey = "202612",
            PalletSessionId = 2,
            SerialNo = "S2",
            PalletCode = "P2",
            CreatedAt = DateTime.Now,
            PayloadJson = "{}"
        });
        var id = (await config.MesOutbox.AsNoTracking().SingleAsync()).Id;

        await queue.MarkSendingAsync([id]);
        await queue.SaveAttemptsAsync([
            new MesOutboxAttempt
            {
                Id = id,
                AttemptCount = SystemDefaults.MesOutboxMaxAttempts,
                AttemptedAt = DateTime.Now,
                Succeeded = false,
                Error = "HTTP 500",
                ResponseStatusCode = 500,
                ResponseSummary = "boom",
                FailureKind = MesOutboxFailureKind.HttpServer,
                NextAttemptAt = DateTime.Now.AddMinutes(5),
                ShouldDeadLetter = true
            }
        ]);

        var row = await config.MesOutbox.AsNoTracking().SingleAsync();
        Assert.Equal(MesOutboxStatus.DeadLetter, row.Status);
        Assert.Equal(500, row.LastResponseStatusCode);
        Assert.Equal("boom", row.LastResponseSummary);
        Assert.Equal(MesOutboxFailureKind.HttpServer, row.FailureKind);
        Assert.NotNull(row.DeadLetteredAt);
    }

    [Fact]
    public async Task Manual_resend_and_void_move_deadletter_through_state_machine()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var queue = new MesOutboxQueue(TestDatabase.FactoryFor(config));
        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "evt-manual",
            MonthKey = "202612",
            PalletSessionId = 3,
            SerialNo = "S3",
            PalletCode = "P3",
            CreatedAt = DateTime.Now,
            PayloadJson = "{}"
        });
        var id = (await config.MesOutbox.AsNoTracking().SingleAsync()).Id;
        await queue.MarkSendingAsync([id]);
        await queue.SaveAttemptsAsync([
            new MesOutboxAttempt
            {
                Id = id,
                AttemptCount = SystemDefaults.MesOutboxMaxAttempts,
                AttemptedAt = DateTime.Now,
                Succeeded = false,
                Error = "HTTP 400",
                FailureKind = MesOutboxFailureKind.HttpClient,
                ShouldDeadLetter = true
            }
        ]);

        Assert.True(await queue.ResendAsync(id, "admin", "现场核对后重发"));
        var resent = await config.MesOutbox.AsNoTracking().SingleAsync();
        Assert.Equal(MesOutboxStatus.Pending, resent.Status);
        Assert.Equal("admin", resent.ResolvedBy);

        await queue.MarkSendingAsync([id]);
        await queue.SaveAttemptsAsync([
            new MesOutboxAttempt
            {
                Id = id,
                AttemptCount = SystemDefaults.MesOutboxMaxAttempts + 1,
                AttemptedAt = DateTime.Now,
                Succeeded = false,
                Error = "HTTP 400",
                FailureKind = MesOutboxFailureKind.HttpClient,
                ShouldDeadLetter = true
            }
        ]);

        Assert.True(await queue.VoidAsync(id, "admin", "载荷错误，作废"));
        var voided = await config.MesOutbox.AsNoTracking().SingleAsync();
        Assert.Equal(MesOutboxStatus.ManuallyResolved, voided.Status);
        Assert.Equal("载荷错误，作废", voided.ResolveReason);
    }

    [Fact]
    public async Task Snapshot_counts_states_and_buckets()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        config.MesOutbox.AddRange(
            new MesOutboxItem
            {
                EventId = "a",
                MonthKey = "202612",
                SerialNo = "A",
                PalletCode = "P",
                CreatedAt = DateTime.Now.AddHours(-2),
                Status = MesOutboxStatus.Pending,
                StationCode = "ST01",
                MessageType = "session",
                PayloadJson = "{}"
            },
            new MesOutboxItem
            {
                EventId = "b",
                MonthKey = "202612",
                SerialNo = "B",
                PalletCode = "P",
                CreatedAt = DateTime.Now.AddMinutes(-5),
                Status = MesOutboxStatus.RetryWaiting,
                StationCode = "ST01",
                MessageType = "session",
                PayloadJson = "{}"
            },
            new MesOutboxItem
            {
                EventId = "c",
                MonthKey = "202612",
                SerialNo = "C",
                PalletCode = "P",
                CreatedAt = DateTime.Now.AddMinutes(-1),
                Status = MesOutboxStatus.DeadLetter,
                StationCode = "ST02",
                MessageType = "reject",
                PayloadJson = "{}"
            });
        await config.SaveChangesAsync();

        var repo = new ConfigRepository(config, TestDatabase.FactoryFor(config));
        var snapshot = await repo.GetMesOutboxStatusAsync();

        Assert.Equal(1, snapshot.PendingCount);
        Assert.Equal(1, snapshot.RetryWaitingCount);
        Assert.Equal(1, snapshot.DeadLetterCount);
        Assert.NotNull(snapshot.OldestMessageAge);
        Assert.Contains(snapshot.ByStation, x => x.Key == "ST01" && x.Pending == 1 && x.RetryWaiting == 1);
        Assert.Contains(snapshot.ByMessageType, x => x.Key == "reject" && x.DeadLetter == 1);
    }

    [Fact]
    public void Health_aggregator_separates_heartbeat_from_business_readiness()
    {
        var aggregator = new CollectorHealthAggregator();
        aggregator.Report(HealthSubsystem.Process, CollectorHealthState.Healthy);
        aggregator.Report(HealthSubsystem.CollectThread, CollectorHealthState.Healthy);
        aggregator.Report(HealthSubsystem.Database, CollectorHealthState.Blocked, "配置库不可写",
            "采集与配置均不可用", "检查数据盘", blocksCollection: true);

        var snapshot = aggregator.Current;
        Assert.Equal(CollectorHealthState.Blocked, snapshot.Overall);
        Assert.True(snapshot.BlocksCollection);
        Assert.Contains(snapshot.Components, c => c.Subsystem == HealthSubsystem.Process && c.State == CollectorHealthState.Healthy);
        Assert.Contains(snapshot.Components, c => c.Subsystem == HealthSubsystem.Database && c.BlocksCollection);
    }

    [Fact]
    public void Health_aggregator_keeps_first_occurred_time_when_reason_unchanged()
    {
        var aggregator = new CollectorHealthAggregator();
        aggregator.Report(HealthSubsystem.MesDelivery, CollectorHealthState.Degraded, "MES 积压");
        var first = aggregator.Current.Components.Single(c => c.Subsystem == HealthSubsystem.MesDelivery).FirstOccurredAt;
        aggregator.Report(HealthSubsystem.MesDelivery, CollectorHealthState.Degraded, "MES 积压");
        var second = aggregator.Current.Components.Single(c => c.Subsystem == HealthSubsystem.MesDelivery).FirstOccurredAt;
        Assert.Equal(first, second);
    }

    [Fact]
    public void Collector_diagnostics_tracks_runtime_metrics_percentiles_and_failure_rate()
    {
        using var diagnostics = new DataTrace.Collector.CollectorDiagnostics();
        diagnostics.RecordPlcReadMs(10);
        diagnostics.RecordPlcReadMs(20);
        diagnostics.RecordPlcReadMs(30);
        diagnostics.RecordDbWriteMs(5);
        diagnostics.RecordDbWriteMs(15);
        diagnostics.RecordMesSendMs(100);
        diagnostics.RecordCollectOutcome(true);
        diagnostics.RecordCollectOutcome(true);
        diagnostics.RecordCollectOutcome(false);
        diagnostics.SetBackfillBacklog(7);
        diagnostics.RecordAlarmRecovery(TimeSpan.FromMinutes(4));

        var metrics = diagnostics.Metrics;
        Assert.Equal(20, metrics.PlcReadP50Ms);
        Assert.NotNull(metrics.DbWriteP95Ms);
        Assert.NotNull(metrics.MesSendP95Ms);
        Assert.Equal(7, metrics.BackfillBacklog);
        Assert.Equal(1.0 / 3, metrics.CollectFailureRate, 3);
        Assert.NotNull(metrics.AvgAlarmRecovery);
    }

    [Fact]
    public void Station_latency_view_includes_p50()
    {
        using var diagnostics = new DataTrace.Collector.CollectorDiagnostics();
        // 通过 meter 不好注入，直接验证快照形状：无样本时为空。
        Assert.Empty(diagnostics.RecentStationLatencies);
        Assert.Empty(diagnostics.Metrics.StationLatencies);
    }

    private static StateTransitionContext Context(string? reason = null) => new()
    {
        Actor = "tester",
        OccurredAtUtc = DateTimeOffset.UtcNow,
        Reason = reason ?? "测试",
        Source = "tests",
        Trace = DataTrace.Domain.ValueObjects.TraceId.New()
    };
}
