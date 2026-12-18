using DataTrace.Plc.Queue;

namespace DataTrace.Tests;

/// <summary>
/// 每 PLC 独立熔断器（改进项 4）：连击退避 5s→10s→20s→40s→60s 封顶、半开试探、成功复位，
/// 以及不同连接的熔断器互不影响。
/// </summary>
public class PlcCircuitBreakerTests
{
    [Fact]
    public void Failure_streak_backs_off_exponentially_and_caps_at_60s()
    {
        long now = 1_000;
        var breaker = new PlcCircuitBreaker(() => now);
        Assert.Equal(PlcCircuitState.Closed, breaker.State);

        // 第 1 次失败：冷却 5 秒
        breaker.RecordFailure();
        Assert.Equal(1, breaker.FailureStreak);
        Assert.True(breaker.IsCoolingDown);
        Assert.Equal(PlcCircuitState.Open, breaker.State);
        Assert.Equal(5_000, breaker.CooldownRemainingMs);

        // 第 2 次：10 秒
        now += 5_000;
        breaker.RecordFailure();
        Assert.Equal(2, breaker.FailureStreak);
        Assert.Equal(10_000, breaker.CooldownRemainingMs);

        // 第 3 次：20 秒
        now += 10_000;
        breaker.RecordFailure();
        Assert.Equal(20_000, breaker.CooldownRemainingMs);

        // 第 4 次：40 秒
        now += 20_000;
        breaker.RecordFailure();
        Assert.Equal(40_000, breaker.CooldownRemainingMs);

        // 第 5 次起封顶 60 秒
        now += 40_000;
        breaker.RecordFailure();
        Assert.Equal(5, breaker.FailureStreak);
        Assert.Equal(60_000, breaker.CooldownRemainingMs);
        now += 60_000;
        breaker.RecordFailure();
        Assert.Equal(6, breaker.FailureStreak);
        Assert.Equal(60_000, breaker.CooldownRemainingMs);
    }

    [Fact]
    public void Cooldown_expiry_moves_to_half_open_then_success_closes()
    {
        long now = 0;
        var breaker = new PlcCircuitBreaker(() => now);

        breaker.RecordFailure();
        Assert.Equal(PlcCircuitState.Open, breaker.State);

        // 冷却未到：仍算 Open
        now += 4_999;
        Assert.Equal(PlcCircuitState.Open, breaker.State);
        Assert.True(breaker.IsCoolingDown);

        // 冷却到期：半开放行一次试探
        now += 1;
        Assert.Equal(PlcCircuitState.HalfOpen, breaker.State);
        Assert.False(breaker.IsCoolingDown);

        // 试探成功：关闭复位
        breaker.RecordSuccess();
        Assert.Equal(PlcCircuitState.Closed, breaker.State);
        Assert.Equal(0, breaker.FailureStreak);
        Assert.Equal(0, breaker.CooldownRemainingMs);
    }

    [Fact]
    public void Half_open_trial_failure_reopens_with_longer_cooldown()
    {
        long now = 0;
        var breaker = new PlcCircuitBreaker(() => now);
        breaker.RecordFailure();
        now += 5_000;
        Assert.Equal(PlcCircuitState.HalfOpen, breaker.State);

        breaker.RecordFailure();
        Assert.Equal(PlcCircuitState.Open, breaker.State);
        Assert.Equal(2, breaker.FailureStreak);
        Assert.Equal(10_000, breaker.CooldownRemainingMs);
    }

    [Fact]
    public void Each_connection_has_its_own_breaker_state()
    {
        long now = 0;
        var breakerA = new PlcCircuitBreaker(() => now);
        var breakerB = new PlcCircuitBreaker(() => now);

        // A 连续失败三次
        breakerA.RecordFailure();
        now += 5_000;
        breakerA.RecordFailure();
        now += 10_000;
        breakerA.RecordFailure();

        // B 一次都没动过：不受 A 的连击牵连
        Assert.Equal(3, breakerA.FailureStreak);
        Assert.True(breakerA.IsCoolingDown);
        Assert.Equal(0, breakerB.FailureStreak);
        Assert.Equal(PlcCircuitState.Closed, breakerB.State);
        Assert.False(breakerB.IsCoolingDown);

        // B 失败不影响 A 的冷却进度
        var aRemaining = breakerA.CooldownRemainingMs;
        breakerB.RecordFailure();
        Assert.Equal(aRemaining, breakerA.CooldownRemainingMs);
        Assert.Equal(1, breakerB.FailureStreak);
    }
}
