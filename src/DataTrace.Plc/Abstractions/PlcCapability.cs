namespace DataTrace.Plc.Abstractions;

/// <summary>
/// 统一 PLC 能力位。驱动按"实际能做什么"声明，调用方通过守卫查询，
/// 缺失能力必须得到 <see cref="PlcCapabilityNotSupportedException"/>，而不是空引用或运行时异常。
/// </summary>
/// <remarks>
/// 位标志可以组合：一次调用需要多个能力时用 <c>(caps &amp; required) == required</c> 判定。
/// 数值落库/跨进程传递时依赖顺序稳定，新增能力请追加在高位，不要插入或重排。
/// </remarks>
[Flags]
public enum PlcCapability
{
    None = 0,
    ReadWord = 1 << 0,
    ReadBit = 1 << 1,
    ReadString = 1 << 2,
    BatchRead = 1 << 3,
    WriteWord = 1 << 4,
    WriteBit = 1 << 5,
    WriteConfirmation = 1 << 6,
    EventId = 1 << 7,
    Transaction = 1 << 8
}

public static class PlcCapabilityNames
{
    /// <summary>给日志/异常用的稳定中文名，避免各处自己拼字符串。</summary>
    public static string Name(this PlcCapability capability) => capability switch
    {
        PlcCapability.ReadWord => "读取字",
        PlcCapability.ReadBit => "读取位",
        PlcCapability.ReadString => "读取字符串",
        PlcCapability.BatchRead => "批量读取",
        PlcCapability.WriteWord => "写入字",
        PlcCapability.WriteBit => "写入位",
        PlcCapability.WriteConfirmation => "写入确认",
        PlcCapability.EventId => "事件号支持",
        PlcCapability.Transaction => "事务/序列号支持",
        PlcCapability.None => "无",
        _ => capability.ToString()
    };

    /// <summary>把组合位展开成可读列表，例如"读取位、写入位"。</summary>
    public static string Describe(this PlcCapability capability)
    {
        if (capability == PlcCapability.None)
        {
            return PlcCapability.None.Name();
        }

        var parts = Enum.GetValues<PlcCapability>()
            .Where(flag => flag != PlcCapability.None && capability.HasFlag(flag))
            .Select(flag => flag.Name());
        return string.Join("、", parts);
    }
}
