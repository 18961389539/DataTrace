using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Webhooks;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using DataTrace.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class WebhookStore(
    IDbContextFactory<ConfigDbContext> dbFactory,
    IAuditLogger? audit = null)
    : IWebhookSubscriptionStore, IWebhookEventPublisher, IWebhookOutboxStore
{
    public async Task<IReadOnlyList<WebhookSubscriptionSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.WebhookSubscriptions.AsNoTracking()
            .OrderBy(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToSummary).ToList();
    }

    public async Task<WebhookSubscriptionSummary?> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.WebhookSubscriptions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        return row is null ? null : ToSummary(row);
    }

    public async Task<WebhookSubscriptionSummary> CreateAsync(
        CreateWebhookSubscriptionCommand command,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ValidateCommand(command.Name, command.TargetUrl, command.EventTypes);
        var now = DateTime.Now;
        var entity = new WebhookSubscription
        {
            Name = command.Name.Trim(),
            TargetUrl = command.TargetUrl.Trim(),
            EventTypes = string.Join(',', NormalizeEventTypes(command.EventTypes)),
            Secret = string.IsNullOrWhiteSpace(command.Secret) ? null : command.Secret.Trim(),
            Enabled = command.Enabled,
            MaxRetries = Math.Clamp(command.MaxRetries, 0, 10),
            TimeoutSeconds = Math.Clamp(command.TimeoutSeconds, 1, 60),
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = actor
        };

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.WebhookSubscriptions.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (audit is not null)
        {
            await audit.WriteAsync(
                actor,
                "webhook.subscription.created",
                "WebhookSubscription",
                entity.Id.ToString(),
                null,
                JsonSerializer.Serialize(new { entity.Name, entity.TargetUrl, entity.EventTypes, entity.Enabled }),
                cancellationToken,
                source: "API").ConfigureAwait(false);
        }

        return ToSummary(entity);
    }

    public async Task<WebhookSubscriptionSummary?> UpdateAsync(
        int id,
        UpdateWebhookSubscriptionCommand command,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ValidateCommand(command.Name, command.TargetUrl, command.EventTypes);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.WebhookSubscriptions
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return null;
        }
        if (command.ExpectedVersion > 0 && entity.Version != command.ExpectedVersion)
        {
            throw new DataTraceApiException(
                ApiErrorCodes.Validation,
                $"Webhook 订阅版本冲突：期望 {command.ExpectedVersion}，当前 {entity.Version}。");
        }

        entity.Name = command.Name.Trim();
        entity.TargetUrl = command.TargetUrl.Trim();
        entity.EventTypes = string.Join(',', NormalizeEventTypes(command.EventTypes));
        if (command.Secret is not null)
        {
            entity.Secret = string.IsNullOrWhiteSpace(command.Secret) ? null : command.Secret.Trim();
        }
        entity.Enabled = command.Enabled;
        entity.MaxRetries = Math.Clamp(command.MaxRetries, 0, 10);
        entity.TimeoutSeconds = Math.Clamp(command.TimeoutSeconds, 1, 60);
        entity.Version++;
        entity.UpdatedAt = DateTime.Now;

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ToSummary(entity);
    }

    public async Task<bool> DeleteAsync(
        int id,
        int expectedVersion,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.WebhookSubscriptions
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return false;
        }
        if (expectedVersion > 0 && entity.Version != expectedVersion)
        {
            throw new DataTraceApiException(
                ApiErrorCodes.Validation,
                $"Webhook 订阅版本冲突：期望 {expectedVersion}，当前 {entity.Version}。");
        }

        db.WebhookSubscriptions.Remove(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<int> PublishAsync<T>(string eventType, T payload, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventType))
        {
            return 0;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var subscriptions = await db.WebhookSubscriptions.AsNoTracking()
            .Where(x => x.Enabled)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var matched = subscriptions
            .Where(s => MatchesEventType(s.EventTypes, eventType))
            .ToList();
        if (matched.Count == 0)
        {
            return 0;
        }

        var now = DateTime.Now;
        var eventId = $"evt_{Guid.NewGuid():N}";
        var envelope = new WebhookEnvelope<T>(
            eventId,
            eventType,
            ApiVersions.V1,
            DateTimeOffset.Now,
            "DataTrace",
            payload);
        var json = JsonSerializer.Serialize(envelope, ContractJson.Default);

        foreach (var sub in matched)
        {
            db.WebhookDeliveryOutbox.Add(new WebhookDeliveryOutbox
            {
                EventId = eventId,
                SubscriptionId = sub.Id,
                EventType = eventType,
                PayloadJson = json,
                Status = WebhookDeliveryStatuses.Pending,
                AttemptCount = 0,
                MaxRetries = sub.MaxRetries,
                CreatedAt = now,
                NextAttemptAt = now
            });
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return matched.Count;
    }

    public async Task<IReadOnlyList<WebhookOutboxDispatchItem>> DequeueDueAsync(
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(batchSize, 1, 100);
        var now = DateTime.Now;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var due = await db.WebhookDeliveryOutbox.AsNoTracking()
            .Where(x => (x.Status == WebhookDeliveryStatuses.Pending || x.Status == WebhookDeliveryStatuses.RetryWaiting)
                        && x.NextAttemptAt <= now)
            .OrderBy(x => x.NextAttemptAt)
            .ThenBy(x => x.Id)
            .Take(take)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (due.Count == 0)
        {
            return [];
        }

        var subIds = due.Select(x => x.SubscriptionId).Distinct().ToList();
        var subs = await db.WebhookSubscriptions.AsNoTracking()
            .Where(x => subIds.Contains(x.Id) && x.Enabled)
            .ToDictionaryAsync(x => x.Id, cancellationToken)
            .ConfigureAwait(false);

        var results = new List<WebhookOutboxDispatchItem>(due.Count);
        foreach (var item in due)
        {
            if (!subs.TryGetValue(item.SubscriptionId, out var sub))
            {
                continue;
            }
            results.Add(new WebhookOutboxDispatchItem(
                item.Id,
                item.EventId,
                sub.Id,
                sub.TargetUrl,
                sub.Secret,
                sub.TimeoutSeconds,
                item.EventType,
                item.PayloadJson,
                item.AttemptCount,
                item.MaxRetries));
        }

        return results;
    }

    public async Task MarkDeliveredAsync(
        long outboxId,
        int subscriptionId,
        int statusCode,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var item = await db.WebhookDeliveryOutbox
            .FirstOrDefaultAsync(x => x.Id == outboxId, cancellationToken)
            .ConfigureAwait(false);
        if (item is not null)
        {
            item.Status = WebhookDeliveryStatuses.Delivered;
            item.AttemptCount++;
            item.LastAttemptAt = now;
            item.LastStatusCode = statusCode;
            item.LastError = null;
            item.DeliveredAt = now;
        }

        var sub = await db.WebhookSubscriptions
            .FirstOrDefaultAsync(x => x.Id == subscriptionId, cancellationToken)
            .ConfigureAwait(false);
        if (sub is not null)
        {
            sub.LastDeliveryAt = now;
            sub.LastDeliveryStatus = $"HTTP {statusCode}";
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkFailedAsync(
        long outboxId,
        int subscriptionId,
        int? statusCode,
        string error,
        DateTime nextAttemptAt,
        bool deadLetter,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var item = await db.WebhookDeliveryOutbox
            .FirstOrDefaultAsync(x => x.Id == outboxId, cancellationToken)
            .ConfigureAwait(false);
        if (item is not null)
        {
            item.AttemptCount++;
            item.LastAttemptAt = now;
            item.LastStatusCode = statusCode;
            item.LastError = error.Length > 500 ? error[..500] : error;
            item.NextAttemptAt = nextAttemptAt;
            item.Status = deadLetter || item.AttemptCount > item.MaxRetries
                ? WebhookDeliveryStatuses.DeadLetter
                : WebhookDeliveryStatuses.RetryWaiting;
        }

        var sub = await db.WebhookSubscriptions
            .FirstOrDefaultAsync(x => x.Id == subscriptionId, cancellationToken)
            .ConfigureAwait(false);
        if (sub is not null)
        {
            sub.LastDeliveryAt = now;
            sub.LastDeliveryStatus = statusCode is > 0 ? $"Failed HTTP {statusCode}" : "Failed";
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static WebhookSubscriptionSummary ToSummary(WebhookSubscription x)
        => new(
            x.Id,
            x.Name,
            x.TargetUrl,
            SplitEventTypes(x.EventTypes),
            x.Enabled,
            x.MaxRetries,
            x.TimeoutSeconds,
            x.Version,
            x.CreatedAt,
            x.UpdatedAt,
            x.LastDeliveryAt,
            x.LastDeliveryStatus,
            x.CreatedBy);

    private static IReadOnlyList<string> SplitEventTypes(string raw)
        => string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IReadOnlyList<string> NormalizeEventTypes(IReadOnlyList<string> eventTypes)
        => eventTypes
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static bool MatchesEventType(string subscribedRaw, string eventType)
    {
        var list = SplitEventTypes(subscribedRaw);
        return list.Any(pattern =>
            string.Equals(pattern, "*", StringComparison.Ordinal)
            || string.Equals(pattern, eventType, StringComparison.OrdinalIgnoreCase)
            || (pattern.EndsWith(".*", StringComparison.Ordinal)
                && eventType.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)));
    }

    private static void ValidateCommand(string name, string targetUrl, IReadOnlyList<string> eventTypes)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100)
        {
            throw new ArgumentException("Webhook 名称不能为空且不能超过 100 个字符。");
        }
        if (!Uri.TryCreate(targetUrl?.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("TargetUrl 必须是有效的 http 或 https 绝对地址。");
        }
        var normalized = NormalizeEventTypes(eventTypes ?? []);
        if (normalized.Count == 0)
        {
            throw new ArgumentException("至少需要订阅一个事件类型。");
        }
        foreach (var evt in normalized)
        {
            if (evt == "*" || evt.EndsWith(".*", StringComparison.Ordinal))
            {
                continue;
            }
            if (!WebhookEventTypes.IsKnown(evt))
            {
                throw new ArgumentException($"不支持的 Webhook 事件类型：{evt}");
            }
        }
    }
}
