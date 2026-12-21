namespace DataTrace.Plc.Abstractions;

/// <summary>驱动级诊断：连接与读写耗时分开，取消时能看出底层同步调用是否已退出。</summary>
public interface IPlcDriverDiagnostics
{
    long LastConnectElapsedMs { get; }
    long LastReadElapsedMs { get; }
    long LastWriteElapsedMs { get; }

    /// <summary>旧连接上是否仍有底层同步调用未退出（期间新请求必须继续串行等待）。</summary>
    bool HasPendingUnderlyingOperation { get; }

    PlcCancellationOutcome? LastCancellationOutcome { get; }
}
