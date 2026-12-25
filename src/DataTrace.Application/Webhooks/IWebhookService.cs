namespace DataTrace.Application.Webhooks;

public sealed record WebhookSubscriptionSummary(
    int Id,
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    bool Enabled,
    int MaxRetries,
    int TimeoutSeconds,
    int Version,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? LastDeliveryAt,
    string? LastDeliveryStatus,
    string? CreatedBy);

public sealed record CreateWebhookSubscriptionCommand(
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    string? Secret,
    bool Enabled = true,
    int MaxRetries = 5,
    int TimeoutSeconds = 10);

public sealed record UpdateWebhookSubscriptionCommand(
    string Name,
    string TargetUrl,
    IReadOnlyList<string> EventTypes,
    string? Secret,
    bool Enabled,
    int MaxRetries,
    int TimeoutSeconds,
    int ExpectedVersion);

public sealed record WebhookOutboxDispatchItem(
    long OutboxId,
    string EventId,
    int SubscriptionId,
    string TargetUrl,
    string? Secret,
    int TimeoutSeconds,
    string EventType,
    string PayloadJson,
    int AttemptCount,
    int MaxRetries);

public interface IWebhookSubscriptionStore
{
    Task<IReadOnlyList<WebhookSubscriptionSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<WebhookSubscriptionSummary?> GetAsync(int id, CancellationToken cancellationToken = default);
    Task<WebhookSubscriptionSummary> CreateAsync(CreateWebhookSubscriptionCommand command, string actor, CancellationToken cancellationToken = default);
    Task<WebhookSubscriptionSummary?> UpdateAsync(int id, UpdateWebhookSubscriptionCommand command, string actor, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(int id, int expectedVersion, string actor, CancellationToken cancellationToken = default);
}

public interface IWebhookEventPublisher
{
    Task<int> PublishAsync<T>(string eventType, T payload, CancellationToken cancellationToken = default);
}

public interface IWebhookOutboxStore
{
    Task<IReadOnlyList<WebhookOutboxDispatchItem>> DequeueDueAsync(int batchSize, CancellationToken cancellationToken = default);
    Task MarkDeliveredAsync(long outboxId, int subscriptionId, int statusCode, CancellationToken cancellationToken = default);
    Task MarkFailedAsync(
        long outboxId,
        int subscriptionId,
        int? statusCode,
        string error,
        DateTime nextAttemptAt,
        bool deadLetter,
        CancellationToken cancellationToken = default);
}
