using System.Threading.Channels;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>队列增强：独立连接、优先级、公平、拒绝、超时、追踪、遥测与批量。</summary>
public class PlcQueueCapabilitiesTests
{
    private static PlcAddress Word(int index)
        => new("D", index, -1, AddressKind.Word, $"D{index}");

    [Fact]
    public async Task Each_connection_gets_its_own_queue()
    {
        await using var set = new PlcQueueSet();
        var first = new InMemoryPlcDriver();
        var second = new InMemoryPlcDriver();

        var q1 = set.GetOrCreate(1, first);
        var q2 = set.GetOrCreate(2, second);
        var again = set.GetOrCreate(1, first);

        Assert.NotSame(q1, q2);
        Assert.Same(q1, again);
        Assert.Equal(2, set.Count);
        Assert.Equal(new[] { 1, 2 }, set.ConnectionIds.OrderBy(x => x));
        Assert.True(set.TryGet(1, out var found));
        Assert.Same(q1, found);
    }

    [Fact]
    public async Task High_priority_is_served_before_normal()
    {
        var driver = new GateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions());

        var low = queue.ReadWordsAsync(Word(1), 1, PlcQueuePriority.Low);
        await driver.WaitForEntryAsync();
        var normal = queue.ReadWordsAsync(Word(2), 1, PlcQueuePriority.Normal);
        var high = queue.ReadWordsAsync(Word(3), 1, PlcQueuePriority.High);
        driver.Open();

