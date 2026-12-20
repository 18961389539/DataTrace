using System.Collections.Concurrent;

namespace DataTrace.Collector;

/// <summary>单个工站的故障隔离策略：独立超时、取消令牌、重试次数、熔断、队列容量与并发上限。</summary>
public sealed record StationIsolationPolicy(
    TimeSpan? Timeout = null,
    int MaxRetries = 0,
    TimeSpan? RetryDelay = null,
    int CircuitFailureThreshold = 5,
    TimeSpan? CircuitCooldown = null,
    int QueueCapacity = 64,
    int MaxConcurrency = 1)
{
    public static StationIsolationPolicy Default { get; } = new();

    public TimeSpan EffectiveTimeout => Timeout is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(120);

    public TimeSpan EffectiveRetryDelay => RetryDelay is { } d && d > TimeSpan.Zero ? d : TimeSpan.FromMilliseconds(100);

    public TimeSpan EffectiveCircuitCooldown => CircuitCooldown is { } c && c > TimeSpan.Zero ? c : TimeSpan.FromSeconds(30);

    public int EffectiveMaxRetries => Math.Max(0, MaxRetries);

    public int EffectiveCircuitFailureThreshold => Math.Max(1, CircuitFailureThreshold);

    public int EffectiveQueueCapacity => Math.Max(1, QueueCapacity);

    public int EffectiveMaxConcurrency => Math.Max(1, MaxConcurrency);
}

public enum StationCircuitState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2
}

/// <summary>工站隔离运行态快照：供诊断页与调度决策读取。</summary>
public sealed record StationIsolationSnapshot(
    int StationId,
    int ActiveCount,
    int QueuedCount,
    StationCircuitState CircuitState,
    int FailureStreak,
    DateTime? LastSuccessAtUtc,
    DateTime? LastFailureAtUtc,
    string? LastFailureReason,
    int TimeoutMs,
    int MaxRetries,
    int MaxConcurrency,
    int QueueCapacity,
    long RejectedCount,
    long TimeoutCount,
    long RetryCount,
    DateTime? CircuitOpenUntilUtc);

public sealed class StationIsolationRejectedException(int stationId, string reason)
    : InvalidOperationException($"工站 {stationId} 当前不可调度：{reason}")
{
    public int StationId { get; } = stationId;
    public string Reason { get; } = reason;
}

/// <summary>一次工站执行租约：持有该工站独立的取消令牌与超时计时器。</summary>
public sealed class StationLease : IDisposable
{
    private readonly StationIsolationGovernor _owner;
    private readonly CancellationTokenSource _timeoutCts;
    private readonly CancellationTokenSource _linkedCts;
    private readonly int _stationId;
    private int _completed;
    private int _disposed;

    internal StationLease(
        StationIsolationGovernor owner,
        int stationId,
        CancellationToken hostToken,
        TimeSpan timeout,
        bool isHalfOpenProbe)
    {
        _owner = owner;
        _stationId = stationId;
        _timeoutCts = new CancellationTokenSource(timeout);
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken, _timeoutCts.Token);
        IsHalfOpenProbe = isHalfOpenProbe;
    }

    public int StationId => _stationId;

    public bool IsHalfOpenProbe { get; }

    /// <summary>该工站独立的取消令牌：宿主停机或本工站超时会取消，不影响其他工站。</summary>
    public CancellationToken Token => _linkedCts.Token;

    public bool TimedOut => _timeoutCts.IsCancellationRequested;

    public void Complete(bool success, string? error = null, bool timedOut = false)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            _owner.CompleteLease(this, success, error, timedOut || TimedOut);
        }
    }

    /// <summary>未实际执行（如任务槽位已被占用）时归还租约，不计成功也不计失败。</summary>
    public void Abandon()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
        {
            _owner.AbandonLease(this);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (Volatile.Read(ref _completed) == 0)
            {
                Abandon();
            }

            _linkedCts.Dispose();
            _timeoutCts.Dispose();
        }
    }
}

/// <summary>
/// 工站级故障隔离治理器：每个工站拥有独立的超时、取消令牌、重试、熔断状态、队列容量、
/// 最大并发、最近成功时间与最近失败原因。单个工站/PLC 失败不会拖慢其他工站。
/// </summary>
public sealed class StationIsolationGovernor
{
    private sealed class StationState
    {
        public int Active;
        public int Queued;
        public StationCircuitState Circuit = StationCircuitState.Closed;
        public DateTime? OpenUntil;
        public bool HalfOpenProbeInFlight;
        public int FailureStreak;
        public DateTime? LastSuccessAt;
        public DateTime? LastFailureAt;
        public string? LastFailureReason;
        public long Rejected;
        public long Timeouts;
        public long Retries;
    }

    private readonly Func<DateTime> _clock;
    private readonly ConcurrentDictionary<int, StationState> _stations = new();

