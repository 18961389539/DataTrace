namespace DataTrace.Plc.Queue;

/// <summary>
/// 单连接队列的容量、时限与调度参数。每个连接应持有自己的实例，互不共享配额与计数。
/// </summary>
public sealed record PlcQueueOptions
{
    /// <summary>连接标识，仅用于追踪与遥测，不参与调度。</summary>
    public int ConnectionId { get; init; }

    /// <summary>每个优先级通道的最大待处理请求数。</summary>
    public int MaxQueueLength { get; init; } = 256;

    /// <summary>请求从入队到完成的整体时限；null 时使用 10 秒。</summary>
    public TimeSpan? DefaultTimeout { get; init; }

    /// <summary>
    /// 连接断开时单次重连尝试之间的间隔（每次请求内最多试 3 次）。
    /// 每条连接各配各的：慢速设备可以把间隔拉长，测试与模拟器可以缩短到毫秒级。
    /// </summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>true 时队列满立即报错；默认 false 等待空位，保持既有调用方的背压语义。</summary>
    public bool RejectWhenFull { get; init; }

    public int HighPriorityQuota { get; init; } = 4;
    public int NormalPriorityQuota { get; init; } = 2;
    public int LowPriorityQuota { get; init; } = 1;

    /// <summary>请求级遥测保留条数。</summary>
    public int TelemetryCapacity { get; init; } = 200;

    public TimeSpan EffectiveTimeout => DefaultTimeout ?? TimeSpan.FromSeconds(10);

    public int QuotaOf(PlcQueuePriority priority) => priority switch
    {
        PlcQueuePriority.High => HighPriorityQuota,
        PlcQueuePriority.Normal => NormalPriorityQuota,
        PlcQueuePriority.Low => LowPriorityQuota,
        _ => throw new ArgumentOutOfRangeException(nameof(priority), priority, "未知优先级")
    };

    public void Validate()
    {
        if (MaxQueueLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxQueueLength), MaxQueueLength, "队列长度须大于 0");
        }

        if (EffectiveTimeout <= TimeSpan.Zero && EffectiveTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(DefaultTimeout), DefaultTimeout, "超时须大于 0");
        }

        if (ReconnectDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ReconnectDelay), ReconnectDelay, "重连间隔不能为负");
        }

        if (HighPriorityQuota <= 0 || NormalPriorityQuota <= 0 || LowPriorityQuota <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(HighPriorityQuota), "各优先级配额须大于 0");
        }

        if (TelemetryCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(TelemetryCapacity), TelemetryCapacity, "遥测容量须大于 0");
        }
    }
}
