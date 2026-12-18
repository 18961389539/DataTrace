using System.Diagnostics;
using DataTrace.Application.Runtime;
using DataTrace.Plc.Abstractions;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>阶段一次执行的结局。</summary>
public enum CollectStageOutcome
{
    Succeeded = 0,
    Failed = 1,
    Skipped = 2,
    Cancelled = 3
}

/// <summary>单个阶段在某个采集执行中的轨迹记录。</summary>
public sealed record CollectStageTrace
{
    public required CollectStage Stage { get; init; }
    public required string Key { get; init; }
    public required CollectStageOutcome Outcome { get; init; }
    public required int Attempts { get; init; }
    public required double DurationMs { get; init; }
    public required CollectErrorCategory ErrorCategory { get; init; }
    public required bool TimedOut { get; init; }
    public required bool Cancelled { get; init; }

    /// <summary>阶段失败且策略要求阻塞工站（未补偿的真实失败才为 true；跳过/成功为 false）。</summary>
    public required bool Blocked { get; init; }

    public string? Error { get; init; }
}

/// <summary>一次采集（或触发检测）的阶段链路轨迹，按执行顺序追加。</summary>
public sealed class CollectExecutionTrace(string stationCode)
{
    private readonly List<CollectStageTrace> _entries = [];
    private readonly object _gate = new();

    public string StationCode { get; } = stationCode;

    public DateTime StartedAt { get; } = DateTime.Now;

    public IReadOnlyList<CollectStageTrace> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    public IReadOnlyList<CollectStageTrace> Failures
        => Entries.Where(entry => entry.Outcome == CollectStageOutcome.Failed).ToList();

    public CollectStageTrace? Find(CollectStage stage)
        => Entries.LastOrDefault(entry => entry.Stage == stage);

    public void Add(CollectStageTrace entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}

/// <summary>
/// 阶段体在"执行已完成但业务判定为失败"时抛出，用于把业务失败纳入统一轨迹，
/// 同时通过 <see cref="Payload"/> 把原始结果带回给调用方。
/// </summary>
public sealed class CollectStageRejectedException : Exception
{
    public CollectStageRejectedException(CollectErrorCategory category, string message, object? payload = null)
        : base(message)
    {
        Category = category;
        Payload = payload;
    }

    public CollectErrorCategory Category { get; }

    public object? Payload { get; }
}

/// <summary>阶段按策略终态失败（异常、业务拒绝或超时）。<see cref="Cause"/> 是原始异常或被包装的超时异常。</summary>
public sealed class CollectStageFailedException : Exception
{
    public CollectStageFailedException(
        CollectStagePolicy policy,
        CollectErrorCategory category,
        Exception cause,
        int attempts,
        bool timedOut)
        : base(BuildMessage(policy, category, cause, attempts, timedOut), cause)
    {
        Policy = policy;
        Category = category;
        Attempts = attempts;
        TimedOut = timedOut;
    }

    public CollectStagePolicy Policy { get; }

    public CollectStage Stage => Policy.Stage;

    public CollectErrorCategory Category { get; }

    /// <summary>原始失败原因（或阶段超时构造的 <see cref="TimeoutException"/>）。</summary>
    public Exception Cause => InnerException!;

    public int Attempts { get; }

    public bool TimedOut { get; }

    public bool BlocksStation => Policy.BlocksStation;

    public bool Compensatable => Policy.Compensatable;

    private static string BuildMessage(CollectStagePolicy policy, CollectErrorCategory category, Exception cause, int attempts, bool timedOut)
        => timedOut
            ? $"采集阶段「{policy.DisplayName}」({policy.Key}) 超时 {policy.Timeout.TotalMilliseconds:0}ms，尝试 {attempts} 次"
            : $"采集阶段「{policy.DisplayName}」({policy.Key}) 失败（{category}），尝试 {attempts} 次：{cause.Message}";
}

/// <summary>
/// 按 <see cref="CollectStageCatalog"/> 的声明执行阶段：统一处理超时、内联重试、取消策略、错误分类与轨迹记录。
/// </summary>
/// <remarks>
/// 失败语义保持与改造前一致：执行器把原始异常/结果包装成 <see cref="CollectStageFailedException"/>，
/// 由流水线按原因映射结果码；宿主取消（HonorImmediately / Checkpoint 阶段）直接抛出
/// <see cref="OperationCanceledException"/>，保留"取消不写 PLC 响应码"的安全路径。
/// </remarks>
public sealed class CollectStageRunner
{
    private readonly ILogger _logger;

    public CollectStageRunner(ILogger logger) => _logger = logger;

    /// <summary>按策略允许的尝试次数：未声明可重新执行的阶段强制只尝试一次。</summary>
    public static int AttemptsFor(CollectStagePolicy policy)
        => policy.ReRunnable && policy.Retry.HasInlineRetry ? Math.Max(1, policy.Retry.MaxAttempts) : 1;

