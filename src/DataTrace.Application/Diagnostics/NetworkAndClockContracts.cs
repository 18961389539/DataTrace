using DataTrace.Plc.Diagnostics;

namespace DataTrace.Application.Diagnostics;

/// <summary>故障归因域：明确区分网络故障、PLC 故障与应用故障。</summary>
public enum FaultDomain
{
    Healthy = 0,
    Network = 1,
    Plc = 2,
    Application = 3
}

/// <summary>现场网络与时钟诊断阈值配置。</summary>
public sealed record NetworkAndClockDiagnosticOptions
{
    /// <summary>Ping/TCP 延迟提前预警绝对阈值（ms）。</summary>
    public double LatencyWarningMs { get; init; } = 30;

    /// <summary>延迟相对基线放大倍数预警阈值。</summary>
    public double LatencyDegradationRatio { get; init; } = 2.0;

    /// <summary>延迟相对基线至少增加的毫秒数，避免 1ms → 2ms 误报。</summary>
    public double LatencyDegradationMinDeltaMs { get; init; } = 15;

    /// <summary>PLC 读取耗时 P95 提前预警阈值（ms）。</summary>
    public double ReadP95WarningMs { get; init; } = 150;

    /// <summary>丢包率判定网络异常阈值（0–1）。</summary>
    public double PacketLossFaultThreshold { get; init; } = 0.05;

    /// <summary>PLC 与服务器时钟偏差报警阈值（秒）。</summary>
    public double ClockDriftAlarmSeconds { get; init; } = 5.0;

    /// <summary>工控机 NTP 偏差报警阈值（毫秒）。</summary>
    public double NtpDriftAlarmMs { get; init; } = 2000.0;

    /// <summary>DB 写入 P95 判定应用故障阈值（ms）。</summary>
    public double DbWriteP95FaultMs { get; init; } = 1000.0;

    public static NetworkAndClockDiagnosticOptions Default { get; } = new();
}

/// <summary>工控机/服务器 NTP 同步状态。</summary>
public sealed record NtpStatusSnapshot(
    bool IsAvailable,
    bool IsSynchronized,
    string TimeSource,
    double? OffsetMs,
    int? Stratum,
    DateTime? LastSyncAt,
    string StatusMessage,
    DateTime CheckedAt)
{
    public static NtpStatusSnapshot Unknown { get; } = new(
        false, false, "未检测", null, null, null, "尚未执行 NTP 检测", DateTime.MinValue);
}

/// <summary>24 小时网络与时钟事件时间线条目。</summary>
public sealed record NetworkTimelineEvent(
    DateTime At,
    int PlcConnectionId,
    string PlcName,
    string EventType,
    string Detail);

/// <summary>单台 PLC 的现场网络与时钟诊断视图。</summary>
public sealed record PlcNetworkClockDiagnosticView(
    int PlcConnectionId,
    string Name,
    string Host,
    int Port,
    string? SwitchPortRemark,
    bool Connected,
    double? PingLastMs,
    double? PingAvgMs,
    double? PingP95Ms,
    double? TcpLastMs,
    double? TcpAvgMs,
    double? TcpP95Ms,
    double PacketLossRate,
    int RetryCount,
    int DisconnectCount,
    int ReconnectCount,
    double ReadP95Ms,
    double ReadP99Ms,
    double FailureRate,
    DateTime? PlcTime,
    DateTime? ServerTime,
    double? ClockOffsetSeconds,
    PlcClockReadStatus ClockStatus,
    string ClockSourceDescription,
    string? ClockError,
    bool LatencyPreWarning,
    string? LatencyPreWarningReason,
    bool ClockDriftAlarm,
    FaultDomain FaultDomain,
    string FaultReason,
    DateTime? LastProbeAt);

/// <summary>整线三域故障归因结论。</summary>
public sealed record FaultDomainClassification(
    FaultDomain PrimaryDomain,
    string Summary,
    IReadOnlyList<string> Evidence,
    bool HasLatencyPreWarning,
    IReadOnlyList<string> PreWarningDetails)
{
    public static FaultDomainClassification Healthy { get; } = new(
        FaultDomain.Healthy,
        "网络、PLC 与应用处理均处于正常范围。",
        [],
        false,
        []);
}

/// <summary>诊断页消费的现场网络与时钟快照。</summary>
public sealed record NetworkAndClockSnapshot(
    DateTime GeneratedAt,
    NtpStatusSnapshot Ntp,
    IReadOnlyList<PlcNetworkClockDiagnosticView> Plcs,
    IReadOnlyList<NetworkTimelineEvent> Timeline24h,
    FaultDomainClassification Classification)
{
    public static NetworkAndClockSnapshot Empty { get; } = new(
        DateTime.MinValue,
        NtpStatusSnapshot.Unknown,
        [],
        [],
        FaultDomainClassification.Healthy);
}

/// <summary>诊断页与报告导出读取现场网络与时钟快照的只读接口。</summary>
public interface INetworkAndClockDiagnosticsStore
{
    NetworkAndClockSnapshot GetSnapshot();
}
