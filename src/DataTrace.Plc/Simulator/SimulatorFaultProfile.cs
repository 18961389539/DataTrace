namespace DataTrace.Plc.Simulator;

/// <summary>事件号返回方式：正常推进、停在旧值、或一直重复同一个。</summary>
public enum SimulatorEventIdBehavior
{
    /// <summary>按推进的当前事件号返回。</summary>
    Normal = 0,

    /// <summary>返回上一次的事件号：设备没跟上，上层必须拒绝确认。</summary>
    Stale = 1,

    /// <summary>一直返回同一个事件号：设备重复上报同一事件。</summary>
    Duplicate = 2
}

/// <summary>非法数据的形态。</summary>
public enum SimulatorInvalidDataMode
{
    None = 0,

    /// <summary>响应长度短于请求：上层必须识别为通讯异常，不能当零补齐。</summary>
    ShortFrame = 1,

    /// <summary>读到的字被替换成非法标记值。</summary>
    MarkerWord = 2,

    /// <summary>读到的字全部变成乱码（确定性伪随机模式）。</summary>
    Garbage = 3
}

/// <summary>模拟进程中途退出：不可恢复的致命故障，用于验证持久化与恢复路径。</summary>
public sealed class SimulatorProcessExitException : Exception
{
    public SimulatorProcessExitException(string message) : base(message)
    {
    }
}

/// <summary>
/// 模拟器故障场景。所有开关默认关闭，注入后立即改变模拟器的行为；
/// 需要"跑到第 N 次才出错"时配合 <see cref="VirtualClock"/> 的确定性随机使用。
/// </summary>
public sealed class SimulatorFaultProfile
{
    /// <summary>随机断线概率（0-100），按虚拟时钟的种子决定命中位置。</summary>
    public int RandomDisconnectPercent { get; set; }

    /// <summary>大于 0 时读取按"超时"失败。</summary>
    public TimeSpan ReadTimeout { get; set; }

    /// <summary>大于 0 时连接握手等待该时长后按超时失败。</summary>
    public TimeSpan ConnectTimeout { get; set; }

    /// <summary>指定单个地址读取失败（模拟单点读取失败），地址格式与 PLC 地址一致。</summary>
    public string? SinglePointFailureAddress { get; set; }

    /// <summary>开启后读取未写入过的地址按"地址不存在"失败。</summary>
    public bool FailUnknownAddress { get; set; }

    /// <summary>写入成功但读回校验失败：回写不生效，读回仍是旧值。</summary>
    public bool WriteSucceedsButReadBackFails { get; set; }

    /// <summary>大于 0 时返回该错误码（模拟 PLC 的异常响应）。</summary>
    public int? ErrorCode { get; set; }

    public SimulatorEventIdBehavior EventIdBehavior { get; set; } = SimulatorEventIdBehavior.Normal;

    public SimulatorInvalidDataMode InvalidDataMode { get; set; } = SimulatorInvalidDataMode.None;

    /// <summary>非法标记值，仅在 <see cref="SimulatorInvalidDataMode.MarkerWord"/> 下使用。</summary>
    public ushort InvalidMarkerWord { get; set; } = 0xFFFF;

    /// <summary>写入（响应码回写）失败。</summary>
    public bool FailWriteBack { get; set; }

    /// <summary>模拟进程中途退出：后续所有操作都不可恢复。</summary>
    public bool ExitProcess { get; set; }

    /// <summary>标记"数据库写入失败"场景；由采集层测试消费，不影响 PLC 行为。</summary>
    public bool FailDatabaseWrite { get; set; }

    /// <summary>模拟 PLC 时钟相对于工控机时间的漂移量（正值超前、负值滞后）。</summary>
    public TimeSpan ClockDrift { get; set; }

    /// <summary>冻结 PLC 心跳寄存器，模拟心跳停止/假死。</summary>
    public bool FreezeHeartbeat { get; set; }

    /// <summary>模拟网络额外往返延迟。</summary>
    public TimeSpan SimulatedNetworkLatency { get; set; }

    public bool IsClean => RandomDisconnectPercent == 0
        && ReadTimeout <= TimeSpan.Zero
        && ConnectTimeout <= TimeSpan.Zero
        && string.IsNullOrWhiteSpace(SinglePointFailureAddress)
        && !FailUnknownAddress
        && !WriteSucceedsButReadBackFails
        && ErrorCode is null
        && EventIdBehavior == SimulatorEventIdBehavior.Normal
        && InvalidDataMode == SimulatorInvalidDataMode.None
        && !FailWriteBack
        && !ExitProcess
        && !FailDatabaseWrite
        && ClockDrift == TimeSpan.Zero
        && !FreezeHeartbeat
        && SimulatedNetworkLatency <= TimeSpan.Zero;
}
