using Microsoft.Extensions.Logging;

namespace DataTrace.Application.Runtime;

/// <summary>
/// 进程停机阶段，编号即强制执行顺序（改进项 3「完善停机流程」）：
/// 停止接受新触发 → 等待在途任务 → 取消未开始任务 → 保存中间状态 →
/// 停止PLC读取 → 停止MES投递 → 关闭数据库 → 释放单实例锁。
/// </summary>
/// <remarks>
/// 所有等待都受同一个 <see cref="ShutdownBudget"/> 约束：预算耗尽后阶段仍按序走完，
/// 但不再等待（<see cref="CloseDatabase"/> 与 <see cref="ReleaseInstanceLock"/> 是释放动作，
/// 无等待语义，无论预算与前序成败都必达 —— 数据库不关、锁不释，重启就是事故）。
/// </remarks>
public enum ShutdownPhase
{
    /// <summary>停止接受新触发：不再开启新的采集/触发处理，已在途的不受影响。</summary>
    StopAcceptingTriggers = 1,

    /// <summary>等待在途任务：限时汇合已在执行的任务（不强制打断）。</summary>
    AwaitInflightTasks = 2,

    /// <summary>取消未开始任务：登记了但业务体还没跑的任务直接取消；超时仍未结束的执行中任务按安全收尾强制完成。</summary>
    CancelNotStartedTasks = 3,

    /// <summary>保存中间状态：把仍在内存、尚未落盘/落库的运行状态固化，辅助后台服务收尾停机。</summary>
    SaveIntermediateState = 4,

    /// <summary>停止PLC读取：断开/释放 PLC 队列，此后不再有任何 PLC IO。</summary>
    StopPlcReading = 5,

    /// <summary>停止MES投递：出站循环收尾，未发出的意图留在库中待下次启动重放。</summary>
    StopMesDelivery = 6,

    /// <summary>关闭数据库：释放 SQLite 连接池与句柄。</summary>
    CloseDatabase = 7,

    /// <summary>释放单实例锁：数据目录解锁，允许下一个实例启动。</summary>
    ReleaseInstanceLock = 8
}

/// <summary>
/// 停机总预算：所有阶段的所有等待共享同一份额度（改进项 3：所有等待都需要受到统一总超时控制）。
/// </summary>
public sealed class ShutdownBudget
{
    private readonly object _gate = new();
    private readonly TimeSpan _total;
    private CancellationTokenSource? _cts;
    private DateTime _startedAtUtc;

    public ShutdownBudget(TimeSpan total)
    {
        if (total <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(total), "停机总预算必须为正数");
        }

        _total = total;
    }

    public TimeSpan Total => _total;

    /// <summary>预算令牌：总预算到期或宿主停机令牌取消即触发。首个等待方启动预算计时。</summary>
    public CancellationToken Token(CancellationToken hostToken)
    {
        lock (_gate)
        {
            _cts ??= StartLocked(hostToken);
            return _cts.Token;
        }
    }

    /// <summary>剩余预算；未开始时为总额度。</summary>
    public TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                if (_cts is null)
                {
                    return _total;
                }

                if (_cts.IsCancellationRequested)
                {
                    return TimeSpan.Zero;
                }

                var left = _total - (DateTime.UtcNow - _startedAtUtc);
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }
        }
    }

    public bool IsExpired => _cts is { IsCancellationRequested: true };

    private CancellationTokenSource StartLocked(CancellationToken hostToken)
    {
        _startedAtUtc = DateTime.UtcNow;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        cts.CancelAfter(_total);
        return cts;
    }
}

/// <summary>停机阶段参与方：声明自己承接哪些阶段，按 <see cref="ShutdownPipeline"/> 的统一预算执行。</summary>
/// <remarks>
/// 步骤契约：等待必须同时受 <paramref name="budgetToken"/>（RunAsync 的参数）约束；
/// 预算耗尽后步骤仍会被调用，此时不得再等待，只做非阻塞收尾与释放。
/// 步骤抛出的异常由流水线记录并继续后续阶段 —— 任何一个参与方出问题都不许拖住锁的释放。
/// </remarks>
public interface IShutdownParticipant
{
    /// <summary>参与方名字，进停机日志。</summary>
    string Name { get; }

    /// <summary>承接的阶段集合。</summary>
    IReadOnlySet<ShutdownPhase> Phases { get; }

    Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken);
}

/// <summary>可选诊断接口：停机超时或结束时汇报尚未完成的任务列表。</summary>
public interface IShutdownDiagnosticParticipant
{
    IReadOnlyList<string> GetIncompleteTasks();
}

/// <summary>单阶段执行记录。</summary>
public sealed record ShutdownStepRecord(string Participant, ShutdownPhase Phase, TimeSpan Elapsed, bool Succeeded, string? Error);

/// <summary>停机流水线执行报告。</summary>
public sealed class ShutdownReport
{
    public IReadOnlyList<ShutdownStepRecord> Steps { get; init; } = [];

    /// <summary>是否有步骤失败（失败不阻断后续阶段）。</summary>
    public bool HasFailure => Steps.Any(s => !s.Succeeded);

