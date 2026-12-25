using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Webhooks;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;

namespace DataTrace.Api;

/// <summary>
/// Webhook 投递器：支持 HMAC-SHA256 签名（X-DataTrace-Signature: sha256=...）、
/// 指数退避重试与死信标记。
/// </summary>
public sealed class WebhookDispatcher(IHttpClientFactory httpClientFactory)
{
    public const string HttpClientName = "DataTraceWebhook";
    public const string SignatureHeader = "X-DataTrace-Signature";
    public const string EventHeader = "X-DataTrace-Event";
    public const string DeliveryHeader = "X-DataTrace-Delivery";

    public static string ComputeSignature(string payloadJson, string secret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
        var hash = HMACSHA256.HashData(keyBytes, payloadBytes);
        return $"sha256={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    public async Task<int> DispatchDueBatchAsync(
        IWebhookOutboxStore outboxStore,
        int batchSize = 20,
        CancellationToken cancellationToken = default)
    {
        var items = await outboxStore.DequeueDueAsync(batchSize, cancellationToken).ConfigureAwait(false);
        if (items.Count == 0)
        {
            return 0;
        }

        var deliveredCount = 0;
        foreach (var item in items)
        {
            var result = await SendOnceAsync(
                item.TargetUrl,
                item.Secret,
                item.TimeoutSeconds,
                item.EventId,
                item.EventType,
                item.PayloadJson,
                cancellationToken).ConfigureAwait(false);

            if (result.Delivered && result.StatusCode is { } status)
            {
                await outboxStore.MarkDeliveredAsync(item.OutboxId, item.SubscriptionId, status, cancellationToken)
                    .ConfigureAwait(false);
                deliveredCount++;
            }
            else
            {
                var nextAttemptNumber = item.AttemptCount + 1;
                var backoffSeconds = Math.Min(300, (int)Math.Pow(2, Math.Min(8, nextAttemptNumber)) * 5);
                var deadLetter = nextAttemptNumber > item.MaxRetries;
                await outboxStore.MarkFailedAsync(
                    item.OutboxId,
                    item.SubscriptionId,
                    result.StatusCode,
                    result.Error ?? "投递失败",
                    DateTime.Now.AddSeconds(backoffSeconds),
                    deadLetter,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return deliveredCount;
    }

    public async Task<WebhookDeliveryResultApiDto> SendTestAsync(
        WebhookSubscriptionSummary subscription,
        CancellationToken cancellationToken = default)
    {
        var eventId = $"evt_test_{Guid.NewGuid():N}";
        var envelope = new WebhookEnvelope<object>(
            eventId,
            "webhook.test",
            ApiVersions.V1,
            DateTimeOffset.Now,
            "DataTrace",
            new { subscription.Id, subscription.Name, message = "DataTrace Webhook test delivery" });
        var json = JsonSerializer.Serialize(envelope, ContractJson.Default);

        var res = await SendOnceAsync(
            subscription.TargetUrl,
            null,
            subscription.TimeoutSeconds,
            eventId,
            "webhook.test",
            json,
            cancellationToken).ConfigureAwait(false);

        return new WebhookDeliveryResultApiDto(eventId, subscription.Id, res.Delivered, res.StatusCode, res.Error);
    }

    private async Task<(bool Delivered, int? StatusCode, string? Error)> SendOnceAsync(
        string targetUrl,
        string? secret,
        int timeoutSeconds,
        string eventId,
        string eventType,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        try
        {
            if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var simUri)
                && (string.Equals(simUri.Scheme, "sim", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(simUri.Host, "sim.local", StringComparison.OrdinalIgnoreCase)))
            {
                if (simUri.AbsolutePath.Contains("fail", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, 500, "模拟 Webhook 投递失败 (500)");
                }

                return (true, 200, null);
            }

            var client = httpClientFactory.CreateClient(HttpClientName);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 60)));

            using var request = new HttpRequestMessage(HttpMethod.Post, targetUrl)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation(EventHeader, eventType);
            request.Headers.TryAddWithoutValidation(DeliveryHeader, eventId);
            if (!string.IsNullOrWhiteSpace(secret))
            {
                request.Headers.TryAddWithoutValidation(SignatureHeader, ComputeSignature(payloadJson, secret));
            }

            using var response = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return (true, code, null);
            }

            return (false, code, $"HTTP {code}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (false, null, ex.Message);
        }
    }
}
