using DataTrace.Application.Alarms;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Operations;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// 容量保护与背压（改进项 5 / 审计 Q12）：统一守卫 + 日志队列 + 六类键。
/// 验收点：阈值暂停新任务、报警所需快照字段、保留最老任务信息、积压原因、内存有界。
/// </summary>
public class QueueCapacityTests
{
    [Fact]
    public void Guard_tracks_depth_and_pressure_levels()
    {
        var guard = new QueueCapacityGuard("t", "测试队列", capacity: 10, warnThreshold: 8);

        Assert.Equal(QueuePressureLevel.Normal, guard.Pressure);
        Assert.False(guard.IntakePaused);
        Assert.True(guard.TryAdmit());

        guard.ReportDepth(8);
        Assert.Equal(QueuePressureLevel.Warn, guard.Pressure);
        Assert.True(guard.TryAdmit());

        guard.ReportDepth(10);
        Assert.Equal(QueuePressureLevel.Saturated, guard.Pressure);
        Assert.True(guard.IntakePaused);
        Assert.False(guard.TryAdmit());
    }

    [Fact]
    public void Saturated_guard_pauses_intake_and_keeps_oldest_task_info()
    {
        var guard = new QueueCapacityGuard("t", "测试队列", capacity: 2);
        var t1 = new DateTime(2026, 12, 19, 8, 0, 0);
        var t2 = new DateTime(2026, 12, 19, 8, 1, 0);

        guard.OnEnqueued(t1, "SN-001");
        guard.OnEnqueued(t2, "SN-002");
        guard.ReportDepth(2);
        guard.SetBacklogReason("消费停摆");
        guard.ReportRejected(t2, "SN-002");

        var snap = guard.Snapshot();
        Assert.Equal(QueuePressureLevel.Saturated, snap.Pressure);
        Assert.True(snap.IntakePaused);
        // 更晚的条目不会顶掉最老那条：「保留最老任务信息」。
        Assert.Equal(t1, snap.OldestAt);
        Assert.Equal("SN-001", snap.OldestInfo);
        Assert.Equal("消费停摆", snap.BacklogReason);
        Assert.Equal(1, snap.RejectedCount);
        Assert.NotNull(snap.SaturatedSince);
    }

    [Fact]
    public void Oldest_info_survives_until_depth_returns_to_zero()
    {
        var guard = new QueueCapacityGuard("t", "测试队列", capacity: 2);
        var oldestAt = new DateTime(2026, 12, 19, 7, 0, 0);
        guard.OnEnqueued(oldestAt, "SN-OLD");
        guard.ReportDepth(2);

        // 消费到 0 之前，最老任务信息一直留着 —— 饱和全过程都能回答「最老那笔是什么」。
        guard.ReportDepth(1);
        Assert.Equal("SN-OLD", guard.Snapshot().OldestInfo);

        guard.ReportDepth(0);
        guard.ResetOldestIfIdle();
        var snap = guard.Snapshot();
        Assert.Null(snap.OldestAt);
        Assert.Null(snap.OldestInfo);
        Assert.Null(snap.BacklogReason);
        Assert.Null(snap.SaturatedSince);
    }

    [Fact]
    public void Registry_collects_all_six_queue_keys()
    {
        var registry = new QueueCapacityRegistry();
        foreach (var key in QueueCapacityKeys.All)
        {
            registry.GetOrAdd(key, key, 100);
        }

        var snapshots = registry.Snapshot();
        Assert.Equal(6, snapshots.Count);
        Assert.Contains(snapshots, s => s.Key == QueueCapacityKeys.PlcRead);
        Assert.Contains(snapshots, s => s.Key == QueueCapacityKeys.CollectTask);
        Assert.Contains(snapshots, s => s.Key == QueueCapacityKeys.Spool);
        Assert.Contains(snapshots, s => s.Key == QueueCapacityKeys.MesOutbox);
        Assert.Contains(snapshots, s => s.Key == QueueCapacityKeys.RealtimeEvent);
        Assert.Contains(snapshots, s => s.Key == QueueCapacityKeys.Log);
    }

    [Fact]
    public void Register_installs_existing_guard_instance()
    {
        var registry = new QueueCapacityRegistry();
        var guard = new QueueCapacityGuard("x", "X", 5);
        registry.Register(guard);
        guard.ReportDepth(5);

        Assert.True(registry.TryGet("x", out var found));
        Assert.Same(guard, found);
        Assert.Single(registry.Saturated());
    }

