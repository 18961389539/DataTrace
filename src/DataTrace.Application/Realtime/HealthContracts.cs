namespace DataTrace.Application.Realtime;

/// <summary>
/// 统一健康状态。心跳正常不能证明业务在采集 —— 每个子系统独立给出结论，
/// 再汇总为整体状态；<see cref="Blocked"/> / <see cref="Stopped"/> 必须带“是否阻止采集”。
/// </summary>
public enum CollectorHealthState
{
    /// <summary>一切正常。</summary>
    Healthy = 0,

    /// <summary>降级：仍在工作但有隐患（积压、慢、部分失败）。</summary>
    Degraded = 1,

    /// <summary>阻塞：业务被阻止（恢复屏障未过、库不可写、配置未加载）。</summary>
    Blocked = 2,

    /// <summary>恢复中：启动对账或自愈流程进行中。</summary>
    Recovering = 3,

    /// <summary>已停止：进程/线程/采集明确停了。</summary>
    Stopped = 4,

    /// <summary>未知：尚未观测到结果。</summary>
    Unknown = 5
}

/// <summary>需要分开看健康的业务子系统。</summary>
public enum HealthSubsystem
{
    /// <summary>采集器进程存活。</summary>
    Process = 0,

    /// <summary>采集线程/主循环存活。</summary>
    CollectThread = 1,

    /// <summary>PLC 连接正常。</summary>
    PlcConnection = 2,

    /// <summary>工站任务正常（无故障工站、无超时任务）。</summary>
    StationTask = 3,

    /// <summary>数据库可写。</summary>
    Database = 4,

    /// <summary>补传队列正常（无积压告警）。</summary>
    BackfillQueue = 5,

    /// <summary>MES 投递正常（无死信/长时间积压）。</summary>
    MesDelivery = 6,

    /// <summary>配置加载正常。</summary>
    ConfigLoad = 7,

    /// <summary>当前数据是否新鲜。</summary>
    DataFreshness = 8
}

/// <summary>单个子系统的健康结论。</summary>
public sealed record HealthComponentStatus(
    HealthSubsystem Subsystem,
    CollectorHealthState State,
    string Reason,
    DateTime FirstOccurredAt,
    DateTime LastUpdatedAt,
    string? ImpactScope = null,
    string? SuggestedAction = null,
    bool BlocksCollection = false)
{
    public string SubsystemText => Subsystem switch
    {
        HealthSubsystem.Process => "进程存活",
        HealthSubsystem.CollectThread => "采集线程",
        HealthSubsystem.PlcConnection => "PLC 连接",
        HealthSubsystem.StationTask => "工站任务",
        HealthSubsystem.Database => "数据库可写",
        HealthSubsystem.BackfillQueue => "补传队列",
        HealthSubsystem.MesDelivery => "MES 投递",
        HealthSubsystem.ConfigLoad => "配置加载",
        HealthSubsystem.DataFreshness => "数据新鲜",
        _ => Subsystem.ToString()
    };

    public string StateText => HealthStateText.Describe(State);
}

/// <summary>统一健康状态文案。</summary>
public static class HealthStateText
{
    public static string Describe(CollectorHealthState state) => state switch
    {
        CollectorHealthState.Healthy => "Healthy",
        CollectorHealthState.Degraded => "Degraded",
        CollectorHealthState.Blocked => "Blocked",
        CollectorHealthState.Recovering => "Recovering",
        CollectorHealthState.Stopped => "Stopped",
        _ => "Unknown"
    };

    public static string DescribeZh(CollectorHealthState state) => state switch
    {
        CollectorHealthState.Healthy => "正常",
        CollectorHealthState.Degraded => "降级",
        CollectorHealthState.Blocked => "阻塞",
        CollectorHealthState.Recovering => "恢复中",
        CollectorHealthState.Stopped => "已停止",
        _ => "未知"
    };
}

/// <summary>整体健康快照：各子系统结论 + 汇总态。</summary>
public sealed record CollectorHealthSnapshot(
    CollectorHealthState Overall,
    string OverallReason,
    DateTime CheckedAt,
    bool BlocksCollection,
    IReadOnlyList<HealthComponentStatus> Components)
{
    public static CollectorHealthSnapshot Empty(DateTime checkedAt) =>
        new(CollectorHealthState.Unknown, "尚未采集健康样本", checkedAt, false, []);

    /// <summary>按最严重子系统汇总整体态；Blocked/Stopped 优先于 Degraded。</summary>
    public static CollectorHealthSnapshot Build(IReadOnlyList<HealthComponentStatus> components, DateTime checkedAt)
    {
        if (components.Count == 0)
        {
            return Empty(checkedAt);
        }

        var overall = CollectorHealthState.Healthy;
        foreach (var component in components)
        {
            overall = Worse(overall, component.State);
        }

        var blocks = components.Any(c => c.BlocksCollection);
        var worst = components
            .OrderByDescending(c => Severity(c.State))
            .ThenBy(c => c.Subsystem)
            .First();
        var reason = overall == CollectorHealthState.Healthy
            ? "全部子系统正常"
            : $"{worst.SubsystemText}：{worst.Reason}";
        return new CollectorHealthSnapshot(overall, reason, checkedAt, blocks, components);
    }

    private static int Severity(CollectorHealthState state) => state switch
    {
        CollectorHealthState.Stopped => 5,
        CollectorHealthState.Blocked => 4,
        CollectorHealthState.Recovering => 3,
        CollectorHealthState.Degraded => 2,
        CollectorHealthState.Unknown => 1,
        _ => 0
    };

    private static CollectorHealthState Worse(CollectorHealthState a, CollectorHealthState b)
        => Severity(a) >= Severity(b) ? a : b;
}

/// <summary>
/// 健康登记处：各子系统上报自己的结论，汇总为 <see cref="CollectorHealthSnapshot"/>。
/// 心跳与业务就绪分开 —— 进程活着但库不可写时，整体应是 Blocked 而不是 Healthy。
/// </summary>
public interface ICollectorHealthAggregator
{
    CollectorHealthSnapshot Current { get; }
    event Action? Changed;

    /// <summary>上报某子系统当前结论；同一子系统重复上报会覆盖，并保留首次发生时间。</summary>
    void Report(
        HealthSubsystem subsystem,
        CollectorHealthState state,
        string? reason = null,
        string? impactScope = null,
        string? suggestedAction = null,
        bool? blocksCollection = null);
}
