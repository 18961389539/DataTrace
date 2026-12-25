using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 工站任务生命周期阶段，编号即合法推进顺序：
/// 登记任务 → 启动任务 → 执行任务 → 写入结果 → 标记完成。
/// </summary>
/// <remarks>
/// 审计 Q04 的竞态是「启动任务 → 任务已经完成 → 才登记任务」：占位先于身份登记，
/// 快速完成的任务把占位摘掉后，调度线程又把已完成的任务写回登记表，该工站此后永远被跳过。
/// 本契约把顺序定死：<see cref="Registered"/> 是 <see cref="Started"/> 的前置条件，
/// <see cref="Completed"/> 只能到达于 <see cref="ResultWritten"/> 之后。
/// </remarks>
public enum StationTaskPhase
{
    /// <summary>登记任务：任务身份已写入在途表，工站槽位被占住。</summary>
    Registered = 1,

    /// <summary>启动任务：执行体已交给调度器（尚未必然运行）。</summary>
    Started = 2,

    /// <summary>执行任务：任务体开始运行。</summary>
    Executing = 3,

    /// <summary>写入结果：任务结局（成功/取消/失败）已写入任务条目。</summary>
    ResultWritten = 4,

    /// <summary>标记完成：登记已按值匹配释放，完成信号已发出。</summary>
    Completed = 5
}

/// <summary>任务结局分类。</summary>
public enum StationTaskOutcome
{
    /// <summary>任务体正常返回。</summary>
    Succeeded = 0,

    /// <summary>任务在执行前或执行中被取消。</summary>
    Cancelled = 1,

    /// <summary>任务体抛出异常。</summary>
    Failed = 2
}

/// <summary>任务结局记录：「写入结果」阶段写入任务条目的内容。</summary>
public sealed record StationTaskResult(StationTaskOutcome Outcome, string? Detail)
{
    public static StationTaskResult Ok(string? detail = null) => new(StationTaskOutcome.Succeeded, detail);

    public static StationTaskResult Cancelled(string? detail = null) => new(StationTaskOutcome.Cancelled, detail);

    public static StationTaskResult Failed(string? detail = null) => new(StationTaskOutcome.Failed, detail);
}

/// <summary>
/// 一条在途工站任务的身份与生命周期状态。阶段只能单向前进，结果先于完成。
/// </summary>
public sealed class StationTask
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private StationTaskPhase _phase = StationTaskPhase.Registered;
    private StationTaskResult? _result;

    internal StationTask(int stationId, long taskId)
    {
        StationId = stationId;
        TaskId = taskId;
    }

    public int StationId { get; }

    /// <summary>任务身份：迟到收尾按 (StationId, TaskId) 值匹配释放，只摘自己的条目。</summary>
    public long TaskId { get; }

    public StationTaskPhase Phase { get { lock (_gate) return _phase; } }

    /// <summary>任务结局；<see cref="StationTaskPhase.Completed"/> 时必定非空（结果先于完成）。</summary>
    public StationTaskResult? Result { get { lock (_gate) return _result; } }

    /// <summary>标记完成时结束的信号；停机有限收尾靠它限时汇合。</summary>
    public Task Completion => _completion.Task;

    /// <summary>阶段推进：仅当当前阶段等于 <paramref name="expected"/> 时前进到 <paramref name="next"/>。</summary>
    internal bool TryMoveTo(StationTaskPhase expected, StationTaskPhase next)
    {
        lock (_gate)
        {
            if (_phase != expected)
            {
                return false;
            }

            _phase = next;
            return true;
        }
    }

    /// <summary>写入结果：只写一次，且必须早于标记完成；已写入时保持首次结局不变。</summary>
    internal bool TryWriteResult(StationTaskResult result)
    {
        lock (_gate)
        {
            if (_phase >= StationTaskPhase.ResultWritten)
            {
                return false;
            }

            _result = result;
            _phase = StationTaskPhase.ResultWritten;
            return true;
        }
    }

    /// <summary>标记完成：未写结局的路径补齐结局后完成，保证「结果先于完成」。</summary>
    internal void MarkCompleted()
    {
        lock (_gate)
        {
            if (_phase < StationTaskPhase.ResultWritten)
            {
                _result ??= StationTaskResult.Failed("任务未写入结果即被收尾");
                _phase = StationTaskPhase.ResultWritten;
            }

            _phase = StationTaskPhase.Completed;
        }

        _completion.TrySetResult();
    }

    /// <summary>
    /// 取消未开始任务：仅当业务体还没运行（Registered/Started）时写入取消结局；
    /// 已进入 Executing 的不在此处打断（那是有限收尾/安全收尾的职责）。
    /// </summary>
    internal bool TryCancelNotStarted(StationTaskResult result)
    {
        lock (_gate)
        {
            if (_phase is not (StationTaskPhase.Registered or StationTaskPhase.Started))
            {
                return false;
            }

            _result = result;
            _phase = StationTaskPhase.ResultWritten;
            return true;
        }
    }
}

