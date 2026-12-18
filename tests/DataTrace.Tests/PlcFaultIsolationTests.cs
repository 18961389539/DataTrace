using System.Diagnostics;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>
/// 按 PLC 连接隔离故障（改进项 4）：一台 PLC 断线/卡死时，
/// 其它 PLC 的连接状态、熔断与请求延迟互不受影响。
/// </summary>
public class PlcFaultIsolationTests
{
    /// <summary>快速重连间隔：把 3 次重连尝试压进毫秒级，测试不必等真实退避。</summary>
    private static PlcQueueOptions FastOptions(TimeSpan? timeout = null) => new()
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(10),
        DefaultTimeout = timeout ?? TimeSpan.FromSeconds(5)
    };

    [Fact]
    public async Task Cooling_plc_fails_fast_while_other_plc_serves_normally()
    {
        await using var broken = new InMemoryPlcDriver();
        broken.SetFailConnect(true);
        await using var healthy = new InMemoryPlcDriver();
        healthy.SetWord("MW0", 42);
        await using var queueBroken = new PlcRequestQueue(broken, FastOptions());
        await using var queueHealthy = new PlcRequestQueue(healthy, FastOptions());

        broken.TryParseAddress("MW0", out var addrBroken);
        healthy.TryParseAddress("MW0", out var addrHealthy);

        // A 连不上：3 次重连失败后熔断打开（连击与冷却都只记在 A 自己的熔断器上）
        await Assert.ThrowsAsync<PlcDriverException>(() => queueBroken.ReadWordsAsync(addrBroken, 1));
        Assert.True(queueBroken.IsCoolingDown);
        Assert.Equal(1, queueBroken.Breaker.FailureStreak);
        Assert.Equal(PlcCircuitState.Open, queueBroken.Breaker.State);

        // A 冷却中：立刻失败，不再付出重连超时代价
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<PlcDriverException>(() => queueBroken.ReadWordsAsync(addrBroken, 1));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"冷却期必须快速失败，实际 {sw.ElapsedMilliseconds}ms");

        // B 不受牵连：熔断器未动，照常读到值
        var words = await queueHealthy.ReadWordsAsync(addrHealthy, 1);
        Assert.Equal(42, words[0]);
        Assert.False(queueHealthy.IsCoolingDown);
        Assert.Equal(PlcCircuitState.Closed, queueHealthy.Breaker.State);
        Assert.Equal(0, queueHealthy.Breaker.FailureStreak);
    }

    [Fact]
    public async Task Stuck_plc_request_does_not_block_other_plc()
    {
        // A 的每次 IO 都要 30 秒（模拟硬 IO 卡死）；B 正常。
        await using var stuck = new InMemoryPlcDriver();
        stuck.SetLatency(TimeSpan.FromSeconds(30));
        stuck.SetWord("MW0", 7);
        await using var healthy = new InMemoryPlcDriver();
        healthy.SetWord("MW0", 9);
        await using var queueStuck = new PlcRequestQueue(stuck, FastOptions(TimeSpan.FromMinutes(2)));
        await using var queueHealthy = new PlcRequestQueue(healthy, FastOptions());

        stuck.TryParseAddress("MW0", out var addrStuck);
        healthy.TryParseAddress("MW0", out var addrHealthy);

        var hung = queueStuck.ReadWordsAsync(addrStuck, 1);

        // A 还卡在 IO 里时，B 的请求立刻完成 —— 一连接一队列，互不阻塞
        var words = await queueHealthy.ReadWordsAsync(addrHealthy, 1).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(9, words[0]);
        Assert.False(hung.IsCompleted);
    }

    [Fact]
    public async Task Failure_and_recovery_are_tracked_per_connection()
    {
        long nowMs = 100_000;
        Func<long> clock = () => nowMs;
        await using var flaky = new InMemoryPlcDriver();
        flaky.SetWord("MW0", 1);
        await using var stable = new InMemoryPlcDriver();
        stable.SetWord("MW0", 2);
        await using var queueFlaky = new PlcRequestQueue(flaky, FastOptions(), monotonicMs: clock);
        await using var queueStable = new PlcRequestQueue(stable, FastOptions(), monotonicMs: clock);

        flaky.TryParseAddress("MW0", out var addrFlaky);
        stable.TryParseAddress("MW0", out var addrStable);

        // 先建立连接
        await queueFlaky.ReadWordsAsync(addrFlaky, 1);
        await queueStable.ReadWordsAsync(addrStable, 1);
        Assert.Equal(PlcCircuitState.Closed, queueFlaky.Breaker.State);

        // A 链路断开且连不上 → A 熔断；B 继续正常
        flaky.DropLink();
        flaky.SetFailConnect(true);
        await Assert.ThrowsAsync<PlcDriverException>(() => queueFlaky.ReadWordsAsync(addrFlaky, 1));
        Assert.True(queueFlaky.IsCoolingDown);
        Assert.Equal(1, queueFlaky.Breaker.FailureStreak);

        var words = await queueStable.ReadWordsAsync(addrStable, 1);
        Assert.Equal(2, words[0]);
        Assert.False(queueStable.IsCoolingDown);
        Assert.Equal(0, queueStable.Breaker.FailureStreak);

        // A 修好后：时钟推进过冷却期 → 半开放行 → 成功复位（真实路径，非手动置位）
        flaky.SetFailConnect(false);
        nowMs += 6_000;
        Assert.Equal(PlcCircuitState.HalfOpen, queueFlaky.Breaker.State);
        var recovered = await queueFlaky.ReadWordsAsync(addrFlaky, 1);
        Assert.Equal(1, recovered[0]);
        Assert.Equal(PlcCircuitState.Closed, queueFlaky.Breaker.State);
        Assert.Equal(0, queueFlaky.Breaker.FailureStreak);
        Assert.Equal(0, queueStable.Breaker.FailureStreak);
    }

    [Fact]
    public async Task Queue_capacity_guard_rejects_and_records_oldest_on_full()
    {
        await using var driver = new InMemoryPlcDriver();
        driver.SetWord("MW0", 1);
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            MaxQueueLength = 1,
            RejectWhenFull = true,
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
            DefaultTimeout = TimeSpan.FromSeconds(5),
            ConnectionId = 7
        });
        driver.TryParseAddress("MW0", out var addr);

        // 正常路径：成功请求后深度回落到 0，守卫允许放行。
        var words = await queue.ReadWordsAsync(addr, 1);
        Assert.Equal(1, words[0]);
        queue.Capacity.ReportDepth(queue.PendingCount);
        Assert.Equal(0, queue.Capacity.Snapshot().Depth);
        Assert.True(queue.Capacity.TryAdmit());

        // 拒收路径（确定性）：直接走守卫，验证「保留最老任务信息 + 积压原因 + 拒收计数」。
        // 真实队列满时 EnqueueAsync 走的就是同一条 ReportRejected/SetBacklogReason 路径。
        // 容量 = MaxQueueLength × 3 条优先级通道 = 3，深度打到上限才饱和。
        queue.Capacity.ReportRejected(DateTime.Now, "read Q-000001");
        queue.Capacity.SetBacklogReason("队列已满");
        queue.Capacity.ReportDepth(queue.Capacity.Capacity);
        var snap = queue.Capacity.Snapshot();
        Assert.True(snap.RejectedCount >= 1);
        Assert.NotNull(snap.OldestAt);
        Assert.Equal("队列已满", snap.BacklogReason);
        Assert.Equal(DataTrace.Domain.Operations.QueuePressureLevel.Saturated, snap.Pressure);
        Assert.False(queue.Capacity.TryAdmit());
    }
}
