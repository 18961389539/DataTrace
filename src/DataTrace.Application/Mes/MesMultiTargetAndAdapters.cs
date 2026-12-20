using DataTrace.Domain.Enums;

namespace DataTrace.Application.Mes;

/// <summary>MES 目标配置：支持一个客户多个 MES、不同产线不同地址、MES 与 ERP 同时投递。</summary>
public sealed record MesTargetConfig(
    int Id,
    string Name,
    string Endpoint,
    IReadOnlyList<string> MessageTypes,
    MesRetryPolicy? RetryPolicy = null,
    string? LineCode = null,
    IReadOnlyList<string>? CustomerCodes = null,
    bool Enabled = true,
    int TimeoutSeconds = 15,
    int RateLimitPerMinute = 120,
    int MaxConcurrency = 1);

public sealed record MesTargetRoute(
    MesTargetConfig Target,
    string IdempotencyKey,
    string MessageType,
    string LineCode,
    string CustomerCode);

/// <summary>多目标路由：按消息类型、产线、客户选择目标；同一消息可扇出到多个目标，各自独立幂等与限流。</summary>
public static class MesTargetRouter
{
    public static IReadOnlyList<MesTargetRoute> Resolve(
        IEnumerable<MesTargetConfig> targets,
        string messageType,
        string? lineCode,
        string? customerCode,
        string idempotencyKey)
    {
        var results = new List<MesTargetRoute>();
        var type = (messageType ?? "session").Trim();
        var line = (lineCode ?? "").Trim();
        var customer = (customerCode ?? "").Trim();

        foreach (var target in (targets ?? []).Where(t => t is not null && t.Enabled))
        {
            var typeMatches = target.MessageTypes.Count == 0
                              || target.MessageTypes.Any(t => string.Equals(t.Trim(), type, StringComparison.OrdinalIgnoreCase));
            if (!typeMatches)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(target.LineCode)
                && !string.Equals(target.LineCode.Trim(), line, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (target.CustomerCodes is { Count: > 0 }
                && !target.CustomerCodes.Any(c => string.Equals(c.Trim(), customer, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(target.Endpoint))
            {
                continue;
            }

            // 按目标拆分幂等键，保证扇出时各目标独立去重，同时保持同一事件多次重试键稳定。
            var scopedKey = $"{idempotencyKey}:t{target.Id}";
            results.Add(new MesTargetRoute(target, scopedKey, type, line, customer));
        }

        return results;
    }
}

/// <summary>每目标限流器（令牌桶近似）：按分钟额度计算下次可发送时间，互不影响其他目标。</summary>
public sealed class MesTargetRateLimiter
{
    private readonly Dictionary<int, Queue<DateTime>> _sentAt = [];
    private readonly object _gate = new();

    public bool TryAcquire(int targetId, int rateLimitPerMinute, DateTime now)
    {
        if (rateLimitPerMinute <= 0)
        {
            return true;
        }

        lock (_gate)
        {
            if (!_sentAt.TryGetValue(targetId, out var queue))
            {
                queue = new Queue<DateTime>();
                _sentAt[targetId] = queue;
            }

            var windowStart = now.AddMinutes(-1);
            while (queue.Count > 0 && queue.Peek() <= windowStart)
            {
                queue.Dequeue();
            }

            if (queue.Count >= rateLimitPerMinute)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }

    public DateTime? NextAvailableAt(int targetId, int rateLimitPerMinute)
    {
        if (rateLimitPerMinute <= 0)
        {
            return null;
        }

        lock (_gate)
        {
            if (!_sentAt.TryGetValue(targetId, out var queue) || queue.Count < rateLimitPerMinute)
            {
                return null;
            }

            return queue.Peek().AddMinutes(1);
        }
    }
}

/// <summary>Outbox 运维筛选：时间、工站、托盘、消息类型与状态。</summary>
public sealed class MesOutboxOperationalFilter
{
    public IReadOnlyList<MesOutboxStatus>? Statuses { get; init; }
    public string? MessageType { get; init; }
    public string? StationCode { get; init; }
    public string? PalletCode { get; init; }
    public string? SerialNo { get; init; }
    public DateTime? From { get; init; }
    public DateTime? To { get; init; }
    public string? Keyword { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 50;
}

/// <summary>Outbox 运维行：含完整请求/响应摘要、确认类别与人工重放/取消入口。</summary>
public sealed record MesOutboxOpsRecord(
    long Id,
    string? EventId,
    string? IdempotencyKey,
    string MessageType,
    string? StationCode,
    string SerialNo,
    string PalletCode,
    string MonthKey,
    MesOutboxStatus Status,
    MesOutboxFailureKind FailureKind,
    int AttemptCount,
    DateTime CreatedAt,
    DateTime? LastAttemptAt,
    DateTime? NextAttemptAt,
    string PayloadJson,
    int? LastResponseStatusCode,
    string? LastResponseSummary,
    string? LastError,
    MesAckCategory? AckCategory = null,
    bool CanResend = false,
    bool CanVoid = false);

public sealed record MesOutboxStatusCounts(
    int Pending,
    int Sending,
    int Sent,
    int RetryWaiting,
    int DeadLetter,
    int ManuallyResolved)
{
    public static MesOutboxStatusCounts Empty { get; } = new(0, 0, 0, 0, 0, 0);

    public int Total => Pending + Sending + Sent + RetryWaiting + DeadLetter + ManuallyResolved;
}

/// <summary>Outbox 页面运维规则：筛选、状态汇总、重放/取消可用性。</summary>
public static class MesOutboxOperations
{
    public static IReadOnlyList<MesOutboxOpsRecord> Filter(
        IEnumerable<MesOutboxOpsRecord> records,
        MesOutboxOperationalFilter filter)
    {
        var query = (records ?? []).Where(x => x is not null);
        if (filter.Statuses is { Count: > 0 })
        {
            var statuses = filter.Statuses.ToHashSet();
            query = query.Where(x => statuses.Contains(x.Status));
        }

        if (!string.IsNullOrWhiteSpace(filter.MessageType))
        {
            query = query.Where(x => string.Equals(x.MessageType, filter.MessageType.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.StationCode))
        {
            query = query.Where(x => string.Equals(x.StationCode, filter.StationCode.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.PalletCode))
        {
            query = query.Where(x => string.Equals(x.PalletCode, filter.PalletCode.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filter.SerialNo))
        {
            query = query.Where(x => string.Equals(x.SerialNo, filter.SerialNo.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (filter.From is { } from)
        {
            query = query.Where(x => x.CreatedAt >= from);
        }

        if (filter.To is { } to)
        {
            query = query.Where(x => x.CreatedAt <= to);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            var keyword = filter.Keyword.Trim();
            query = query.Where(x =>
                Contains(x.SerialNo, keyword) || Contains(x.PalletCode, keyword)
                || Contains(x.MessageType, keyword) || Contains(x.LastError, keyword)
                || Contains(x.LastResponseSummary, keyword));
        }

        return query
            .OrderByDescending(x => x.CreatedAt)
            .Skip(Math.Max(0, filter.Skip))
            .Take(Math.Max(1, filter.Take))
            .Select(Normalize)
            .ToList();
    }

    public static MesOutboxStatusCounts CountByStatus(IEnumerable<MesOutboxOpsRecord> records)
    {
        var list = (records ?? []).Where(x => x is not null).ToList();
        return new MesOutboxStatusCounts(
            list.Count(x => x.Status == MesOutboxStatus.Pending),
            list.Count(x => x.Status == MesOutboxStatus.Sending),
            list.Count(x => x.Status == MesOutboxStatus.Sent),
            list.Count(x => x.Status == MesOutboxStatus.RetryWaiting),
            list.Count(x => x.Status == MesOutboxStatus.DeadLetter),
            list.Count(x => x.Status == MesOutboxStatus.ManuallyResolved));
    }

    public static MesOutboxOpsRecord Normalize(MesOutboxOpsRecord record)
    {
        var canResend = record.Status is MesOutboxStatus.DeadLetter or MesOutboxStatus.ManuallyResolved or MesOutboxStatus.RetryWaiting;
        var canVoid = record.Status is MesOutboxStatus.Pending or MesOutboxStatus.RetryWaiting or MesOutboxStatus.DeadLetter;
        return record with
        {
            AckCategory = record.AckCategory ?? InferAckCategory(record),
            CanResend = canResend,
            CanVoid = canVoid
        };
    }

    private static MesAckCategory? InferAckCategory(MesOutboxOpsRecord record)
    {
        if (record.Status == MesOutboxStatus.Sent)
        {
            return MesAckCategory.BusinessSuccess;
        }

        if (record.LastResponseStatusCode is null)
        {
            return record.Status is MesOutboxStatus.DeadLetter or MesOutboxStatus.RetryWaiting
                ? MesAckCategory.TemporarilyUnavailable
                : null;
        }

        return record.LastResponseStatusCode.Value switch
        {
            >= 200 and < 300 => MesAckCategory.BusinessSuccess,
            400 or 413 or 422 => MesAckCategory.ParameterError,
            409 => MesAckCategory.DuplicateRequest,
            408 or 429 => MesAckCategory.TemporarilyUnavailable,
            >= 500 => MesAckCategory.TemporarilyUnavailable,
            _ => MesAckCategory.PermanentFailure
        };
    }

    private static bool Contains(string? source, string term)
        => !string.IsNullOrEmpty(source) && source.Contains(term, StringComparison.OrdinalIgnoreCase);
}

/// <summary>MES HTTP 客户端返回的原始响应。</summary>
public sealed record MesHttpResponse(
    int? StatusCode,
    string Body,
    bool TimedOut = false,
    bool NetworkError = false,
    TimeSpan? RetryAfter = null);

/// <summary>MES 客户端抽象：只负责发送一次请求，不包含重试/序列化/解释逻辑。</summary>
public interface IMesClient
{
    Task<MesHttpResponse> SendAsync(
        MesOutboxMessage message,
        MesTargetConfig target,
        string serializedPayload,
        CancellationToken cancellationToken = default);
}

/// <summary>MES 载荷序列化抽象：版本化信封由实现决定。</summary>
public interface IMesPayloadSerializer
{
    string Serialize(MesOutboxMessage message, MesEnvelopeContext context);
    MesEventEnvelope? Deserialize(string payload);
}

public interface IMesResponseInterpreter
{
    MesReceipt Interpret(MesHttpResponse response, MesRetryPolicy policy, string? idempotencyKey = null);
}

public interface IMesRetryPolicy
{
    MesRetryDecision Decide(MesReceipt receipt, int attemptCount, DateTime? firstAttemptAt, DateTime now);
}

public sealed class JsonMesPayloadSerializer : IMesPayloadSerializer
{
    public string Serialize(MesOutboxMessage message, MesEnvelopeContext context)
        => MesEnvelopeBuilder.Serialize(MesEnvelopeBuilder.Build(message, context));

    public MesEventEnvelope? Deserialize(string payload)
        => MesEnvelopeBuilder.Deserialize(payload);
}

public sealed class DefaultMesResponseInterpreter : IMesResponseInterpreter
{
    private readonly MesResponseInterpreter _interpreter = new();

    public MesReceipt Interpret(MesHttpResponse response, MesRetryPolicy policy, string? idempotencyKey = null)
        => _interpreter.Interpret(
            response.StatusCode,
            response.Body,
            response.TimedOut,
            response.NetworkError,
            idempotencyKey);
}

public sealed class DefaultMesRetryPolicy : IMesRetryPolicy
{
    private readonly MesRetryPolicy _policy;

    public DefaultMesRetryPolicy(MesRetryPolicy? policy = null)
    {
        _policy = policy ?? MesRetryPolicy.Default;
    }

    public MesRetryDecision Decide(MesReceipt receipt, int attemptCount, DateTime? firstAttemptAt, DateTime now)
        => _policy.Decide(receipt, attemptCount, firstAttemptAt, now);
}

/// <summary>默认空客户端：未配置具体 MES 传输实现时返回暂时不可用，绝不伪造成功。</summary>
public sealed class NullMesClient : IMesClient
{
    public Task<MesHttpResponse> SendAsync(
        MesOutboxMessage message,
        MesTargetConfig target,
        string serializedPayload,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new MesHttpResponse(null, "MES 客户端未配置", TimedOut: false, NetworkError: true));
}
