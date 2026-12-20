using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataTrace.Application.Mes;

/// <summary>MES 接口契约版本：升级时新增版本而不是修改旧消息结构。</summary>
public static class MesContractVersions
{
    public const string InterfaceVersion = "2026.12.1";
    public const string DataSchemaVersion = "1";
}

/// <summary>MES 出站消息统一契约信封：接口版本、客户/工厂/产线/设备、事件类型与时间、数据模式版本、幂等键。</summary>
public sealed record MesEventEnvelope(
    string InterfaceVersion,
    string CustomerCode,
    string PlantCode,
    string LineCode,
    string EquipmentCode,
    string EventType,
    DateTime EventTimeUtc,
    string DataSchemaVersion,
    string IdempotencyKey,
    string SerialNo,
    string PalletCode,
    string StationCode,
    string RecipeCode,
    string PayloadJson)
{
    [JsonIgnore]
    public bool IsCurrentInterface => string.Equals(InterfaceVersion, MesContractVersions.InterfaceVersion, StringComparison.Ordinal);
}

public sealed record MesEnvelopeContext(
    string CustomerCode,
    string PlantCode,
    string LineCode,
    string EquipmentCode,
    string EventType,
    DateTime EventTimeUtc,
    string? InterfaceVersion = null,
    string? DataSchemaVersion = null,
    string? IdempotencyKey = null);

/// <summary>MES 契约信封构建器：旧消息保持原结构，新消息一律携带完整契约字段。</summary>
public static class MesEnvelopeBuilder
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static MesEventEnvelope Build(
        MesOutboxMessage message,
        MesEnvelopeContext context)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(context);
        return new MesEventEnvelope(
            string.IsNullOrWhiteSpace(context.InterfaceVersion) ? MesContractVersions.InterfaceVersion : context.InterfaceVersion!,
            context.CustomerCode ?? "",
            context.PlantCode ?? "",
            context.LineCode ?? "",
            context.EquipmentCode ?? "",
            string.IsNullOrWhiteSpace(context.EventType) ? message.MessageType : context.EventType,
            DateTime.SpecifyKind(context.EventTimeUtc, DateTimeKind.Utc),
            string.IsNullOrWhiteSpace(context.DataSchemaVersion) ? MesContractVersions.DataSchemaVersion : context.DataSchemaVersion!,
            string.IsNullOrWhiteSpace(context.IdempotencyKey)
                ? (string.IsNullOrWhiteSpace(message.IdempotencyKey) ? message.EventId : message.IdempotencyKey!)
                : context.IdempotencyKey!,
            message.SerialNo ?? "",
            message.PalletCode ?? "",
            message.StationCode ?? "",
            ExtractRecipeCode(message.PayloadJson),
            message.PayloadJson ?? "{}");
    }

    public static string Serialize(MesEventEnvelope envelope)
        => JsonSerializer.Serialize(envelope, Options);

    public static MesEventEnvelope? Deserialize(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<MesEventEnvelope>(json, Options);

    private static string ExtractRecipeCode(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return "";
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "recipe", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(property.Name, "recipeCode", StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : "";
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 载荷不是合法 JSON 时保留空型号，不阻断投递；载荷校验由 ResponseInterpreter/Outbox 负责。
        }

        return "";
    }
}

/// <summary>MES 接收确认类别：区分已接受、业务成功/失败、参数错误、重复请求、暂时不可用与永久失败。</summary>
public enum MesAckCategory
{
    Accepted = 0,
    BusinessSuccess = 1,
    BusinessFailure = 2,
    ParameterError = 3,
    DuplicateRequest = 4,
    TemporarilyUnavailable = 5,
    PermanentFailure = 6
}

public sealed record MesReceipt(
    MesAckCategory Category,
    int? StatusCode,
    string Message,
    bool Retryable,
    bool Terminal,
    bool IsBusinessSuccess)
{
    public bool CountsAsDelivered => Category is MesAckCategory.Accepted or MesAckCategory.BusinessSuccess or MesAckCategory.DuplicateRequest;
}

public sealed record MesRetryDecision(
    bool ShouldRetry,
    bool DeadLetter,
    TimeSpan Delay,
    string Reason);

