using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Application.Runtime;

namespace DataTrace.Application.Quality;

public sealed record QualityIncidentActor(string UserName, IReadOnlyCollection<string> Roles)
{
    public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
}

public interface IQualityIncidentActorProvider
{
    Task<QualityIncidentActor> GetCurrentAsync(CancellationToken cancellationToken = default);
}

public sealed class QualityIncidentQuery
{
    public QualityIncidentStatus? Status { get; init; }
    public QualityIncidentSeverity? Severity { get; init; }
    public int? StationId { get; init; }
    public int? WorkOrderId { get; init; }
    public string? WorkOrderCode { get; init; }
    public string? Owner { get; init; }
    public string? Keyword { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 25;
}

public sealed class QualityIncidentListItem
{
    public long Id { get; init; }
    public required string IncidentNumber { get; init; }
    public required string Title { get; init; }
    public required string StationCode { get; init; }
    public required string RecipeCode { get; init; }
    public QualityIncidentSeverity Severity { get; init; }
    public QualityIncidentStatus Status { get; init; }
    public string? Owner { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public int Version { get; init; }
    public int EvidenceCount { get; init; }

    /// <summary>当前待完成的工作流步骤（旧行按状态推导）。</summary>
    public QualityWorkflowStep WorkflowStep { get; init; } = QualityWorkflowStep.Discovered;

    /// <summary>按严重度计算的处置时限；已关闭为空。</summary>
    public DateTime? DueAt { get; init; }

    /// <summary>已超过处置时限（仅未关闭单）。</summary>
    public bool IsOverdue { get; init; }

    /// <summary>距处置时限不足 2 小时或已超时（仅未关闭单）。</summary>
    public bool IsNearTimeout { get; init; }

    /// <summary>超期自动升级等级（0 = 正常，>=1 = 已升级）。</summary>
    public int EscalationLevel { get; init; }

    public DateTime? EscalatedAt { get; init; }
    public string? EscalatedTo { get; init; }
    public string? PrimaryTagName { get; init; }
    public string? ShiftCode { get; init; }
    public string? ShiftName { get; init; }
    public int? WorkOrderId { get; init; }
    public string? WorkOrderCodeSnapshot { get; init; }
    public string? WorkOrderModelSnapshot { get; init; }
}

public sealed class QualityIncidentListResult
{
    public required IReadOnlyList<QualityIncidentListItem> Items { get; init; }
    public required int Total { get; init; }
}

public sealed class QualityIncidentDetails
{
    public required QualityIncident Incident { get; init; }
    public required IReadOnlyList<QualityIncidentEvidence> Evidence { get; init; }
    public required IReadOnlyList<QualityIncidentActivity> Activities { get; init; }
    public IReadOnlyList<QualityIncidentAttachment> Attachments { get; init; } = [];
}

public sealed class CreateQualityIncidentRequest
{
    public required Guid RequestId { get; init; }
    public required string MonthKey { get; init; }
    public long RecordId { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public QualityIncidentSeverity Severity { get; init; } = QualityIncidentSeverity.Medium;
    public int? StationId { get; init; }
    public string? StationCode { get; init; }
    public string? RecipeCode { get; init; }
    public long? SourceAlarmId { get; init; }
    public DateTime? ScopeFrom { get; init; }
    public DateTime? ScopeTo { get; init; }
    public string? Owner { get; init; }
    public DateTime? DueAt { get; init; }
    public string? PrimaryTagName { get; init; }
    public string? ShiftCode { get; init; }
    public string? ShiftName { get; init; }
}

public sealed class QualityIncidentActionCommand
{
    public required string ActionTaken { get; init; }
    public string? Comment { get; init; }
}

public sealed class QualityIncidentReviewSubmission
{
    public required string CauseCategory { get; init; }
    public required string ActionTaken { get; init; }
    public required string VerificationResult { get; init; }
    public required string MonthKey { get; init; }
    public long RecordId { get; init; }
}

public sealed class QualityIncidentReviewCommand
{
    public bool Approved { get; init; }
    public required string Comment { get; init; }
    /// <summary>通过并关闭时必填的关闭验证结论；退回处理中时可留空。</summary>
    public string? VerificationResult { get; init; }
}

/// <summary>采集记录 / 流水号反查到的质量异常单摘要，用于查询列表与明细深链。</summary>
public sealed class QualityIncidentLinkRef
{
    public long Id { get; init; }
    public required string IncidentNumber { get; init; }
    public required string Title { get; init; }
    public QualityIncidentStatus Status { get; init; }
}

public sealed class QualityIncidentClosedReportQuery
{
    public DateTime? ClosedFrom { get; init; }
    public DateTime? ClosedTo { get; init; }
    public int? StationId { get; init; }
    public string? Keyword { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 50;
}

/// <summary>已关闭异常单的结案报表行：带原因分类、措施、验证与复核结论。</summary>
public sealed class QualityIncidentClosedReportItem
{
    public long Id { get; init; }
    public required string IncidentNumber { get; init; }
    public required string Title { get; init; }
    public QualityIncidentSeverity Severity { get; init; }
    public required string StationCode { get; init; }
    public required string RecipeCode { get; init; }
    public string? Owner { get; init; }
    public required string CreatedBy { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime ClosedAt { get; init; }
    public required string ClosedBy { get; init; }
    public string? CauseCategory { get; init; }
    public string? ActionTaken { get; init; }
    public string? VerificationResult { get; init; }
    public string? ReviewComment { get; init; }
    public string? SourceSerialNo { get; init; }
    public string? SourcePalletCode { get; init; }
    public int EvidenceCount { get; init; }
    public int AttachmentCount { get; init; }
    public double DurationHours { get; init; }
    public DateTime? DueAt { get; init; }
    public int EscalationLevel { get; init; }
    public bool WasEscalated => EscalationLevel > 0;
    public string? PrimaryTagName { get; init; }
    public string? ShiftCode { get; init; }
    public string? ShiftName { get; init; }
    public string? TemporaryMeasures { get; init; }
    public string? TemporaryMeasuresBy { get; init; }
    public DateTime? TemporaryMeasuresAt { get; init; }
    public string? RootCauseAnalysis { get; init; }
    public string? RootCauseAnalyzedBy { get; init; }
    public DateTime? RootCauseAnalyzedAt { get; init; }
    public string? CorrectiveActions { get; init; }
    public DateTime? CorrectiveActionDueAt { get; init; }
    public string? CorrectiveActionsBy { get; init; }
    public DateTime? CorrectiveActionsAt { get; init; }
    public string? PreventiveActions { get; init; }
    public string? HorizontalDeployment { get; init; }
    public string? VerifiedBy { get; init; }
    public DateTime? VerifiedAt { get; init; }
    public string? VerificationSerialNo { get; init; }
    public string? ReviewedBy { get; init; }
    public DateTime? ReviewedAt { get; init; }
    public IReadOnlyList<QualityClosedReportTraceStep> TraceSteps { get; init; } = [];
}

public sealed record QualityClosedReportTraceStep(
    DateTime At,
    string Kind,
    string Actor,
    string Summary);

public sealed record QualityIncidentAttachmentUpload(
    string FileName,
    string ContentType,
    byte[] Content,
    string SourceType,
    string? SourceReference,
    QualityWorkflowStep WorkflowStep);

public sealed record QualityIncidentAttachmentVerification(
    long AttachmentId,
    string FileName,
    string ExpectedSha256,
    string? ActualSha256,
    bool FileExists,
    bool IsIntact);

public sealed record QualityRootCauseStatsQuery(
    DateTime? From = null,
    DateTime? To = null,
    int? StationId = null,
    string? RecipeCode = null,
    bool ClosedOnly = false);

public sealed record QualityRootCauseDimensionStat(
    string Key,
    string Label,
    string TopCauseCategory,
    int TotalIncidents,
    int ClosedIncidents,
    double AverageDurationHours,
    IReadOnlyDictionary<string, int> CauseCounts);

public sealed record QualityRootCauseStatsResult(
    int TotalIncidents,
    IReadOnlyList<QualityRootCauseDimensionStat> ByStation,
    IReadOnlyList<QualityRootCauseDimensionStat> ByRecipe,
    IReadOnlyList<QualityRootCauseDimensionStat> ByTag,
    IReadOnlyList<QualityRootCauseDimensionStat> ByShift);

public sealed class QualityIncidentClosedReportResult
{
    public required IReadOnlyList<QualityIncidentClosedReportItem> Items { get; init; }
    public required int Total { get; init; }
    public double AverageDurationHours { get; init; }
    public required IReadOnlyDictionary<string, int> CauseCategoryCounts { get; init; }
    public required IReadOnlyDictionary<QualityIncidentSeverity, int> SeverityCounts { get; init; }
}

public class QualityIncidentOperationException(string message) : InvalidOperationException(message);

public sealed class QualityIncidentConflictException(string message) : QualityIncidentOperationException(message);

public interface IQualityIncidentService
{
    Task<QualityIncidentListResult> ListAsync(QualityIncidentQuery query, CancellationToken cancellationToken = default);
    Task<QualityIncidentDetails?> GetAsync(long id, CancellationToken cancellationToken = default);
    Task<CollectQueryResult> SearchAffectedCandidatesAsync(long id, int skip = 0, int take = 50, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按月库+记录 Id 反查关联异常单。键格式为 <c>{monthKey}:{recordId}</c>。
    /// 同一记录多单时优先未关闭、再按最近更新。
    /// </summary>
    Task<IReadOnlyDictionary<string, QualityIncidentLinkRef>> FindLinksByRecordKeysAsync(
        IReadOnlyList<(string MonthKey, long RecordId)> keys,
        CancellationToken cancellationToken = default);

    /// <summary>按流水号反查关联异常单；同一流水号多单时优先未关闭、再按最近更新。</summary>
    Task<IReadOnlyDictionary<string, QualityIncidentLinkRef>> FindLinksBySerialNosAsync(
        IReadOnlyList<string> serialNos,
        CancellationToken cancellationToken = default);

    Task<QualityIncidentClosedReportResult> ListClosedReportAsync(
        QualityIncidentClosedReportQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 完成标准工作流中的当前步骤并推进到下一步；必填字段缺失、步骤顺序不符或角色不足时抛出
    /// <see cref="QualityIncidentOperationException"/>，版本过期抛出 <see cref="QualityIncidentConflictException"/>。
    /// </summary>
    Task<QualityIncidentStepResult> CompleteStepAsync(
        long id,
        QualityIncidentStepCommand command,
        int expectedVersion,
        QualityIncidentActor actor,
        CancellationToken cancellationToken = default);

    /// <summary>工作台：我的待办、待接手、待复核、即将超时、重复发生、同一工站/同一配方高频异常的计数与列表。</summary>
    Task<QualityIncidentWorkbenchResult> GetWorkbenchAsync(
        QualityIncidentWorkbenchQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>质量异常 → 查看相关报警：源报警、已回填 QualityIncidentId 的报警，以及同工站同时间窗的质量类报警。</summary>
    Task<IReadOnlyList<QualityIncidentRelatedAlarm>> GetRelatedAlarmsAsync(
        long id,
        CancellationToken cancellationToken = default);

    Task<long> CreateAsync(CreateQualityIncidentRequest request, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task TakeAsync(long id, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task AssignAsync(long id, string owner, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task LinkEvidenceAsync(long id, string monthKey, long recordId, QualityEvidencePurpose purpose, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task AddWorkNoteAsync(long id, QualityIncidentActionCommand command, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task SubmitForReviewAsync(long id, QualityIncidentReviewSubmission command, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task ReviewAsync(long id, QualityIncidentReviewCommand command, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task ReopenAsync(long id, string reason, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task UpdateDueAtAsync(long id, DateTime dueAt, string reason, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task<QualityIncidentAttachment> AddAttachmentAsync(long id, QualityIncidentAttachmentUpload upload, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default);
    Task<(QualityIncidentAttachment Attachment, byte[] Content)> GetAttachmentContentAsync(long incidentId, long attachmentId, CancellationToken cancellationToken = default);
    Task<QualityIncidentAttachmentVerification> VerifyAttachmentAsync(long incidentId, long attachmentId, CancellationToken cancellationToken = default);
    Task<int> EscalateOverdueAsync(DateTime? now = null, CancellationToken cancellationToken = default);
    Task<QualityRootCauseStatsResult> GetRootCauseStatsAsync(QualityRootCauseStatsQuery query, CancellationToken cancellationToken = default);
}
