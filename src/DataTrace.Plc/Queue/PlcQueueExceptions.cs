namespace DataTrace.Plc.Queue;

/// <summary>队列层失败的基类，与驱动通讯失败区分：这类问题重试或重连都解决不了。</summary>
public class PlcQueueException : Exception
{
    public PlcQueueException(string message) : base(message)
    {
    }

    public PlcQueueException(string message, Exception inner) : base(message, inner)
    {
    }
}

/// <summary>队列已满且配置为拒绝时抛出，让调用方立即知道过载而不是无限等待。</summary>
public sealed class PlcQueueFullException : PlcQueueException
{
    public PlcQueueFullException(string message) : base(message)
    {
    }
}

/// <summary>请求在队列内等待或执行超过配置的时限。</summary>
public sealed class PlcQueueTimeoutException : PlcQueueException
{
    public PlcQueueTimeoutException(string traceId, TimeSpan timeout)
        : base($"请求 {traceId} 超过 {timeout.TotalMilliseconds:0}ms 未完成")
    {
        TraceId = traceId;
    }

    public string TraceId { get; }
}
