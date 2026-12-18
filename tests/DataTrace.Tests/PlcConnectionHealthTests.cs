using DataTrace.Application.Realtime;
using DataTrace.Collector;

namespace DataTrace.Tests;

/// <summary>
/// 每 PLC 独立连接健康档案（改进项 4）：状态机独立推进、熔断连击镜像、
/// 故障影响范围（共用连接的工站）按拓扑挂载且不随故障抖动。
/// </summary>
public class PlcConnectionHealthTests
{
    [Fact]
    public void Success_and_failure_advance_state_per_connection_independently()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0);
        var registry = new PlcConnectionHealthRegistry(() => now);

        registry.ReportSuccess(1, "PLC-A");
        registry.ReportSuccess(2, "PLC-B");

        // A 失败进冷却（熔断器读数 2，冷却截止在未来）
        var a = registry.ReportFailure(1, "PLC-A", "连接超时", failureStreak: 2, cooldownUntil: now.AddSeconds(10));
        Assert.Equal(PlcConnectionState.CoolingDown, a.State);
        Assert.Equal(2, a.FailureStreak);
        Assert.Equal(now.AddSeconds(10), a.CooldownUntil);

        // B 的档案不受牵连
        var b = registry.Get(2)!;
        Assert.Equal(PlcConnectionState.Connected, b.State);
        Assert.Equal(0, b.FailureStreak);
        Assert.Null(b.LastError);
    }

    [Fact]
    public void Failure_without_cooldown_maps_to_disconnected()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0);
        var registry = new PlcConnectionHealthRegistry(() => now);

        var health = registry.ReportFailure(1, "PLC-A", "创建失败", failureStreak: 1, cooldownUntil: null);
        Assert.Equal(PlcConnectionState.Disconnected, health.State);
        Assert.Null(health.CooldownUntil);
        Assert.Equal("创建失败", health.LastError);
    }

    [Fact]
    public void LastChangedAt_only_moves_on_state_transitions()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0);
        var registry = new PlcConnectionHealthRegistry(() => now);

        var first = registry.ReportSuccess(1, "PLC-A");
        var changedAt = first.LastChangedAt;
        Assert.Equal(now, changedAt);

        // 连续成功：状态没变，时间戳不动
        now = now.AddSeconds(30);
        var second = registry.ReportSuccess(1, "PLC-A");
        Assert.Equal(changedAt, second.LastChangedAt);
        Assert.Equal(now, second.LastOkAt); // 最近成功时刻照常推进

        // 状态跳变才盖新时间戳
        now = now.AddSeconds(30);
        var third = registry.ReportFailure(1, "PLC-A", "断线", failureStreak: 1, cooldownUntil: now.AddSeconds(5));
        Assert.Equal(now, third.LastChangedAt);
    }

    [Fact]
    public void Affected_stations_follow_topology_not_fault_state()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0);
        var registry = new PlcConnectionHealthRegistry(() => now);

        registry.ReportSuccess(1, "PLC-A");
        var health = registry.SetAffectedStations(1, ["ST-01", "ST-02", "ST-03"]);

        // 故障发生：影响范围不变
        health = registry.ReportFailure(1, "PLC-A", "断线", failureStreak: 1, cooldownUntil: now.AddSeconds(5));
        Assert.Equal(new[] { "ST-01", "ST-02", "ST-03" }, health.AffectedStations);

        // 映射进状态 DTO 供页面展示
        var status = registry.ToStatus(health);
        Assert.Equal(PlcConnectionState.CoolingDown, status.State);
        Assert.Equal(new[] { "ST-01", "ST-02", "ST-03" }, status.AffectedStations);
        Assert.False(status.Connected);
        Assert.Equal("断线", status.LastError);
    }

    [Fact]
    public void Cooling_skip_report_keeps_streak_and_cooldown_from_breaker()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0);
        var registry = new PlcConnectionHealthRegistry(() => now);

        var health = registry.ReportCoolingDown(5, "PLC-E", failureStreak: 4, cooldownUntil: now.AddSeconds(40));
        Assert.Equal(PlcConnectionState.CoolingDown, health.State);
        Assert.Equal(4, health.FailureStreak);
        Assert.Equal(now.AddSeconds(40), health.CooldownUntil);
    }

    [Fact]
    public void Remove_forgets_only_the_target_connection()
    {
        var registry = new PlcConnectionHealthRegistry();
        registry.ReportSuccess(1, "PLC-A");
        registry.ReportSuccess(2, "PLC-B");

        Assert.True(registry.Remove(1));
        Assert.Null(registry.Get(1));
        Assert.NotNull(registry.Get(2));
    }
}
