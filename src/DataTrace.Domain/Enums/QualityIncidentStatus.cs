namespace DataTrace.Domain.Enums;

public enum QualityIncidentStatus
{
    Open,
    InProgress,
    PendingReview,
    Closed
}

public enum QualityIncidentSeverity
{
    Low,
    Medium,
    High,
    Critical
}

public enum QualityEvidencePurpose
{
    Source,
    Affected,
    Verification
}

public enum QualityIncidentActivityKind
{
    Created,
    Assigned,
    ActionRecorded,
    EvidenceLinked,
    SubmittedForReview,
    ReviewRejected,
    Closed,
    Reopened,

    /// <summary>临时措施已记录（隔离/挑选/返工等）。</summary>
    TemporaryMeasuresRecorded,

    /// <summary>根因分类与根因分析已填写。</summary>
    RootCauseAnalyzed,

    /// <summary>纠正措施与计划完成时间已确定。</summary>
    CorrectiveActionsDefined,

    /// <summary>效果验证完成，已关联独立验证记录。</summary>
    EffectivenessVerified,

    /// <summary>超期自动升级。</summary>
    Escalated,

    /// <summary>截止时间调整。</summary>
    DueAtUpdated,

    /// <summary>证据文件已上传并固化哈希。</summary>
    AttachmentAdded
}

/// <summary>
/// 质量异常标准工作流步骤（按处理顺序排列）。
/// 发现异常 → 选择证据 → 接手 → 临时措施 → 根因分析 → 纠正措施 → 效果验证 → 复核 → 关闭。
/// 每个步骤都有明确的必填字段，见 <c>QualityIncidentWorkflow</c>。
/// </summary>
public enum QualityWorkflowStep
{
    /// <summary>发现异常：登记标题、描述、严重度与发现人。</summary>
    Discovered = 0,

    /// <summary>选择证据：至少关联一条源记录或受影响记录。</summary>
    EvidenceSelected = 1,

    /// <summary>接手：确定负责人。</summary>
    Taken = 2,

    /// <summary>临时措施：隔离、挑选、返工、停机等临时处置并写明执行人。</summary>
    TemporaryMeasures = 3,

    /// <summary>根因分析：原因分类与根因分析说明。</summary>
    RootCauseAnalysis = 4,

    /// <summary>纠正措施：纠正措施内容、责任人与计划完成时间。</summary>
    CorrectiveActions = 5,

    /// <summary>效果验证：验证结论与独立验证采集记录。</summary>
    EffectivenessVerification = 6,

    /// <summary>复核：复核意见与通过与退回决定。</summary>
    Review = 7,

    /// <summary>关闭：复核通过后关闭，记录关闭人与关闭原因。</summary>
    Closed = 8
}
