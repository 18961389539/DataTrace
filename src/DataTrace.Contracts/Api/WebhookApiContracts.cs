namespace DataTrace.Contracts.Api;

public static class WebhookEventTypes
{
    public const string AlarmTriggered = "alarm.triggered";
    public const string AlarmAcknowledged = "alarm.acknowledged";
    public const string AlarmResolved = "alarm.resolved";

    public const string QualityIncidentCreated = "quality_incident.created";
    public const string QualityIncidentUpdated = "quality_incident.updated";
    public const string QualityIncidentClosed = "quality_incident.closed";

    public const string MesOutboxSent = "mes.outbox.sent";
    public const string MesOutboxBooked = "mes.outbox.booked";
    public const string MesOutboxAccepted = "mes.outbox.accepted";
    public const string MesOutboxRejected = "mes.outbox.rejected";
    public const string MesOutboxDeadLetter = "mes.outbox.dead_letter";

    public static readonly IReadOnlyList<string> All =
    [
        AlarmTriggered,
        AlarmAcknowledged,
        AlarmResolved,
        QualityIncidentCreated,
        QualityIncidentUpdated,
        QualityIncidentClosed,
        MesOutboxSent,
        MesOutboxBooked,
        MesOutboxAccepted,
        MesOutboxRejected,
        MesOutboxDeadLetter
    ];

    public static bool IsKnown(string? eventType)
        => !string.IsNullOrWhiteSpace(eventType)
           && All.Contains(eventType.Trim(), StringComparer.OrdinalIgnoreCase);
}

[ContractVersion(ContractVersions.V1)]
public sealed record WebhookEnvelope<T>(
    string EventId,
    string EventType,
    string ApiVersion,
    DateTimeOffset OccurredAt,
    string Source,
    T Data);

[ContractVersion(ContractVersions.V1)]
public sealed record WebhookSubscriptionApiDto(
    int Id,
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    bool Enabled,
    int MaxRetries,
    int TimeoutSeconds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastDeliveryAt,
    string? LastDeliveryStatus,
    string? CreatedBy = null);

[ContractVersion(ContractVersions.V1)]
public sealed record CreateWebhookSubscriptionApiRequest(
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    string? Secret = null,
    bool Enabled = true,
    int MaxRetries = 5,
    int TimeoutSeconds = 10);

[ContractVersion(ContractVersions.V1)]
public sealed record UpdateWebhookSubscriptionApiRequest(
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    string? Secret = null,
    bool Enabled = true,
    int MaxRetries = 5,
    int TimeoutSeconds = 10,
    int ExpectedVersion = 0);

[ContractVersion(ContractVersions.V1)]
public sealed record WebhookDeliveryResultApiDto(
    string EventId,
    int SubscriptionId,
    bool Delivered,
    int? StatusCode,
    string? Error);
