using DataTrace.Application.Realtime;

namespace DataTrace.Infrastructure.Realtime;

/// <summary>
/// 健康登记处：各子系统上报结论，汇总为 <see cref="CollectorHealthSnapshot"/>。
/// 心跳与业务就绪分开 —— 进程活着但库不可写时整体是 Blocked，不是 Healthy。
/// </summary>
public sealed class CollectorHealthAggregator : ICollectorHealthAggregator
{
    private readonly object _gate = new();
    private readonly Dictionary<HealthSubsystem, HealthComponentStatus> _components = new();
    private CollectorHealthSnapshot _current = CollectorHealthSnapshot.Empty(DateTime.Now);

    public CollectorHealthSnapshot Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event Action? Changed;

    public void Report(
        HealthSubsystem subsystem,
        CollectorHealthState state,
        string? reason = null,
        string? impactScope = null,
        string? suggestedAction = null,
        bool? blocksCollection = null)
    {
        var now = DateTime.Now;
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? DefaultReason(state) : reason.Trim();
        var blocks = blocksCollection ?? state is CollectorHealthState.Blocked or CollectorHealthState.Stopped;

        lock (_gate)
        {
            var firstOccurred = _components.TryGetValue(subsystem, out var previous)
                && previous.State == state
                && string.Equals(previous.Reason, normalizedReason, StringComparison.Ordinal)
                    ? previous.FirstOccurredAt
                    : now;

            _components[subsystem] = new HealthComponentStatus(
                subsystem,
                state,
                normalizedReason,
                firstOccurred,
                now,
                impactScope,
                suggestedAction,
                blocks);

            _current = CollectorHealthSnapshot.Build(_components.Values.OrderBy(x => x.Subsystem).ToList(), now);
        }

        Changed?.Invoke();
    }

    private static string DefaultReason(CollectorHealthState state) => state switch
    {
        CollectorHealthState.Healthy => "正常",
        CollectorHealthState.Degraded => "存在降级因素",
        CollectorHealthState.Blocked => "业务被阻止",
        CollectorHealthState.Recovering => "恢复流程进行中",
        CollectorHealthState.Stopped => "已停止",
        _ => "尚未观测"
    };
}
