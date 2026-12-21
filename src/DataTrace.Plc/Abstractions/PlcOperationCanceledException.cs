namespace DataTrace.Plc.Abstractions;

/// <summary>
/// 取消结果：区分"调用方已经取消"与"底层同步调用是否已退出"。
/// 旧连接未退出前驱动仍保持串行，不能放新请求去抢同一条 socket。
/// </summary>
public enum PlcCancellationOutcome
{
    /// <summary>调用方取消，且底层同步调用已退出（结果/异常已收敛）。</summary>
    UnderlyingExited = 0,

    /// <summary>调用方取消时底层同步调用仍在等待设备，门闩保持占用直到它退出。</summary>
    UnderlyingStillRunning = 1
}

/// <summary>驱动层的取消异常：携带底层同步调用是否已退出的明确状态。</summary>
public sealed class PlcOperationCanceledException : OperationCanceledException
{
    public PlcOperationCanceledException(
        string operation,
        PlcCancellationOutcome outcome,
        CancellationToken cancellationToken)
        : base(BuildMessage(operation, outcome), cancellationToken)
    {
        Operation = operation;
        Outcome = outcome;
    }

    public string Operation { get; }

    public PlcCancellationOutcome Outcome { get; }

    public bool CallerCancelled => true;

    public bool UnderlyingExited => Outcome == PlcCancellationOutcome.UnderlyingExited;

    public bool UnderlyingStillRunning => Outcome == PlcCancellationOutcome.UnderlyingStillRunning;

    private static string BuildMessage(string operation, PlcCancellationOutcome outcome)
        => outcome == PlcCancellationOutcome.UnderlyingStillRunning
            ? $"PLC {operation}已由调用方取消，底层同步通讯仍在等待设备退出"
            : $"PLC {operation}已由调用方取消，底层同步通讯已退出";
}