    public static CollectErrorCategory Classify(Exception exception) => exception switch
    {
        CollectStageFailedException failed => failed.Category,
        CollectStageRejectedException rejected => rejected.Category,
        TimeoutException => CollectErrorCategory.Timeout,
        OperationCanceledException => CollectErrorCategory.Cancelled,
        PlcDriverException => CollectErrorCategory.PlcCommunication,
        PostCommitStateUpdateException => CollectErrorCategory.Persistence,
        CollectPersistenceUnavailableException => CollectErrorCategory.Persistence,
        InvalidDataException => CollectErrorCategory.Validation,
        _ => CollectErrorCategory.Internal
    };

    public Task<T> RunAsync<T>(
        CollectStage stage,
        Func<CancellationToken, Task<T>> body,
        CancellationToken hostToken,
        CollectExecutionTrace? trace = null,
        string? station = null,
        string? plc = null)
        => RunAsync(CollectStageCatalog.Get(stage), body, hostToken, trace, station, plc);

    public Task RunAsync(
        CollectStage stage,
        Func<CancellationToken, Task> body,
        CancellationToken hostToken,
        CollectExecutionTrace? trace = null,
        string? station = null,
        string? plc = null)
        => RunAsync(CollectStageCatalog.Get(stage), body, hostToken, trace, station, plc);

    public async Task RunAsync(
        CollectStagePolicy policy,
        Func<CancellationToken, Task> body,
        CancellationToken hostToken,
        CollectExecutionTrace? trace = null,
        string? station = null,
        string? plc = null)
        => await RunAsync(policy, async token =>
        {
            await body(token).ConfigureAwait(false);
            return true;
        }, hostToken, trace, station, plc).ConfigureAwait(false);

    public async Task<T> RunAsync<T>(
        CollectStagePolicy policy,
        Func<CancellationToken, Task<T>> body,
        CancellationToken hostToken,
        CollectExecutionTrace? trace = null,
        string? station = null,
        string? plc = null)
    {
        var maxAttempts = AttemptsFor(policy);
        var totalSw = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            if (HonorsHostCancellation(policy) && hostToken.IsCancellationRequested)
            {
                Record(trace, policy, CollectStageOutcome.Cancelled, attempt - 1, totalSw.Elapsed.TotalMilliseconds,
                    CollectErrorCategory.Cancelled, timedOut: false, cancelled: true, "宿主已请求取消，阶段未开始");
                throw new OperationCanceledException("采集在阶段开始前取消", hostToken);
            }

            using var timeoutCts = new CancellationTokenSource(policy.Timeout);
            using var linked = policy.Cancellation == CollectCancellationPolicy.HonorImmediately
                ? CancellationTokenSource.CreateLinkedTokenSource(hostToken, timeoutCts.Token)
                : null;
            var attemptToken = linked?.Token ?? timeoutCts.Token;

            try
            {
                var value = await body(attemptToken).ConfigureAwait(false);
                Record(trace, policy, CollectStageOutcome.Succeeded, attempt, totalSw.Elapsed.TotalMilliseconds,
                    CollectErrorCategory.None, timedOut: false, cancelled: false, null);
                return value;
            }
            catch (OperationCanceledException) when (policy.Cancellation == CollectCancellationPolicy.HonorImmediately && hostToken.IsCancellationRequested)
            {
                Record(trace, policy, CollectStageOutcome.Cancelled, attempt, totalSw.Elapsed.TotalMilliseconds,
                    CollectErrorCategory.Cancelled, timedOut: false, cancelled: true, "宿主取消");
                throw;
            }
            catch (OperationCanceledException ex) when (timeoutCts.IsCancellationRequested)
            {
                if (attempt < maxAttempts)
                {
                    await DelayBeforeRetryAsync(policy, attempt, hostToken).ConfigureAwait(false);
                    continue;
                }

                var timeout = new TimeoutException($"阶段「{policy.DisplayName}」({policy.Key}) 超过超时 {policy.Timeout.TotalMilliseconds:0}ms", ex);
                Record(trace, policy, CollectStageOutcome.Failed, attempt, totalSw.Elapsed.TotalMilliseconds,
                    CollectErrorCategory.Timeout, timedOut: true, cancelled: false, timeout.Message);
                _logger.LogWarning("采集阶段 {Stage} 超时 {TimeoutMs}ms（工站 {Station}，尝试 {Attempts} 次）",
                    policy.Key, policy.Timeout.TotalMilliseconds, station, attempt);
                throw new CollectStageFailedException(policy, CollectErrorCategory.Timeout, timeout, attempt, timedOut: true);
            }
            catch (Exception ex)
            {
                if (attempt < maxAttempts && ex is not OperationCanceledException)
                {
                    await DelayBeforeRetryAsync(policy, attempt, hostToken).ConfigureAwait(false);
                    continue;
                }

                var category = Classify(ex);
                Record(trace, policy, CollectStageOutcome.Failed, attempt, totalSw.Elapsed.TotalMilliseconds,
                    category, timedOut: false, cancelled: false, ex.Message);
                throw new CollectStageFailedException(policy, category, ex, attempt, timedOut: false);
            }
        }
    }

