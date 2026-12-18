namespace DataTrace.Plc.Queue;

/// <summary>请求优先级。数值越大越优先，调度时仍受配额约束，低优先级不会被饿死。</summary>
public enum PlcQueuePriority
{
    Low = 0,
    Normal = 1,
    High = 2
}
