namespace DataTrace.Plc.Abstractions;

/// <summary>
/// PLC 驱动失败的基类。<see cref="PlcCapabilityNotSupportedException"/> 继承它，
/// 既保留既有 catch 的兼容性，又能被单独识别为"配置问题"而非通讯故障。
/// </summary>
public class PlcDriverException : Exception
{
    public PlcDriverException(string message) : base(message)
    {
    }

    public PlcDriverException(string message, Exception inner) : base(message, inner)
    {
    }
}