    /// <summary>同步纯计算阶段入口：不分配计时器；超时按阶段实际耗时判定。</summary>
    public T Run<T>(
        CollectStage stage,
        Func<T> body,
        CancellationToken hostToken,
        CollectExecutionTrace? trace = null,
        string? station = null)
        => Run(CollectStageCatalog.Get(stage), body, hostToken, trace, station);

    public T Run<T>(
        CollectStagePolicy policy,
        Func<T> body,
        CancellationToken hostToken,
        CollectExecutionTrace? trace = null,
        string? station = null)
    {
        var maxAttempts = AttemptsFor(policy);
        var totalSw = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            if (HonorsHostCancellation(policy) && hostToken.IsCancellationRequested)
            {
                Record(trace, policy, CollectStageOutcome.Cancelled, attempt - 1, totalSw.Elapsed.TotalMilliseconds,
                    CollectErrorCategory.Cancelled, timedOut: false, cancelled: true, "宿主已请求取消，阶段未开始");
                throw new OperationCanceledException("采集在阶段开始前取消", hostToken);
            }

            var attemptSw = Stopwatch.StartNew();
            try
            {
                var value = body();
                if (attemptSw.Elapsed > policy.Timeout)
                {
                    var timeout = new TimeoutException($"阶段「{policy.DisplayName}」({policy.Key}) 超过超时 {policy.Timeout.TotalMilliseconds:0}ms");
                    Record(trace, policy, CollectStageOutcome.Failed, attempt, totalSw.Elapsed.TotalMilliseconds,
                        CollectErrorCategory.Timeout, timedOut: true, cancelled: false, timeout.Message);
                    _logger.LogWarning("采集阶段 {Stage} 超时 {TimeoutMs}ms（工站 {Station}，尝试 {Attempts} 次）",
                        policy.Key, policy.Timeout.TotalMilliseconds, station, attempt);
                    throw new CollectStageFailedException(policy, CollectErrorCategory.Timeout, timeout, attempt, timedOut: true);
                }

                Record(trace, policy, CollectStageOutcome.Succeeded, attempt, totalSw.Elapsed.TotalMilliseconds,
                    CollectErrorCategory.None, timedOut: false, cancelled: false, null);
                return value;
            }
            catch (CollectStageFailedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt < maxAttempts && ex is not OperationCanceledException)
                {
                    var delay = policy.Retry.DelayAfter(attempt);
                    if (delay > TimeSpan.Zero)
                        Thread.Sleep(delay);
                    continue;
                }

                var category = Classify(ex);
                Record(trace, policy, CollectStageOutcome.Failed, attempt, totalSw.Elapsed.TotalMilliseconds,
                    category, timedOut: false, cancelled: false, ex.Message);
                throw new CollectStageFailedException(policy, category, ex, attempt, timedOut: false);
            }
        }
    }

    /// <summary>记录一个按条件跳过的阶段（例如未启用协议、无文件源、非末站不生成 MES 意图）。</summary>
    public void Skip(CollectStage stage, CollectExecutionTrace? trace, string? station = null, string? reason = null)
    {
        var policy = CollectStageCatalog.Get(stage);
        Record(trace, policy, CollectStageOutcome.Skipped, 0, 0, CollectErrorCategory.None,
            timedOut: false, cancelled: false, reason);
    }

    private static bool HonorsHostCancellation(CollectStagePolicy policy)
        => policy.Cancellation != CollectCancellationPolicy.CompleteRegardless;

    private async Task DelayBeforeRetryAsync(CollectStagePolicy policy, int failedAttempt, CancellationToken hostToken)
    {
        var delay = policy.Retry.DelayAfter(failedAttempt);
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        if (policy.Cancellation == CollectCancellationPolicy.HonorImmediately)
            await Task.Delay(delay, hostToken).ConfigureAwait(false);
        else
            await Task.Delay(delay).ConfigureAwait(false);
    }

    private static void Record(
        CollectExecutionTrace? trace,
        CollectStagePolicy policy,
        CollectStageOutcome outcome,
        int attempts,
        double durationMs,
        CollectErrorCategory category,
        bool timedOut,
        bool cancelled,
        string? error)
    {
        trace?.Add(new CollectStageTrace
        {
            Stage = policy.Stage,
            Key = policy.Key,
            Outcome = outcome,
            Attempts = attempts,
            DurationMs = durationMs,
            ErrorCategory = category,
            TimedOut = timedOut,
            Cancelled = cancelled,
            Blocked = outcome == CollectStageOutcome.Failed && policy.BlocksStation,
            Error = error
        });
    }
}