    [Fact]
    public void Bounded_log_queue_is_memory_bounded_and_keeps_oldest_info()
    {
        var queue = new BoundedLogQueue("log", "日志队列", capacity: 3);
        var t0 = new DateTime(2026, 12, 19, 6, 0, 0);

        for (var i = 0; i < 3; i++)
        {
            queue.Enqueue(t0.AddMinutes(i), "Info", $"msg-{i}", "src");
        }

        Assert.Equal(3, queue.Count);

        // 第 4 条挤出最旧的 msg-0：内存有界，但最老任务信息留在守卫上。
        queue.Enqueue(t0.AddMinutes(3), "Warn", "msg-3", "src");
        Assert.Equal(3, queue.Count);
        var items = queue.Snapshot();
        Assert.Equal(3, items.Count);
        Assert.DoesNotContain(items, e => e.Message == "msg-0");
        Assert.Contains(items, e => e.Message == "msg-3");

        var snap = queue.Guard.Snapshot();
        Assert.Equal(1, snap.RejectedCount);
        Assert.NotNull(snap.OldestAt);
        Assert.Equal(QueuePressureLevel.Saturated, snap.Pressure);
        Assert.False(queue.Guard.TryAdmit());
    }

    [Fact]
    public void Bounded_log_queue_clear_resets_oldest_when_idle()
    {
        var queue = new BoundedLogQueue("log", "日志队列", capacity: 2);
        queue.Enqueue(DateTime.Now, "Error", "boom");
        queue.Clear();

        Assert.Equal(0, queue.Count);
        var snap = queue.Guard.Snapshot();
        Assert.Equal(0, snap.Depth);
        Assert.Null(snap.OldestInfo);
        Assert.Null(snap.BacklogReason);
    }

    [Fact]
    public void Backlog_reason_is_visible_in_snapshot_for_display()
    {
        var guard = new QueueCapacityGuard("spool", "补传队列", 100);
        guard.ReportDepth(100);
        guard.SetBacklogReason("写库持续失败，补传停摆");

        var snap = guard.Snapshot();
        Assert.Equal("写库持续失败，补传停摆", snap.BacklogReason);
        // 诊断页 / 报警共用的字段都在快照上，不需要再查队列本体。
        Assert.Equal("补传队列", snap.DisplayName);
        Assert.Equal(100, snap.Capacity);
        Assert.Equal(1.0, snap.FillRatio);
    }

    [Fact]
    public void Capacity_constants_cover_all_six_queues_with_positive_limits()
    {
        Assert.True(SystemDefaults.PlcReadQueueCapacity > 0);
        Assert.True(SystemDefaults.CollectTaskQueueCapacity > 0);
        Assert.True(SystemDefaults.SpoolQueueCapacity > 0);
        Assert.True(SystemDefaults.MesOutboxQueueCapacity > 0);
        Assert.True(SystemDefaults.RealtimeEventQueueCapacity > 0);
        Assert.True(SystemDefaults.LogQueueCapacity > 0);
        Assert.Equal(6, QueueCapacityKeys.All.Count);
    }

    [Fact]
    public void Guard_rejects_invalid_capacity()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueueCapacityGuard("t", "x", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueueCapacityGuard("t", "x", 10, warnThreshold: 11));
        Assert.Throws<ArgumentException>(() => new QueueCapacityGuard("", "x", 10));
    }

    [Fact]
    public void Saturated_queue_triggers_queue_backlog_alarm_with_reason_and_oldest()
    {
        var saturated = new QueueCapacityGuard("spool", "补传队列", 100);
        saturated.ReportDepth(100);
        saturated.SetBacklogReason("写库持续失败");
        saturated.OnEnqueued(new DateTime(2026, 12, 19, 6, 0, 0), "SN-001");
        var warn = new QueueCapacityGuard("log", "日志队列", 100);
        warn.ReportDepth(85);

        var snapshot = LineAlarmRules.Evaluate(
            collectEnabled: true,
            lastCollectorAt: DateTime.Now,
            mesEnabled: false,
            mesPendingCount: 0,
            mesOldestPendingAt: null,
            ngStreaks: [],
            now: DateTime.Now,
            queueCapacities: [saturated.Snapshot(), warn.Snapshot()]);

        var alarm = Assert.Single(snapshot.Alarms, a => a.Kind == LineAlarmKind.QueueBacklog);
        Assert.Equal("queue:spool", alarm.Key);
        Assert.Contains("补传队列已满", alarm.Message);
        Assert.Contains("写库持续失败", alarm.Message);
        Assert.Contains("SN-001", alarm.Message);
        // 只有饱和的叫人；Warn 档只提示不呼叫。
        Assert.DoesNotContain(snapshot.Alarms, a => a.Key == "queue:log");
    }

    [Fact]
    public void Healthy_queues_produce_no_queue_backlog_alarm()
    {
        var guard = new QueueCapacityGuard("log", "日志队列", 100);
        guard.ReportDepth(10);

        var snapshot = LineAlarmRules.Evaluate(
            collectEnabled: true,
            lastCollectorAt: DateTime.Now,
            mesEnabled: false,
            mesPendingCount: 0,
            mesOldestPendingAt: null,
            ngStreaks: [],
            now: DateTime.Now,
            queueCapacities: [guard.Snapshot()]);

        Assert.DoesNotContain(snapshot.Alarms, a => a.Kind == LineAlarmKind.QueueBacklog);
    }
}
