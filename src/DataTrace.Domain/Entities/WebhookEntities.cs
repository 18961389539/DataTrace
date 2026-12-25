namespace DataTrace.Domain.Entities;

public sealed class WebhookSubscription
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string TargetUrl { get; set; } = "";
    public string EventTypes { get; set; } = "";
    public string? Secret { get; set; }
    public bool Enabled { get; set; } = true;
    public int MaxRetries { get; set; } = 5;
    public int TimeoutSeconds { get; set; } = 10;
    public int Version { get; set; } = 1;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? LastDeliveryAt { get; set; }
    public string? LastDeliveryStatus { get; set; }
}

public sealed class WebhookDeliveryOutbox
{
    public long Id { get; set; }
    public string EventId { get; set; } = "";
    public int SubscriptionId { get; set; }
    public string EventType { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    public string Status { get; set; } = WebhookDeliveryStatuses.Pending;
    public int AttemptCount { get; set; }
    public int MaxRetries { get; set; } = 5;
    public DateTime CreatedAt { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public int? LastStatusCode { get; set; }
    public string? LastError { get; set; }
    public DateTime? DeliveredAt { get; set; }
}

public static class WebhookDeliveryStatuses
{
    public const string Pending = "Pending";
    public const string RetryWaiting = "RetryWaiting";
    public const string Delivered = "Delivered";
    public const string DeadLetter = "DeadLetter";
}