        await Task.WhenAll(low, normal, high);
        Assert.Equal(new[] { 1, 3, 2 }, driver.ReadOffsets);
    }

    [Fact]
    public async Task Fair_quota_prevents_high_priority_starvation()
    {
        var driver = new GateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            HighPriorityQuota = 2,
            NormalPriorityQuota = 1,
            LowPriorityQuota = 1
        });

        var first = queue.ReadWordsAsync(Word(1), 1, PlcQueuePriority.High);
        await driver.WaitForEntryAsync();
        var second = queue.ReadWordsAsync(Word(2), 1, PlcQueuePriority.High);
        var third = queue.ReadWordsAsync(Word(3), 1, PlcQueuePriority.High);
        var low = queue.ReadWordsAsync(Word(4), 1, PlcQueuePriority.Low);
        driver.Open();

        await Task.WhenAll(first, second, third, low);
        // 高优先级配额 2 用完后必须让低优先级先过，再回高优先级。
        Assert.Equal(new[] { 1, 2, 4, 3 }, driver.ReadOffsets);
    }

    [Fact]
    public async Task Full_queue_is_rejected_instead_of_blocking()
    {
        var driver = new GateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            MaxQueueLength = 1,
            RejectWhenFull = true
        });

        var first = queue.ReadWordsAsync(Word(1), 1);
        await driver.WaitForEntryAsync();
        var second = queue.ReadWordsAsync(Word(2), 1);

        await Assert.ThrowsAsync<PlcQueueFullException>(() => queue.ReadWordsAsync(Word(3), 1));

        driver.Open();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Request_timeout_carries_trace_id()
    {
        var driver = new GateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            DefaultTimeout = TimeSpan.FromMilliseconds(150)
        });

        var ex = await Assert.ThrowsAsync<PlcQueueTimeoutException>(
            () => queue.ReadWordsAsync(Word(1), 1, PlcQueuePriority.Normal, traceId: "TRACE-TIMEOUT"));

        Assert.Equal("TRACE-TIMEOUT", ex.TraceId);
        Assert.Contains("TRACE-TIMEOUT", ex.Message);
    }

    [Fact]
    public async Task Cancellation_still_works_with_priority_overload()
    {
        await using var queue = new PlcRequestQueue(new InMemoryPlcDriver());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => queue.ReadWordsAsync(Word(1), 1, PlcQueuePriority.High, cts.Token));
    }

    [Fact]
    public async Task Trace_id_and_timings_are_recorded_per_request()
    {
        await using var queue = new PlcRequestQueue(new InMemoryPlcDriver());

        await queue.WriteWordsAsync(Word(1), [7], PlcQueuePriority.High, traceId: "TRACE-WRITE");
        var words = await queue.ReadWordsAsync(Word(1), 1, PlcQueuePriority.Normal, traceId: "TRACE-READ");

        Assert.Equal((ushort)7, words[0]);
        var recent = queue.Telemetry.Recent();
        Assert.Contains(recent, entry => entry.TraceId == "TRACE-WRITE" && entry.Op == "write");
        Assert.Contains(recent, entry => entry.TraceId == "TRACE-READ" && entry.Op == "read");
        Assert.All(recent, entry =>
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.RequestId));
            Assert.True(entry.QueueMs >= 0);
            Assert.True(entry.IoMs >= 0);
            Assert.True(entry.Ok);
        });

        var stats = queue.Telemetry.Stats();
        Assert.Equal(2, stats.Total);
        Assert.Equal(0, stats.Failures);
        Assert.Equal(1, stats.ByPriority[PlcQueuePriority.High]);
        Assert.True(stats.AvgIoMs >= 0);
    }

    [Fact]
    public async Task Single_enqueue_batch_reads_multiple_addresses()
    {
        var driver = new InMemoryPlcDriver();
        driver.SetWord("D10", 11);
        driver.SetWord("D20", 22);
        await using var queue = new PlcRequestQueue(driver);

        var result = await queue.ReadWordsBatchAsync(
        [
            new PlcBatchReadRequest(Word(10), 1),
            new PlcBatchReadRequest(Word(20), 1)
        ]);

        Assert.Equal((ushort)11, result[0][0]);
        Assert.Equal((ushort)22, result[1][0]);
        Assert.Equal(2, queue.Traffic.Snapshot().TotalCount);
    }

    [Fact]
    public async Task Dispose_releases_requests_waiting_for_capacity()
    {
        var driver = new GateDriver();
        var queue = new PlcRequestQueue(driver, new PlcQueueOptions { MaxQueueLength = 4 });
        var calls = Enumerable.Range(0, 20).Select(_ => queue.ReadWordsAsync(Word(1), 1)).ToArray();
        await driver.WaitForEntryAsync();

        await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        foreach (var call in calls)
        {
            var failure = await Record.ExceptionAsync(() => call.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(failure is OperationCanceledException or ChannelClosedException,
                $"关闭后所有调用方都要有结局，实际：{failure}");
        }
    }

    [Fact]
    public async Task Capacity_one_cancel_waiter_then_release_leaves_no_pending_for_both_modes()
    {
        foreach (var rejectWhenFull in new[] { false, true })
        {
            var driver = new GateDriver();
            var queue = new PlcRequestQueue(driver, new PlcQueueOptions
            {
                ConnectionId = 7,
                MaxQueueLength = 1,
                RejectWhenFull = rejectWhenFull
            });
            try
            {
                var first = queue.ReadWordsAsync(Word(1), 1);
                await driver.WaitForEntryAsync();

                var second = queue.ReadWordsAsync(Word(2), 1);
                await WaitUntilAsync(() => queue.PendingCount == 1);

                using var cts = new CancellationTokenSource();
                var third = queue.ReadWordsAsync(Word(3), 1, PlcQueuePriority.Normal, cancellationToken: cts.Token);
                if (rejectWhenFull)
                {
                    await Assert.ThrowsAsync<PlcQueueFullException>(() => third);
                    Assert.Equal(1, queue.PendingCount);
                }
                else
                {
                    await WaitUntilAsync(() => queue.PendingCount == 2);
                    await cts.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
                    // 等待入队被取消后只回退第三条，第二条仍在队列里。
                    Assert.Equal(1, queue.PendingCount);
                }

                driver.Open();
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
                await WaitUntilAsync(() => queue.PendingCount == 0);
                Assert.Equal(0, queue.PendingCount);

                await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(0, queue.PendingCount);
            }
            finally
            {
                await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    [Fact]
    public async Task Concurrent_writers_under_capacity_one_settle_and_zero_pending_for_both_modes()
    {
        foreach (var rejectWhenFull in new[] { false, true })
        {
            var driver = new GateDriver();
            var queue = new PlcRequestQueue(driver, new PlcQueueOptions
            {
                ConnectionId = 9,
                MaxQueueLength = 1,
                RejectWhenFull = rejectWhenFull
            });
            try
            {
                var first = queue.ReadWordsAsync(Word(1), 1);
                await driver.WaitForEntryAsync();

                var tasks = new List<Task>();
                var cts = new CancellationTokenSource();
                for (var i = 0; i < 40; i++)
                {
                    var index = i + 2;
                    if (i % 5 == 0)
                    {
                        tasks.Add(queue.ReadWordsAsync(Word(index), 1, PlcQueuePriority.Normal, cancellationToken: cts.Token));
                    }
                    else
                    {
                        tasks.Add(queue.ReadWordsAsync(Word(index), 1));
                    }
                }

                await Task.Delay(80);
                await cts.CancelAsync();
                driver.Open();

                var outcomes = await Task.WhenAll(tasks.Select(async task =>
                {
                    try
                    {
                        await task.WaitAsync(TimeSpan.FromSeconds(5));
                        return "ok";
                    }
                    catch (OperationCanceledException)
                    {
                        return "canceled";
                    }
                    catch (PlcQueueFullException)
                    {
                        return "rejected";
                    }
                }));
                await first.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.All(outcomes, outcome => Assert.Contains(outcome, new[] { "ok", "canceled", "rejected" }));
                await WaitUntilAsync(() => queue.PendingCount == 0);
                Assert.Equal(0, queue.PendingCount);
                Assert.Equal(0, queue.Capacity.CurrentDepth);

                await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                await queue.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            }
        }
    }

    [Fact]
    public async Task Capacity_wait_and_io_share_the_same_timeout_budget()
    {
        var driver = new GateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            MaxQueueLength = 1,
            DefaultTimeout = TimeSpan.FromMilliseconds(200)
        });

        var first = queue.ReadWordsAsync(
            Word(1), 1, PlcQueuePriority.Normal, timeout: Timeout.InfiniteTimeSpan);
        await driver.WaitForEntryAsync();
        var second = queue.ReadWordsAsync(
            Word(2), 1, PlcQueuePriority.Normal, timeout: Timeout.InfiniteTimeSpan);
        await WaitUntilAsync(() => queue.PendingCount == 1);

        var third = queue.ReadWordsAsync(Word(3), 1, PlcQueuePriority.Normal, traceId: "TRACE-CAPACITY");
        var ex = await Assert.ThrowsAsync<PlcQueueTimeoutException>(() => third);
        Assert.Equal("TRACE-CAPACITY", ex.TraceId);
        Assert.Equal(1, queue.PendingCount);

        driver.Open();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => queue.PendingCount == 0);
        Assert.Equal(0, queue.PendingCount);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("等待条件超时");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>异步门控驱动：每次读都等门，且响应取消，不占用线程池线程。</summary>
    private sealed class GateDriver : IPlcDriver
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<int> ReadOffsets { get; } = [];

        public PlcBrand Brand => PlcBrand.Simulator;

        public PlcCapabilities Capabilities => PlcCapabilities.Simulator;

        public bool IsConnected => true;

        public Task WaitForEntryAsync() => _entered.Task;

        public void Open() => _gate.TrySetResult();

        public bool TryParseAddress(string text, out PlcAddress address)
            => new SimulatorAddressParser().TryParse(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            lock (ReadOffsets)
            {
                ReadOffsets.Add(start.Offset);
            }

            _entered.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ushort[wordCount];
        }

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Open();
            return ValueTask.CompletedTask;
        }
    }
}