/// <summary>
/// 在途工站任务登记表：任务身份登记与执行释放构成原子生命周期。
/// </summary>
/// <remarks>
/// 结构保证（审计 Q04）：
/// <list type="number">
/// <item>登记先于启动：<see cref="Start"/> 只接受 <see cref="TryRegister"/> 交付的句柄，
/// 任务身份在交给调度器之前已经写入登记表，「启动任务 → 任务已经完成 → 才登记任务」无从发生。</item>
/// <item>仅摘自己的条目：释放按 (StationId, TaskId) 值匹配，迟到完成摘不掉下一任务的登记。</item>
/// <item>取消早于执行：调度体不把停止令牌传给 Task.Run，即使被取消也会跑完收尾，登记必定解除。</item>
/// <item>队列卡住：有限收尾限时汇合，超时按安全收尾强制标记完成，停机不被单件拖死。</item>
/// </list>
/// 调度器可注入（默认 Task.Run），验收用可控调度器覆盖上述交错。
/// </remarks>
public sealed class StationTaskRegistry
{
    private readonly ConcurrentDictionary<int, StationTask> _entries = new();
    private readonly Func<Func<Task>, Task> _schedule;
    private readonly ILogger? _logger;
    private long _taskIdSeed;
    private volatile bool _stopped;

    public StationTaskRegistry(Func<Func<Task>, Task>? schedule = null, ILogger? logger = null)
    {
        _schedule = schedule ?? (body => Task.Run(body));
        _logger = logger;
    }

    public bool IsEmpty => _entries.IsEmpty;

    public int Count => _entries.Count;

    /// <summary>停止发起：不再接受新任务登记；已在途的任务转入有限收尾。</summary>
    public void StopAccepting() => _stopped = true;

    /// <summary>登记任务（第 1 步）：原子占用工站槽位。已有在途任务或已停止接受时返回 false。</summary>
    public bool TryRegister(int stationId, out StationTask task)
    {
        if (_stopped)
        {
            task = null!;
            return false;
        }

        var created = new StationTask(stationId, Interlocked.Increment(ref _taskIdSeed));
        if (!_entries.TryAdd(stationId, created))
        {
            task = null!;
            return false;
        }

        task = created;
        return true;
    }

    public bool TryGet(int stationId, out StationTask task) => _entries.TryGetValue(stationId, out task!);

    /// <summary>
    /// 启动任务（第 2 步）：只能启动已登记且未启动的任务；
    /// 执行 → 写入结果 → 标记完成由本方法统一驱动，调用方无需（也无法）自行收尾。
    /// </summary>
    public void Start(StationTask task, Func<CancellationToken, Task<StationTaskResult>> work, CancellationToken cancellationToken)
    {
        if (!task.TryMoveTo(StationTaskPhase.Registered, StationTaskPhase.Started))
        {
            throw new InvalidOperationException("任务必须先登记且只能启动一次（登记任务 → 启动任务）");
        }

        // 不把 cancellationToken 传给调度器：即使取消早于执行，执行体也会跑完
        // 写入结果 → 标记完成，登记不会悬挂（审计 Q04：Task.Run 若根本没运行，finally 不会解除占位）。
        _ = _schedule(() => RunAsync(task, work, cancellationToken));
    }

