namespace DataTrace.Contracts.Api;

[ContractVersion(ContractVersions.V1)]
public sealed record AlarmIncidentApiDto(
    long Id,
    string Fingerprint,
    string Kind,
    string Severity,
    string Status,
    int StationId,
    string StationCode,
    string StationName,
    string Title,
    string Message,
    DateTimeOffset FirstTriggeredAt,
    DateTimeOffset LastTriggeredAt,
    int OccurrenceCount,
    string? AcknowledgedBy,
    DateTimeOffset? AcknowledgedAt,
    DateTimeOffset? ResolvedAt,
    DateTimeOffset? ClosedAt,
    string? ClosedBy,
    string? PlcAddress = null,
    string? SourceIp = null);

[ContractVersion(ContractVersions.V1)]
public sealed record AcknowledgeAlarmsApiRequest(
    IReadOnlyList<long> Ids,
    int ExpectedVersion = 0);

[ContractVersion(ContractVersions.V1)]
public sealed record AcknowledgeAlarmsApiResponse(
    int Taken,
    int AlreadyTaken,
    int Missing,
    string? AuditError = null);

[ContractVersion(ContractVersions.V1)]
public sealed record QualityIncidentApiDto(
    long Id,
    string IncidentNumber,
    string Title,
    string StationCode,
    string RecipeCode,
    string Severity,
    string Status,
    string WorkflowStep,
    string? Owner,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DueAt,
    bool IsOverdue,
    int Version,
    int EvidenceCount,
    string? WorkOrderCode = null,
    string? OperatorNotes = null,
    string? AuditDetail = null);

[ContractVersion(ContractVersions.V1)]
public sealed record CreateQualityIncidentApiRequest(
    string MonthKey,
    long RecordId,
    string Title,
    string Description,
    string Severity = "Medium",
    int? StationId = null,
    string? StationCode = null,
    string? RecipeCode = null,
    long? SourceAlarmId = null,
    DateTimeOffset? ScopeFrom = null,
    DateTimeOffset? ScopeTo = null,
    string? Owner = null,
    int ExpectedVersion = 0);

[ContractVersion(ContractVersions.V1)]
public sealed record CloseQualityIncidentApiRequest(
    int ExpectedVersion,
    string ResolutionSummary);

[ContractVersion(ContractVersions.V1)]
public sealed record MesOutboxStatusApiDto(
    int PendingCount,
    int RetryWaitingCount,
    int DeadLetterCount,
    int ManualReviewCount,
    DateTimeOffset? OldestPendingAt,
    DateTimeOffset? LastAttemptAt,
    bool? LastAttemptSucceeded,
    string? LastError,
    DateTimeOffset? LastSuccessAt);
