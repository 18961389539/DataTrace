using System.Diagnostics;
using System.Threading.Channels;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Operations;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;

namespace DataTrace.Plc.Queue;

/// <summary>单次入队批量读取里的一个地址条目。</summary>
public sealed record PlcBatchReadRequest(PlcAddress Address, int WordCount);

/// <summary>
/// 单连接串行请求队列，避免 IoTClient 并发串包。
/// </summary>
/// <remarks>
/// 断线时这里会熔断：连续失败后进入一段冷却期，期间不再尝试重连而是立刻失败，
/// 并给上层一个 <see cref="IsCoolingDown"/> 用来跳过本轮扫描。
/// 实例与 PLC 连接一一对应；不同连接请各自创建实例，或用 <see cref="PlcQueueSet"/> 管理。
/// </remarks>
public sealed class PlcRequestQueue : IAsyncDisposable
{
    private const int LevelCount = 3;

    private readonly IPlcDriver _driver;
    private readonly PlcQueueOptions _options;
    private readonly Channel<WorkItem>[] _queues;
    private readonly int[] _quota = new int[LevelCount];
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly TimeSpan _reconnectDelay;
    private readonly bool _ownsDriver;
    private readonly Func<long> _monotonicMs;
    private readonly SemaphoreSlim _workSignal = new(0);
    private readonly TaskCompletionSource _enqueuesDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _disposeDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _requestSeq;
    private int _pending;
    private int _activeEnqueues;
    private int _disposeStarted;
    private volatile bool _disposed;
    private bool _linkUp;
    private bool _everConnected;

    /// <param name="monotonicMs">
    /// 单调毫秒时钟，默认取 <see cref="Environment.TickCount64"/>。
    /// 抽成可注入的时钟是为了让"冷却期是否还在"能被确定性地断言。
    /// </param>
    public PlcRequestQueue(IPlcDriver driver, bool ownsDriver = false, Func<long>? monotonicMs = null)
        : this(driver, new PlcQueueOptions(), ownsDriver, monotonicMs)
    {
    }