    /// <summary>有限收尾 + 安全收尾：限时等待在途任务；超时仍未结束的强制写入结局并标记完成。</summary>
    /// <returns>被安全收尾强制完成的任务数量。</returns>
    public async Task<int> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        await WaitInflightAsync(timeout, cancellationToken).ConfigureAwait(false);
        return ForceCompleteAll("停机有限收尾超时，任务被安全收尾强制完成");
    }

    /// <summary>
    /// 有限等待：只汇合在途任务，不强制收尾（停机阶段「等待在途任务」的原语）。
    /// </summary>
    /// <returns>到期时（含取消）仍未完成的任务数量。</returns>
    public async Task<int> WaitInflightAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var inflight = _entries.Values.ToArray();
        if (inflight.Length == 0)
        {
            return 0;
        }

        var settled = Task.WhenAll(inflight.Select(t => t.Completion).ToArray());
        await Task.WhenAny(settled, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        return inflight.Count(t => !t.Completion.IsCompleted);
    }

    /// <summary>返回当前仍在途且未完成的工站任务描述列表，用于停机超时诊断。</summary>
    public IReadOnlyList<string> SnapshotIncompleteTasks()
        => _entries.Values
            .Where(t => !t.Completion.IsCompleted)
            .OrderBy(t => t.StationId)
            .ThenBy(t => t.TaskId)
            .Select(t => $"工站任务(StationId={t.StationId}, TaskId={t.TaskId}, Phase={t.Phase})")
            .ToList();

    /// <summary>
    /// 取消未开始任务：仅强制完成业务体尚未运行（Registered/Started）的任务（停机阶段「取消未开始任务」的原语）；
    /// 已在执行的不打断。被取消的登记全部按值匹配释放。
    /// </summary>
    /// <returns>被取消的任务数量。</returns>
    public int CancelNotStarted(string reason)
    {
        var cancelled = 0;
        foreach (var task in _entries.Values.ToArray())
        {
            if (task.TryCancelNotStarted(StationTaskResult.Cancelled(reason)))
            {
                Release(task);
                cancelled++;
            }
        }

        return cancelled;
    }

    /// <summary>
    /// 安全收尾：强制完成所有仍在途的任务（含执行中卡住的），占位不留到下一个进程。
    /// </summary>
    /// <returns>被强制完成的任务数量。</returns>
    public int ForceCompleteAll(string reason)
    {
        var forced = 0;
        foreach (var task in _entries.Values.ToArray())
        {
            if (task.Completion.IsCompleted)
            {
                continue;
            }

            task.TryWriteResult(StationTaskResult.Cancelled(reason));
            Release(task);
            forced++;
        }

        return forced;
    }

    private async Task RunAsync(StationTask task, Func<CancellationToken, Task<StationTaskResult>> work, CancellationToken cancellationToken)
    {
        try
        {
            if (!task.TryMoveTo(StationTaskPhase.Started, StationTaskPhase.Executing))
            {
                return; // 已被安全收尾提前释放：不再执行，迟到收尾只摘自己的条目
            }

            // 取消早于执行：业务体不运行，但收尾必须走完（写入结果 → 标记完成）。
            var result = cancellationToken.IsCancellationRequested
                ? StationTaskResult.Cancelled("任务在执行前被取消，业务体未运行")
                : await work(cancellationToken).ConfigureAwait(false);
            task.TryWriteResult(result);
        }
        catch (OperationCanceledException)
        {
            task.TryWriteResult(StationTaskResult.Cancelled("任务执行中被取消"));
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "工站 {StationId} 在途任务崩溃", task.StationId);
            task.TryWriteResult(StationTaskResult.Failed(ex.Message));
        }
        finally
        {
            Release(task);
        }
    }

    /// <summary>标记完成：按 (StationId, TaskId) 值匹配只移除本任务的登记条目，再发出完成信号。</summary>
    private void Release(StationTask task)
    {
        ((ICollection<KeyValuePair<int, StationTask>>)_entries)
            .Remove(new KeyValuePair<int, StationTask>(task.StationId, task));
        task.MarkCompleted();
    }
}
