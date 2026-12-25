using DataTrace.Domain.Enums;

namespace DataTrace.Globalization;

/// <summary>
/// 报警级别与报警状态文案。级别按优先级分档，报警类型按原始码映射；
/// 页面只负责颜色与排序，不再各自维护一份中文说法。
/// </summary>
public static class AlarmLabels
{
    public const string Urgent = "紧急";
    public const string High = "高";
    public const string Info = "提示";

    public const string PendingTakeover = "待接手";
    public const string RecoveredPendingTakeover = "已恢复，待接手";
    public const string AcknowledgedNotCleared = "已接手，尚未解除";
    public const string InvestigatingText = "处理中";
    public const string RecoveredPendingClose = "已恢复，待关闭";
    public const string ClosedText = "已关闭";
    public const string SuppressedText = "已抑制";
    public const string EscalatedText = "已升级";

    public const string SeverityCritical = "严重";
    public const string SeverityHigh = "高";
    public const string SeverityInfo = "提示";

    public static string PriorityText(int rank) => rank switch
    {
        3 => Urgent,
        2 => High,
        _ => Info
    };

    public static string IncidentStatusText(bool needsOwner, bool stillActive)
        => needsOwner
            ? stillActive ? PendingTakeover : RecoveredPendingTakeover
            : AcknowledgedNotCleared;

    /// <summary>七态报警生命周期文案：接手、恢复、关闭是三件不同的事。</summary>
    public static string IncidentStatusText(AlarmIncidentState status) => status switch
    {
        AlarmIncidentState.Raised => PendingTakeover,
        AlarmIncidentState.Acknowledged => AcknowledgedNotCleared,
        AlarmIncidentState.Investigating => InvestigatingText,
        AlarmIncidentState.Recovered => RecoveredPendingClose,
        AlarmIncidentState.Closed => ClosedText,
        AlarmIncidentState.Suppressed => SuppressedText,
        AlarmIncidentState.Escalated => EscalatedText,
        _ => status.ToString()
    };

    /// <summary>恢复但还没人接手时仍显示“已恢复，待接手”，其余按七态文案。</summary>
    public static string IncidentStatusText(AlarmIncidentState status, bool needsOwner)
        => status == AlarmIncidentState.Recovered && needsOwner
            ? RecoveredPendingTakeover
            : IncidentStatusText(status);

    public static string SeverityText(AlarmSeverity severity) => severity switch
    {
        AlarmSeverity.Critical => SeverityCritical,
        AlarmSeverity.High => SeverityHigh,
        _ => SeverityInfo
    };

    /// <summary>
    /// 报警类型码（<c>LineAlarmKind</c> 的枚举名）→ 中文名。
    /// 未知值回退原始码，新类型上线时不会显示空白。
    /// </summary>
    public static string LineAlarmKindText(string? kind) => kind switch
    {
        "HeartbeatStale" => "采集心跳",
        "MesBacklog" => "MES 积压",
        "ConsecutiveNg" => "连续不合格",
        "StationFault" => "工站故障",
        "SpoolBacklog" => "补传积压",
        "ConsecutiveProcess" => "连续采集失败",
        "SessionSuperseded" => "托盘被盖掉",
        "ConsecutiveWarning" => "连续预警",
        "ProcessDrift" => "过程漂移",
        "OpenSession" => "在制超时",
        "DiskLow" => "磁盘空间",
        "CollectionOverdue" => "采集逾期",
        "CustomDevice" => "设备报警",
        "QueueBacklog" => "队列容量",
        "DuplicateEventConflict" => "重复事件冲突",
        "MemoryHold" => "内存保护",
        "DualStorageFailure" => "双重存储故障",
        "BackupFailed" => "备份异常",
        "CertificateExpiring" => "证书到期",
        "ClockDrift" => "时钟偏差",
        _ => string.IsNullOrWhiteSpace(kind) ? "-" : kind
    };
}