    public PlcRequestQueue(
        IPlcDriver driver,
        PlcQueueOptions options,
        bool ownsDriver = false,
        Func<long>? monotonicMs = null)
    {
        _driver = driver;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _ownsDriver = ownsDriver;
        _monotonicMs = monotonicMs ?? (static () => Environment.TickCount64);
        _reconnectDelay = options.ReconnectDelay;
        Breaker = new PlcCircuitBreaker(_monotonicMs);
        Telemetry = new PlcQueueTelemetryLog(_options.TelemetryCapacity);

        _queues = Enumerable.Range(0, LevelCount)
            .Select(_ => Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(_options.MaxQueueLength)
            {
                SingleReader = true,
                SingleWriter = false,
                // 两种模式都不能用 DropWrite：DropWrite 的 TryWrite 仍返回 true，调用方会以为已入队，
                // 实际请求被静默丢弃并永久悬挂。立即拒绝模式由 TryWrite 的 false 明确判定。
                FullMode = BoundedChannelFullMode.Wait
            }))
            .ToArray();
        // 容量守卫（改进项 5）：三条优先级通道共用一份预算，深度取待处理总数，
        // 上限取「每通道上限 × 通道数」—— 单通道满即拒收，总上限只是三者之和的物理边界。
        Capacity = new QueueCapacityGuard(
            QueueCapacityKeys.PlcRead + ":" + _options.ConnectionId,
            $"PLC 读取队列 #{_options.ConnectionId}",
            (long)_options.MaxQueueLength * LevelCount);
        ResetQuota();
        _loop = Task.Run(ProcessLoopAsync);
    }

    /// <summary>本连接的容量守卫：深度/最老任务/积压原因/拒收数与报警页同源。</summary>
    public QueueCapacityGuard Capacity { get; }

    public IPlcDriver Driver => _driver;

    public PlcQueueOptions Options => _options;

    /// <summary>当前尚未完成的请求数，用于诊断队列是否积压。</summary>
    public int PendingCount => Interlocked.CompareExchange(ref _pending, 0, 0);

    /// <summary>指定优先级通道的实际待处理深度。</summary>
    public int QueueDepth(PlcQueuePriority priority) => _queues[(int)priority].Reader.Count;

    /// <summary>请求级遥测：排队、IO、成功与否都能按追踪 ID 查到。</summary>
    public PlcQueueTelemetryLog Telemetry { get; }

    /// <summary>本连接专属熔断器：失败连击、冷却退避与半开试探都只属于这一条连接。</summary>
    public PlcCircuitBreaker Breaker { get; }

    /// <summary>是否处于断线冷却期：此时请求会立刻失败，上层可据此跳过本轮扫描。</summary>
    public bool IsCoolingDown => Breaker.IsCoolingDown;

    /// <summary>本连接的请求流水，挂在这里就能看全 —— 触发、读取、回写、心跳一条不漏。</summary>
    public PlcTrafficLog Traffic { get; } = new();

    public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        => ReadWordsAsync(start, wordCount, PlcQueuePriority.Normal, cancellationToken);

    public Task<ushort[]> ReadWordsAsync(
        PlcAddress start,
        int wordCount,
        PlcQueuePriority priority,
        CancellationToken cancellationToken = default,
        string? traceId = null,
        TimeSpan? timeout = null)
    {
        var address = Describe(start);
        return EnqueueAsync<ushort[]>(async ct =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                var words = await _driver.ReadWordsAsync(start, wordCount, ct).ConfigureAwait(false);
                Traffic.Record(new PlcExchange(
                    DateTime.Now, PlcExchangeKind.Read, address, wordCount,
                    sw.ElapsedMilliseconds, true, null, PlcTrafficLog.Trim(words)));
                return words;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Traffic.Record(new PlcExchange(
                    DateTime.Now, PlcExchangeKind.Read, address, wordCount,
                    sw.ElapsedMilliseconds, false, ex.Message, [])
                {
                    TimedOut = IsTimeout(ex)
                });
                throw;
            }
        }, PlcMetrics.OpRead, priority, timeout, traceId, cancellationToken);
    }

    public Task<bool> ReadBitAsync(
        PlcAddress start,
        PlcQueuePriority priority = PlcQueuePriority.Normal,
        CancellationToken cancellationToken = default,
        string? traceId = null,
        TimeSpan? timeout = null)
    {
        var address = Describe(start);
        return EnqueueAsync<bool>(async ct =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                var bit = await _driver.ReadBitAsync(start, ct).ConfigureAwait(false);
                Traffic.Record(new PlcExchange(
                    DateTime.Now, PlcExchangeKind.Read, address, 1,
                    sw.ElapsedMilliseconds, true, null, [bit ? (ushort)1 : (ushort)0]));
                return bit;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Traffic.Record(new PlcExchange(
                    DateTime.Now, PlcExchangeKind.Read, address, 1,
                    sw.ElapsedMilliseconds, false, ex.Message, [])
                {
                    TimedOut = IsTimeout(ex)
                });
                throw;
            }
        }, PlcMetrics.OpRead, priority, timeout, traceId, cancellationToken);
    }

    public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        => WriteWordsAsync(start, words, PlcQueuePriority.Normal, cancellationToken);

    public Task WriteWordsAsync(
        PlcAddress start,
        ushort[] words,
        PlcQueuePriority priority,
        CancellationToken cancellationToken = default,
        string? traceId = null,
        TimeSpan? timeout = null)
    {
        var address = Describe(start);
        return EnqueueAsync<ushort[]>(async ct =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                await _driver.WriteWordsAsync(start, words, ct).ConfigureAwait(false);
                Traffic.Record(new PlcExchange(
                    DateTime.Now, PlcExchangeKind.Write, address, words.Length,
                    sw.ElapsedMilliseconds, true, null, PlcTrafficLog.Trim(words)));
                return Array.Empty<ushort>();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Traffic.Record(new PlcExchange(
                    DateTime.Now, PlcExchangeKind.Write, address, words.Length,
                    sw.ElapsedMilliseconds, false, ex.Message, PlcTrafficLog.Trim(words))
                {
                    TimedOut = IsTimeout(ex)
                });
                throw;
            }
        }, PlcMetrics.OpWrite, priority, timeout, traceId, cancellationToken);
    }

    /// <summary>
    /// 单次入队批量读取：队列只占一个工作项，内部按驱动串行读取各地址，逐条进 Traffic。
    /// </summary>
    public Task<ushort[][]> ReadWordsBatchAsync(
        IReadOnlyList<PlcBatchReadRequest> items,
        CancellationToken cancellationToken = default)
        => ReadWordsBatchAsync(items, PlcQueuePriority.Normal, cancellationToken);

    public Task<ushort[][]> ReadWordsBatchAsync(
        IReadOnlyList<PlcBatchReadRequest> items,
        PlcQueuePriority priority,
        CancellationToken cancellationToken = default,
        string? traceId = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        return EnqueueAsync<ushort[][]>(async ct =>
        {
            await EnsureConnectedAsync(ct).ConfigureAwait(false);
            var result = new ushort[items.Count][];
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var sw = Stopwatch.StartNew();
                try
                {
                    var words = await _driver.ReadWordsAsync(item.Address, item.WordCount, ct).ConfigureAwait(false);
                    result[i] = words;
                    Traffic.Record(new PlcExchange(
                        DateTime.Now, PlcExchangeKind.Read, Describe(item.Address), item.WordCount,
                        sw.ElapsedMilliseconds, true, null, PlcTrafficLog.Trim(words)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Traffic.Record(new PlcExchange(
                        DateTime.Now, PlcExchangeKind.Read, Describe(item.Address), item.WordCount,
                        sw.ElapsedMilliseconds, false, ex.Message, [])
                    {
                        TimedOut = IsTimeout(ex)
                    });
                    throw;
                }
            }

            return result;
        }, PlcMetrics.OpRead, priority, timeout, traceId, cancellationToken);
    }

    /// <summary>给人看的地址文本：优先用配置里写的原样，其次按"区名+偏移"拼。</summary>
    private static string Describe(PlcAddress address)
        => string.IsNullOrWhiteSpace(address.Original) ? $"{address.Area}{address.Offset}" : address.Original;

    private async Task<T> EnqueueAsync<T>(
        Func<CancellationToken, Task<object?>> execute,
        string op,
        PlcQueuePriority priority,
        TimeSpan? timeout,
        string? traceId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _activeEnqueues);
        try
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(PlcRequestQueue));
            }

            var requestId = $"Q-{Interlocked.Increment(ref _requestSeq):D6}";
            var effectiveTrace = string.IsNullOrWhiteSpace(traceId) ? requestId : traceId;
            var effectiveTimeout = timeout ?? _options.EffectiveTimeout;
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var work = new WorkItem(
                execute, tcs, cancellationToken, op, _monotonicMs(),
                priority, effectiveTimeout, requestId, effectiveTrace);

            var channel = _queues[(int)priority];
            // 背压闸门（改进项 5）：RejectWhenFull 时饱和即暂停接收新任务；
            // Wait 模式仍由 WriteAsync 阻塞生产方（原有背压语义），只上报压力不抛。
            if (_options.RejectWhenFull && !Capacity.TryAdmit())
            {
                Capacity.ReportRejected(DateTime.Now, $"{op} {priority}");
                Capacity.SetBacklogReason("PLC 读取队列饱和，已暂停接收新请求，等待在途请求消费");
                throw new PlcQueueFullException(
                    $"连接 {_options.ConnectionId} 读取队列饱和，暂停接收新请求（在途 {PendingCount}）");
            }

            // 先记数再入队：调度线程可能立即取走工作项，晚记数会让待处理数变成负数。
            IncrementPending();
            Capacity.OnEnqueued(DateTime.Now, $"{op} {requestId}");

            if (_options.RejectWhenFull)
            {
                // 不再预先用 Reader.Count 判满：计数检查与 TryWrite 提交之间存在并发窗口。
                // 通道使用 Wait 满模式，TryWrite 失败就是真的满，立即给调用方明确异常。
                if (!channel.Writer.TryWrite(work))
                {
                    RollbackPending();
                    Capacity.ReportRejected(DateTime.Now, $"{op} {priority}");
                    Capacity.SetBacklogReason($"连接 {_options.ConnectionId} 的 {priority} 队列已满（上限 {_options.MaxQueueLength}）");
                    throw new PlcQueueFullException(
                        $"连接 {_options.ConnectionId} 的 {priority} 队列已满（上限 {_options.MaxQueueLength}）");
                }

                SignalWork();
            }
            else
            {
                try
                {
                    await WriteWithTimeoutAsync(channel.Writer, work, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // 等待入队期间取消、超时或通道关闭：统一回退待处理计数与容量统计。
                    // 成功入队后不再回退，后续只由消费方在取出任务时扣减。
                    RollbackPending();
                    throw;
                }

                SignalWork();
            }

            object? result;
            try
            {
                result = await WaitForCompletionAsync(tcs, work, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Capacity.ReportDepth(PendingCount);
                if (PendingCount == 0)
                {
                    Capacity.ResetOldestIfIdle();
                }
            }

            return (T)result!;
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeEnqueues) == 0)
            {
                _enqueuesDrained.TrySetResult();
            }
        }
    }

    private int IncrementPending()
    {
        var pending = Interlocked.Increment(ref _pending);
        Capacity.ReportDepth(pending);
        return pending;
    }

    private void RollbackPending()
    {
        var pending = Interlocked.Decrement(ref _pending);
        if (pending < 0)
        {
            Interlocked.Exchange(ref _pending, 0);
            pending = 0;
        }

        Capacity.ReportDepth(pending);
        if (pending == 0)
        {
            Capacity.ResetOldestIfIdle();
        }
    }

    private void SignalWork()
    {
        try
        {
            _workSignal.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task WriteWithTimeoutAsync(
        ChannelWriter<WorkItem> writer,
        WorkItem work,
        CancellationToken cancellationToken)
    {
        if (work.Timeout == Timeout.InfiniteTimeSpan)
        {
            await writer.WriteAsync(work, cancellationToken).ConfigureAwait(false);
            return;
        }

        var elapsed = Math.Max(0, _monotonicMs() - work.EnqueuedAtMs);
        var remaining = work.Timeout - TimeSpan.FromMilliseconds(elapsed);
        if (remaining <= TimeSpan.Zero)
        {
            throw new PlcQueueTimeoutException(work.TraceId, work.Timeout);
        }

        using var timeoutCts = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            await writer.WriteAsync(work, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PlcQueueTimeoutException(work.TraceId, work.Timeout);
        }
    }

    private async Task<object?> WaitForCompletionAsync(
        TaskCompletionSource<object?> tcs,
        WorkItem work,
        CancellationToken cancellationToken)
    {
        if (work.Timeout == Timeout.InfiniteTimeSpan)
        {
            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var elapsed = Math.Max(0, _monotonicMs() - work.EnqueuedAtMs);
        var remaining = work.Timeout - TimeSpan.FromMilliseconds(elapsed);
        if (remaining <= TimeSpan.Zero)
        {
            throw new PlcQueueTimeoutException(work.TraceId, work.Timeout);
        }

        using var timeoutCts = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await tcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PlcQueueTimeoutException(work.TraceId, work.Timeout);
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_driver.IsConnected)
        {
            _linkUp = true;
            return;
        }

        if (IsCoolingDown)
        {
            throw new PlcDriverException(
                $"PLC 处于重连冷却期（{Math.Max(1, (int)Math.Ceiling(Breaker.CooldownRemainingMs / 1000.0))} 秒后重试）");
        }

        if (_linkUp)
        {
            _linkUp = false;
            Traffic.RecordDisconnect();
        }

        Exception? last = null;
        for (var i = 0; i < 3; i++)
        {
            try
            {
                await _driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
                if (_everConnected)
                {
                    Traffic.RecordReconnect();
                }
                else
                {
                    _everConnected = true;
                }

                _linkUp = true;
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(_reconnectDelay, cancellationToken).ConfigureAwait(false);
            }
        }

        Breaker.RecordFailure();
        throw new PlcDriverException("PLC 连接失败", last ?? new InvalidOperationException());
    }

    private static bool IsTimeout(Exception ex)
        => ex is PlcQueueTimeoutException or TimeoutException
           || (!string.IsNullOrWhiteSpace(ex.Message)
               && (ex.Message.Contains("超时", StringComparison.OrdinalIgnoreCase)
                   || ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase)));

    private bool IsDraining => _cts.IsCancellationRequested || _disposed;

    private async Task<bool> WaitForWorkAsync()
    {
        while (true)
        {
            // 只认真实可读的通道，不再用"先记数、尚未写入"的 _pending 判定可读：
            // 否则等待入队的生产方会让消费循环空转，取消后泄漏的计数还会让停机永远等不到退出。
            if (HasReadableItem())
            {
                return true;
            }

            if (IsDraining)
            {
                return false;
            }

            try
            {
                await _workSignal.WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (IsDraining)
                {
                    return HasReadableItem();
                }
            }
        }
    }

    private bool HasReadableItem()
    {
        foreach (var queue in _queues)
        {
            if (queue.Reader.Count > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 加权配额轮转：每轮最多服务 High/Normal/Low 配额数，配额全用尽才重置。
    /// 高优先级先被服务，但只要低优先级有待处理项，一轮内一定会拿到配额，不会被饿死。
    /// </summary>
    private WorkItem? TakeNext()
    {
        if (IsDraining)
        {
            // 关闭阶段不再讲配额，尽快取出并让 ProcessLoop 把每个请求置为已取消。
            for (var p = LevelCount - 1; p >= 0; p--)
            {
                if (_queues[p].Reader.TryRead(out var item))
                {
                    DecrementPending();
                    return item;
                }
            }

            return null;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            for (var p = LevelCount - 1; p >= 0; p--)
            {
                if (_quota[p] <= 0 || !_queues[p].Reader.TryRead(out var item))
                {
                    continue;
                }

                _quota[p]--;
                DecrementPending();
                return item;
            }

            // 配额用尽但仍有可读项时只重置一轮；没有可读项直接返回 null，交给信号量等待，
            // 不能根据 _pending 继续循环空转。
            if (attempt == 0 && HasReadableItem())
            {
                ResetQuota();
                continue;
            }

            return null;
        }

        return null;
    }

    private void DecrementPending()
    {
        var pending = Interlocked.Decrement(ref _pending);
        if (pending < 0)
        {
            Interlocked.Exchange(ref _pending, 0);
            pending = 0;
        }

        Capacity.ReportDepth(pending);
    }

    private void ResetQuota()
    {
        _quota[(int)PlcQueuePriority.High] = _options.HighPriorityQuota;
        _quota[(int)PlcQueuePriority.Normal] = _options.NormalPriorityQuota;
        _quota[(int)PlcQueuePriority.Low] = _options.LowPriorityQuota;
    }

    private async Task<object?> ExecuteWithTimeoutAsync(WorkItem item)
    {
        var waited = TimeSpan.FromMilliseconds(Math.Max(0, _monotonicMs() - item.EnqueuedAtMs));
        if (item.Timeout != Timeout.InfiniteTimeSpan)
        {
            var remaining = item.Timeout - waited;
            if (remaining <= TimeSpan.Zero)
            {
                throw new PlcQueueTimeoutException(item.TraceId, item.Timeout);
            }

            using var timeoutCts = new CancellationTokenSource(remaining);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                _cts.Token, item.Cancellation, timeoutCts.Token);
            try
            {
                return await item.Execute(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                timeoutCts.IsCancellationRequested && !item.Cancellation.IsCancellationRequested)
            {
                throw new PlcQueueTimeoutException(item.TraceId, item.Timeout);
            }
        }

        using var linkedInfinite = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, item.Cancellation);
        return await item.Execute(linkedInfinite.Token).WaitAsync(linkedInfinite.Token).ConfigureAwait(false);
    }

    private async Task ProcessLoopAsync()
    {
        try
        {
            while (await WaitForWorkAsync().ConfigureAwait(false))
            {
                var item = TakeNext();
                if (item is null)
                {
                    continue;
                }

                var plcTag = _options.ConnectionId > 0 ? _options.ConnectionId.ToString() : null;
                PlcMetrics.RecordQueueWait(Math.Max(0, _monotonicMs() - item.EnqueuedAtMs), item.Op, plcTag);
                if (_cts.IsCancellationRequested || item.Cancellation.IsCancellationRequested)
                {
                    item.Completion.TrySetCanceled(item.Cancellation);
                    continue;
                }

                var ioSw = Stopwatch.StartNew();
                try
                {
                    var result = await ExecuteWithTimeoutAsync(item).ConfigureAwait(false);
                    ioSw.Stop();
                    PlcMetrics.RecordIo(ioSw.Elapsed.TotalMilliseconds, item.Op, plcTag);
                    if (_driver.IsConnected)
                    {
                        _linkUp = true;
                        Breaker.RecordSuccess();
                    }

                    Telemetry.Record(new PlcRequestTelemetry(
                        item.RequestId, item.TraceId, item.Op, item.Priority,
                        Math.Max(0, _monotonicMs() - item.EnqueuedAtMs - ioSw.ElapsedMilliseconds),
                        ioSw.ElapsedMilliseconds, true, null, DateTime.Now));
                    item.Completion.TrySetResult(result);
                }
                catch (PlcOperationCanceledException pce)
                {
                    // 区分“调用方已取消但底层仍在等待设备”和“底层同步调用已退出”，
                    // 避免运维把仍在占用旧连接的请求当成已经安全退出。
                    var reason = pce.UnderlyingStillRunning
                        ? "调用方已取消（底层仍在等待设备退出）"
                        : "调用方已取消（底层同步调用已退出）";
                    Telemetry.Record(new PlcRequestTelemetry(
                        item.RequestId, item.TraceId, item.Op, item.Priority,
                        0, ioSw.ElapsedMilliseconds, false, reason, DateTime.Now));
                    item.Completion.TrySetException(pce);
                }
                catch (OperationCanceledException oce)
                {
                    Telemetry.Record(new PlcRequestTelemetry(
                        item.RequestId, item.TraceId, item.Op, item.Priority,
                        0, ioSw.ElapsedMilliseconds, false, "已取消", DateTime.Now));
                    item.Completion.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    if (!_driver.IsConnected)
                    {
                        if (_linkUp)
                        {
                            _linkUp = false;
                            Traffic.RecordDisconnect();
                        }

                        // 只在"连接确实断了"时熔断：地址写错之类的业务错误不该牵连整条链路。
                        if (!IsCoolingDown)
                        {
                            Breaker.RecordFailure();
                        }
                    }

                    if (ex is PlcQueueTimeoutException)
                    {
                        Traffic.RecordTimeout(DateTime.Now, ioSw.ElapsedMilliseconds, ex.Message);
                    }

                    Telemetry.Record(new PlcRequestTelemetry(
                        item.RequestId, item.TraceId, item.Op, item.Priority,
                        0, ioSw.ElapsedMilliseconds, false, ex.Message, DateTime.Now));
                    item.Completion.TrySetException(ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return new ValueTask(_disposeDone.Task);
        }

        return new ValueTask(DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            _disposed = true;
            foreach (var queue in _queues)
            {
                queue.Writer.TryComplete();
            }

            await _cts.CancelAsync().ConfigureAwait(false);
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            // 等正在等待入队/收尾的调用方完成回退，确保 Dispose 返回时待处理计数已经归零。
            if (Volatile.Read(ref _activeEnqueues) > 0)
            {
                try
                {
                    await _enqueuesDrained.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }

            if (_ownsDriver)
            {
                await _driver.DisposeAsync().ConfigureAwait(false);
            }

            _workSignal.Dispose();
            _cts.Dispose();
        }
        finally
        {
            _disposeDone.TrySetResult();
        }
    }

    private sealed record WorkItem(
        Func<CancellationToken, Task<object?>> Execute,
        TaskCompletionSource<object?> Completion,
        CancellationToken Cancellation,
        string Op,
        long EnqueuedAtMs,
        PlcQueuePriority Priority,
        TimeSpan Timeout,
        string RequestId,
        string TraceId);
}
