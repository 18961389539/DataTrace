using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

public sealed class QualityIncident
{
    public long Id { get; set; }
    public Guid RequestId { get; set; }
    public string IncidentNumber { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public QualityIncidentSeverity Severity { get; set; }
    public QualityIncidentStatus Status { get; set; }
    public int? StationId { get; set; }
    public string StationCode { get; set; } = "";
    public string RecipeCode { get; set; } = "";

    /// <summary>源记录首站锁定的工单稳定标识与快照；质量单沿用同一会话值，不随工单改名/删除变化。</summary>
    public int? WorkOrderId { get; set; }
    public string? WorkOrderCodeSnapshot { get; set; }
    public string? WorkOrderModelSnapshot { get; set; }
    public DateTime? WorkOrderBoundAt { get; set; }

    public long? SourceAlarmId { get; set; }
    public DateTime? ScopeFrom { get; set; }
    public DateTime? ScopeTo { get; set; }
    public string CreatedBy { get; set; } = "";
    public string? Owner { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int Version { get; set; }

    /// <summary>异常单处置截止时间；建单时按严重度自动计算，工程师/管理员可调整。</summary>
    public DateTime? DueAt { get; set; }

    /// <summary>超期升级等级：0 = 正常，1 = 首次超期升级，2 = 严重超期升级。</summary>
    public int EscalationLevel { get; set; }

    /// <summary>最近一次超期自动升级时间。</summary>
    public DateTime? EscalatedAt { get; set; }

    /// <summary>超期升级后的通知/接管目标角色或账号。</summary>
    public string? EscalatedTo { get; set; }

    /// <summary>最近一次到期前提醒时间。</summary>
    public DateTime? LastReminderAt { get; set; }

    /// <summary>主要异常点位名称（由源记录 NG 点位自动提取或根因分析时指定），用于按点位统计根因。</summary>
    public string? PrimaryTagName { get; set; }

    /// <summary>发生班次编码（如 DAY / NIGHT / SHIFT-A），用于按班次统计根因。</summary>
    public string? ShiftCode { get; set; }

    /// <summary>发生班次名称。</summary>
    public string? ShiftName { get; set; }

    // ── 标准工作流（九步）────────────────────────────────────────────
    /// <summary>当前待完成的步骤；已完成的步骤在前。旧行由状态推导（见 QualityIncidentWorkflow.ResolveStep）。</summary>
    public QualityWorkflowStep WorkflowStep { get; set; } = QualityWorkflowStep.Discovered;

    /// <summary>最近一次步骤推进时间。</summary>
    public DateTime? StepUpdatedAt { get; set; }

    /// <summary>临时措施（隔离、挑选、返工、停机等）。</summary>
    public string? TemporaryMeasures { get; set; }
    public DateTime? TemporaryMeasuresAt { get; set; }
    public string? TemporaryMeasuresBy { get; set; }

    /// <summary>根因分类（与结案报表口径一致）。</summary>
    public string? RootCauseCategory { get; set; }
    /// <summary>根因分析说明（原因链、证据、发生机制）。</summary>
    public string? RootCauseAnalysis { get; set; }
    public DateTime? RootCauseAnalyzedAt { get; set; }
    public string? RootCauseAnalyzedBy { get; set; }

    /// <summary>纠正措施（永久性措施）。</summary>
    public string? CorrectiveActions { get; set; }
    /// <summary>纠正措施计划完成时间。</summary>
    public DateTime? CorrectiveActionDueAt { get; set; }
    public DateTime? CorrectiveActionsAt { get; set; }
    public string? CorrectiveActionsBy { get; set; }

    /// <summary>预防措施（防再发与标准化防错）。</summary>
    public string? PreventiveActions { get; set; }

    /// <summary>横向展开说明（同型号、同工站或同类设备排查范围）。</summary>
    public string? HorizontalDeployment { get; set; }
    public DateTime? HorizontalDeploymentDueAt { get; set; }

    /// <summary>效果验证结论。</summary>
    public string? VerificationResult { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string? VerifiedBy { get; set; }
    public DateTime? EffectivenessFollowUpAt { get; set; }
    public string? EffectivenessFollowUpResult { get; set; }

    /// <summary>复核时间与复核人（通过或退回都会记录）。</summary>
    public DateTime? ReviewedAt { get; set; }
    public string? ReviewedBy { get; set; }

    public DateTime? ClosedAt { get; set; }
    public string? ClosedBy { get; set; }
    public string? CloseReason { get; set; }

    /// <summary>质量异常创建时固化的完整现场快照 JSON（产品/托盘/工站/原始记录/当时配方/限值/PLC/曲线/版本/报警/操作员）。</summary>
    public string? SnapshotJson { get; set; }

    public ICollection<QualityIncidentEvidence> Evidence { get; set; } = new List<QualityIncidentEvidence>();
    public ICollection<QualityIncidentActivity> Activities { get; set; } = new List<QualityIncidentActivity>();
    public ICollection<QualityIncidentAttachment> Attachments { get; set; } = new List<QualityIncidentAttachment>();
}
