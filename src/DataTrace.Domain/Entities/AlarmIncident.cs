using System.ComponentModel.DataAnnotations.Schema;
using DataTrace.Domain.Enums;
using DataTrace.Domain.StateMachines;

namespace DataTrace.Domain.Entities;

/// <summary>
/// 一次异常从发生、接手、处理、恢复到关闭（或抑制、升级）的记录。保存在配置库，重启后还在。
/// 状态与时间戳分开保存：接手不等于恢复，恢复也不等于关闭。
/// </summary>
public class AlarmIncident
{
    public long Id { get; set; }

    /// <summary>同一次异常持续期间不变，例如 heartbeat、mes、ng:工站号。</summary>
    public string Key { get; set; } = "";

    public int Kind { get; set; }

    public AlarmSeverity Severity { get; set; }

    public AlarmIncidentState Status { get; set; } = AlarmIncidentState.Raised;

    public string Message { get; set; } = "";

    /// <summary>首次发生时间。</summary>
    public DateTime RaisedAt { get; set; }

    /// <summary>最后一次重复发生时间（去重合并时更新）。</summary>
    public DateTime? LastOccurredAt { get; set; }

    /// <summary>同一去重记录累计发生的次数；旧数据默认 1。</summary>
    public int OccurrenceCount { get; set; } = 1;

    /// <summary>去重依据：报警类型 + 工站 + 点位 + 配方 + 设备 + 业务时间窗。</summary>
    public string? DedupKey { get; set; }

    public DateTime? OccurrenceWindowStart { get; set; }

    public DateTime? OccurrenceWindowEnd { get; set; }

    public int? StationId { get; set; }

    public int? TagDefinitionId { get; set; }

    public string? RecipeCode { get; set; }

    public string? DeviceId { get; set; }

    /// <summary>最近一次发生时的设备状态摘要。</summary>
    public string? DeviceState { get; set; }

    public DateTime? AcknowledgedAt { get; set; }

    public string? AcknowledgedBy { get; set; }

    public DateTime? InvestigatingAt { get; set; }

    public string? InvestigatingBy { get; set; }

    /// <summary>条件恢复时间（沿用旧列名，语义是 RecoveredAt）。</summary>
    public DateTime? ClearedAt { get; set; }

    public DateTime? SuppressedAt { get; set; }

    public string? SuppressedBy { get; set; }

    public string? SuppressReason { get; set; }

    public DateTime? SuppressedUntil { get; set; }

    public DateTime? EscalatedAt { get; set; }

    public string? EscalatedBy { get; set; }

    public string? EscalationReason { get; set; }

    public int EscalationLevel { get; set; }

    public DateTime? ClosedAt { get; set; }

    public string? ClosedBy { get; set; }

    public string? CloseReason { get; set; }

    public string? CollectRecordMonthKey { get; set; }

    public long? CollectRecordId { get; set; }

    public long? QualityIncidentId { get; set; }

    /// <summary>直接上级/根报警事件 Id；为空表示自身是独立报警或聚类根报警。</summary>
    public long? ParentIncidentId { get; set; }

    /// <summary>所属关联组或报警风暴的根报警 Id。</summary>
    public long? RootIncidentId { get; set; }

    /// <summary>是否为所属聚类/风暴的根报警。</summary>
    public bool IsRootCause { get; set; }

    /// <summary>同设备/同工站自动聚类键。</summary>
    public string? ClusterKey { get; set; }

    /// <summary>所属报警风暴批次编号。</summary>
    public long? StormId { get; set; }

    /// <summary>暂挂（抑制）到期自动恢复的时间。</summary>
    public DateTime? AutoResumedAt { get; set; }

    /// <summary>当前领域状态；兼容未显式落 Status 的旧行时按时间戳推导。</summary>
    [NotMapped]
    public AlarmIncidentState LifecycleState => AlarmIncidentTransitions.StateOf(this);
}