    /// <summary>停机总预算是否耗尽或有步骤被超时截断。</summary>
    public bool TimedOut { get; init; }

    /// <summary>停机结束时仍未完成的任务列表（用于超时诊断日志与人工核查）。</summary>
    public IReadOnlyList<string> IncompleteTasks { get; init; } = [];

    /// <summary>总耗时。</summary>
    public TimeSpan Elapsed { get; init; }
}

/// <summary>
/// 停机流水线：按 <see cref="ShutdownPhase"/> 固定顺序驱动所有参与方，
/// 全程共享一份 <see cref="ShutdownBudget"/>（统一总超时）。
/// </summary>
/// <remarks>
/// 顺序保证：阶段只按枚举编号前进，同一阶段内的参与方按注册顺序执行。
/// 必达保证：<see cref="ShutdownPhase.CloseDatabase"/> 与 <see cref="ShutdownPhase.ReleaseInstanceLock"/>
/// 无论预算是否耗尽、前序是否失败都执行。
/// </remarks>
public sealed class ShutdownPipeline
{
    private readonly IReadOnlyList<IShutdownParticipant> _participants;
    private readonly ShutdownBudget _budget;
    private readonly ILogger? _logger;

    public ShutdownPipeline(IEnumerable<IShutdownParticipant> participants, ShutdownBudget budget, ILogger? logger = null)
    {
        _participants = participants.ToArray();
        _budget = budget;
        _logger = logger;
    }

    public async Task<ShutdownReport> RunAsync(CancellationToken hostToken)
    {
        var startedAt = DateTime.UtcNow;
        var budgetToken = _budget.Token(hostToken);
        var records = new List<ShutdownStepRecord>();

        foreach (var phase in Enum.GetValues<ShutdownPhase>())
        {
            // 释放类阶段（关库/放锁）无等待语义：无论预算与前序成败都必达。
            var mustRun = phase is ShutdownPhase.CloseDatabase or ShutdownPhase.ReleaseInstanceLock;

            foreach (var participant in _participants.Where(p => p.Phases.Contains(phase)))
            {
                var stepStart = DateTime.UtcNow;
                try
                {
                    await participant.RunAsync(phase, budgetToken).ConfigureAwait(false);
                    records.Add(new ShutdownStepRecord(participant.Name, phase, DateTime.UtcNow - stepStart, true, null));
                    _logger?.LogInformation("停机阶段 {Phase}：{Participant} 完成，耗时 {Elapsed}ms",
                        phase, participant.Name, (long)(DateTime.UtcNow - stepStart).TotalMilliseconds);
                }
                catch (OperationCanceledException) when (budgetToken.IsCancellationRequested && !mustRun)
                {
                    records.Add(new ShutdownStepRecord(participant.Name, phase, DateTime.UtcNow - stepStart, false, "停机总预算耗尽，步骤被截断"));
                    _logger?.LogWarning("停机阶段 {Phase}：{Participant} 在总预算耗尽后被截断", phase, participant.Name);
                }
                catch (Exception ex)
                {
                    records.Add(new ShutdownStepRecord(participant.Name, phase, DateTime.UtcNow - stepStart, false, ex.Message));
                    if (mustRun)
                    {
                        _logger?.LogCritical(ex, "停机阶段 {Phase}：{Participant} 失败（该阶段必须执行，已记录并继续）", phase, participant.Name);
                    }
                    else
                    {
                        _logger?.LogError(ex, "停机阶段 {Phase}：{Participant} 失败，继续后续阶段", phase, participant.Name);
                    }
                }
            }
        }

        var incompleteTasks = new List<string>();
        foreach (var diagnostic in _participants.OfType<IShutdownDiagnosticParticipant>())
        {
            try
            {
                var items = diagnostic.GetIncompleteTasks();
                if (items is { Count: > 0 })
                {
                    incompleteTasks.AddRange(items.Where(x => !string.IsNullOrWhiteSpace(x)));
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "收集停机未完成任务列表失败");
            }
        }

        var timedOut = _budget.IsExpired || records.Any(r => !r.Succeeded && r.Error == "停机总预算耗尽，步骤被截断");
        var report = new ShutdownReport
        {
            Steps = records,
            TimedOut = timedOut,
            IncompleteTasks = incompleteTasks,
            Elapsed = DateTime.UtcNow - startedAt
        };
        if (timedOut || incompleteTasks.Count > 0)
        {
            _logger?.LogWarning(
                "停机流水线结束（超时={TimedOut}）：总耗时 {Elapsed}ms，{Failed} 个步骤失败，未完成任务 {IncompleteCount} 项：{IncompleteTasks}",
                timedOut,
                (long)report.Elapsed.TotalMilliseconds,
                records.Count(r => !r.Succeeded),
                incompleteTasks.Count,
                incompleteTasks.Count > 0 ? string.Join("；", incompleteTasks) : "无");
        }
        else
        {
            _logger?.LogInformation("停机流水线结束：总耗时 {Elapsed}ms，{Failed} 个步骤失败",
                (long)report.Elapsed.TotalMilliseconds, records.Count(r => !r.Succeeded));
        }
        return report;
    }
}
