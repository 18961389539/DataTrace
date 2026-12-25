namespace DataTrace.Domain.Enums;

/// <summary>数据质量中心异常类型（11 类）。</summary>
public enum DataQualityIssueKind
{
    /// <summary>缺失采集：期望工序未采集或存在未落库缺口。</summary>
    MissingCollection = 0,
    /// <summary>重复采集：同会话同工站非返工重复采集或事件号重复。</summary>
    DuplicateCollection = 1,
    /// <summary>乱序采集：同会话内后道工站触发时间早于前道工站。</summary>
    OutOfOrderCollection = 2,
    /// <summary>时间回拨：同工站连续触发时间倒退或完成时间早于触发时间。</summary>
    TimeRollback = 3,
    /// <summary>PLC 时钟偏差：PLC 设备时钟与服务器 UTC 时钟偏差超限。</summary>
    PlcClockSkew = 4,
    /// <summary>单位不一致：采集点位单位快照与当前配置或近期样本不一致。</summary>
    UnitInconsistency = 5,
    /// <summary>点位类型变化：采集点位数据类型与当前配置或近期样本不一致。</summary>
    TagDataTypeChanged = 6,
    /// <summary>流水号重复：同一流水号跨多个非返工会话出现。</summary>
    DuplicateSerialNo = 7,
    /// <summary>托盘链断裂：孤立采集记录、托盘码缺失、活动索引失步或会话长期未闭环。</summary>
    BrokenPalletChain = 8,
    /// <summary>曲线文件丢失：曲线记录路径为空或磁盘曲线文件缺失/损坏。</summary>
    MissingCurveFile = 9,
    /// <summary>MES 状态和本地状态不一致：本地已闭环缺出站记录或出站状态异常/孤儿出站。</summary>
    MesLocalStateMismatch = 10
}

public enum DataQualityIssueStatus
{
    Open = 0,
    Quarantined = 1,
    Repaired = 2,
    Ignored = 3
}

public enum DataQualitySeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
    Critical = 3
}

public enum DataQualityScoreScope
{
    Line = 0,
    Station = 1
}