    public StationIsolationGovernor(StationIsolationPolicy? policy = null, Func<DateTime>? clock = null)
    {
        Policy = policy ?? StationIsolationPolicy.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public StationIsolationPolicy Policy { get; }

    public bool TryAcquire(int stationId, CancellationToken hostToken, out StationLease lease, out string? rejectionReason)
    {
        var now = _clock();
        var state = _stations.GetOrAdd(stationId, _ => new StationState());
        lock (state)
        {
            if (state.Circuit == StationCircuitState.Open)
            {
                if (state.OpenUntil is { } until && now >= until)
                {
                    state.Circuit = StationCircuitState.HalfOpen;
                    state.HalfOpenProbeInFlight = false;
                }
                else
                {
                    state.Rejected++;
                    rejectionReason = $"熔断中，冷却至 {(state.OpenUntil?.ToString("HH:mm:ss") ?? "-")}";
                    lease = null!;
                    return false;
                }
            }

            if (state.Circuit == StationCircuitState.HalfOpen && state.HalfOpenProbeInFlight)
            {
                state.Rejected++;
                rejectionReason = "半开探测中，暂不放行新任务";
                lease = null!;
                return false;
            }

            if (state.Active >= Policy.EffectiveMaxConcurrency)
            {
                state.Rejected++;
                rejectionReason = $"工站并发已达上限（最大并发 {Policy.EffectiveMaxConcurrency}）";
                lease = null!;
                return false;
            }

            if (state.Active >= Policy.EffectiveQueueCapacity || state.Active + state.Queued >= Policy.EffectiveQueueCapacity)
            {
                state.Rejected++;
                rejectionReason = $"工站队列已满（容量 {Policy.EffectiveQueueCapacity}）";
                lease = null!;
                return false;
            }

            var isProbe = state.Circuit == StationCircuitState.HalfOpen;
            if (isProbe)
            {
                state.HalfOpenProbeInFlight = true;
            }

            state.Active++;
            lease = new StationLease(this, stationId, hostToken, Policy.EffectiveTimeout, isProbe);
            rejectionReason = null;
            return true;
        }
    }

    internal void CompleteLease(StationLease lease, bool success, string? error, bool timedOut)
    {
        var state = _stations.GetOrAdd(lease.StationId, _ => new StationState());
        var now = _clock();
        lock (state)
        {
            state.Active = Math.Max(0, state.Active - 1);
            if (lease.IsHalfOpenProbe)
            {
                state.HalfOpenProbeInFlight = false;
            }

            if (success)
            {
                state.LastSuccessAt = now;
                state.FailureStreak = 0;
                state.Circuit = StationCircuitState.Closed;
                state.OpenUntil = null;
                return;
            }

            state.LastFailureAt = now;
            state.LastFailureReason = error ?? "未知失败";
            state.FailureStreak++;
            if (timedOut)
            {
                state.Timeouts++;
            }

            if (lease.IsHalfOpenProbe || state.FailureStreak >= Policy.EffectiveCircuitFailureThreshold)
            {
                state.Circuit = StationCircuitState.Open;
                state.OpenUntil = now + Policy.EffectiveCircuitCooldown;
            }
        }
    }

    internal void AbandonLease(StationLease lease)
    {
        var state = _stations.GetOrAdd(lease.StationId, _ => new StationState());
        lock (state)
        {
            state.Active = Math.Max(0, state.Active - 1);
            if (state.Queued > 0)
            {
                state.Queued--;
            }

            if (lease.IsHalfOpenProbe)
            {
                state.HalfOpenProbeInFlight = false;
            }
        }
    }

    /// <summary>
    /// 带独立超时与重试的执行入口：单工站失败/超时只影响自身熔断与重试计数。
    /// 重试次数由策略控制（默认 0）；非幂等采集链路可通过注入 Policy 显式开启。
    /// </summary>
    public async Task<T> RunAsync<T>(
        int stationId,
        Func<CancellationToken, Task<T>> work,
        CancellationToken hostToken)
    {
        var attempts = Policy.EffectiveMaxRetries + 1;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (!TryAcquire(stationId, hostToken, out var lease, out var reason))
            {
                throw new StationIsolationRejectedException(stationId, reason ?? "被隔离");
            }

            try
            {
                var result = await work(lease.Token).ConfigureAwait(false);
                lease.Complete(true);
                return result;
            }
            catch (OperationCanceledException) when (hostToken.IsCancellationRequested)
            {
                lease.Complete(false, "宿主取消", timedOut: false);
                throw;
            }
            catch (OperationCanceledException ex) when (lease.TimedOut)
            {
                lastError = new TimeoutException($"工站 {stationId} 执行超时 {Policy.EffectiveTimeout.TotalMilliseconds:0}ms", ex);
                lease.Complete(false, lastError.Message, timedOut: true);
            }
            catch (Exception ex)
            {
                lastError = ex;
                lease.Complete(false, ex.Message);
            }
            finally
            {
                lease.Dispose();
            }

            if (attempt < attempts)
            {
                BumpRetries(stationId);
                await Task.Delay(Policy.EffectiveRetryDelay, hostToken).ConfigureAwait(false);
            }
        }

        throw lastError ?? new InvalidOperationException($"工站 {stationId} 执行失败");
    }

    public void BumpRetries(int stationId)
    {
        var state = _stations.GetOrAdd(stationId, _ => new StationState());
        lock (state)
        {
            state.Retries++;
        }
    }

    public StationIsolationSnapshot Snapshot(int stationId)
    {
        var now = _clock();
        var state = _stations.GetOrAdd(stationId, _ => new StationState());
        lock (state)
        {
            if (state.Circuit == StationCircuitState.Open && state.OpenUntil is { } until && now >= until)
            {
                state.Circuit = StationCircuitState.HalfOpen;
            }

            return new StationIsolationSnapshot(
                stationId,
                state.Active,
                state.Queued,
                state.Circuit,
                state.FailureStreak,
                state.LastSuccessAt,
                state.LastFailureAt,
                state.LastFailureReason,
                (int)Policy.EffectiveTimeout.TotalMilliseconds,
                Policy.EffectiveMaxRetries,
                Policy.EffectiveMaxConcurrency,
                Policy.EffectiveQueueCapacity,
                state.Rejected,
                state.Timeouts,
                state.Retries,
                state.OpenUntil);
        }
    }

    public IReadOnlyList<StationIsolationSnapshot> Snapshots()
        => _stations.Keys.OrderBy(x => x).Select(Snapshot).ToList();
}