/// <summary>健康响应解释规则：HTTP 状态码与响应正文 → 统一接收确认类别。</summary>
public sealed class MesResponseInterpreter
{
    public MesReceipt Interpret(
        int? statusCode,
        string? body,
        bool timedOut = false,
        bool networkError = false,
        string? idempotencyKey = null)
    {
        var text = (body ?? "").Trim();
        var lowered = text.ToLowerInvariant();

        if (timedOut)
        {
            return new MesReceipt(MesAckCategory.TemporarilyUnavailable, statusCode, "MES 请求超时", true, false, false);
        }

        if (networkError || statusCode is null)
        {
            return new MesReceipt(MesAckCategory.TemporarilyUnavailable, statusCode, "MES 网络不可达", true, false, false);
        }

        var code = statusCode.Value;
        if (code is >= 200 and < 300)
        {
            if (ContainsAny(lowered, "duplicate", "already exists", "already processed", "重复"))
            {
                return new MesReceipt(MesAckCategory.DuplicateRequest, code, text.Length == 0 ? "MES 识别为重复请求" : text, false, true, true);
            }

            if (ContainsAny(lowered, "\"accepted\"", "accepted", "已接受", "accepted for processing")
                && !ContainsAny(lowered, "success", "成功"))
            {
                return new MesReceipt(MesAckCategory.Accepted, code, text.Length == 0 ? "MES 已接受待处理" : text, false, false, false);
            }

            if (ContainsAny(lowered, "fail", "reject", "error", "失败", "拒绝"))
            {
                return new MesReceipt(MesAckCategory.BusinessFailure, code, text, false, true, false);
            }

            return new MesReceipt(MesAckCategory.BusinessSuccess, code, text.Length == 0 ? "MES 业务成功" : text, false, true, true);
        }

        if (code == 409)
        {
            return new MesReceipt(
                ContainsAny(lowered, "duplicate", "重复") ? MesAckCategory.DuplicateRequest : MesAckCategory.BusinessFailure,
                409,
                text.Length == 0 ? "MES 返回冲突" : text,
                false,
                true,
                lowered.Contains("duplicate", StringComparison.Ordinal));
        }

        if (code == 400 || code == 413 || code == 422)
        {
            return new MesReceipt(MesAckCategory.ParameterError, code, text.Length == 0 ? "MES 请求参数错误" : text, false, true, false);
        }

        if (code is 401 or 403 or 404 or 405)
        {
            return new MesReceipt(MesAckCategory.PermanentFailure, code, text.Length == 0 ? "MES 永久拒绝" : text, false, true, false);
        }

        if (code == 408 || code == 425 || code == 429 || code >= 500)
        {
            return new MesReceipt(MesAckCategory.TemporarilyUnavailable, code, text.Length == 0 ? "MES 暂时不可用" : text, true, false, false);
        }

        return new MesReceipt(MesAckCategory.PermanentFailure, code, text.Length == 0 ? "MES 返回未识别状态码" : text, false, true, false);
    }

    private static bool ContainsAny(string text, params string[] terms)
        => terms.Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
}

/// <summary>MES 重试策略：按接收确认类别分别决定是否重试、退避时间与是否进死信。</summary>
public sealed record MesRetryPolicy(
    int MaxAttempts = 5,
    TimeSpan? BaseDelay = null,
    TimeSpan? MaxDelay = null,
    double BackoffMultiplier = 2.0,
    TimeSpan? MaxMessageAge = null)
{
    public static MesRetryPolicy Default { get; } = new();

    public TimeSpan EffectiveBaseDelay => BaseDelay is { } b && b > TimeSpan.Zero ? b : TimeSpan.FromSeconds(10);

    public TimeSpan EffectiveMaxDelay => MaxDelay is { } m && m > TimeSpan.Zero ? m : TimeSpan.FromMinutes(30);

    public TimeSpan EffectiveMaxAge => MaxMessageAge is { } a && a > TimeSpan.Zero ? a : TimeSpan.FromDays(7);

    public MesRetryDecision Decide(
        MesReceipt receipt,
        int attemptCount,
        DateTime? firstAttemptAt,
        DateTime now)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.CountsAsDelivered)
        {
            return new MesRetryDecision(false, false, TimeSpan.Zero, $"确认类别 {receipt.Category}，无需重试");
        }

        if (receipt.Category is MesAckCategory.BusinessFailure or MesAckCategory.ParameterError)
        {
            return new MesRetryDecision(false, true, TimeSpan.Zero, $"确认类别 {receipt.Category} 不可重试，进入死信/人工处理");
        }

        if (receipt.Category == MesAckCategory.PermanentFailure)
        {
            return new MesRetryDecision(false, true, TimeSpan.Zero, "永久失败，进入死信");
        }

        // 暂时不可用：指数退避，超过最大次数或最大存活时间进死信。
        if (attemptCount >= Math.Max(1, MaxAttempts))
        {
            return new MesRetryDecision(false, true, TimeSpan.Zero, $"重试已达上限 {MaxAttempts} 次，进入死信");
        }

        if (firstAttemptAt is { } first && now - first > EffectiveMaxAge)
        {
            return new MesRetryDecision(false, true, TimeSpan.Zero, "消息超过最大存活时间，进入死信");
        }

        var delay = ComputeDelay(attemptCount);
        return new MesRetryDecision(true, false, delay, $"暂时不可用，{delay.TotalSeconds:0.#} 秒后重试");
    }

    public TimeSpan ComputeDelay(int attemptCount)
    {
        var exponent = Math.Max(0, attemptCount - 1);
        var seconds = EffectiveBaseDelay.TotalSeconds * Math.Pow(BackoffMultiplier, exponent);
        var capped = Math.Min(seconds, EffectiveMaxDelay.TotalSeconds);
        return TimeSpan.FromSeconds(Math.Max(0, capped));
    }
}
