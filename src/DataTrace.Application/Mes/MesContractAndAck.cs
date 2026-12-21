using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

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
    PermanentFailure = 6,

    /// <summary>回执结构未知、409 无法证明同一事件或逾期未回查：留待人工核对。</summary>
    ManualReview = 7
}

public sealed record MesReceipt(
    MesAckCategory Category,
    int? StatusCode,
    string Message,
    bool Retryable,
    bool Terminal,
    bool IsBusinessSuccess,
    string? ReceiptNo = null,
    string? BusinessCode = null,
    bool StructureRecognized = true)
{
    public bool CountsAsDelivered => Category is MesAckCategory.Accepted or MesAckCategory.BusinessSuccess or MesAckCategory.DuplicateRequest;
}

/// <summary>
/// 客户 MES 回执映射配置：保留旧接口“2xx 即完成”，结构化接口显式指定成功字段、业务码、
/// 回执号、错误原因与是否允许重试字段，避免正文关键词误判 success=false 等返回。
/// </summary>
public sealed record MesReceiptMapping(
    MesReceiptMode Mode = MesReceiptMode.Structured,
    string SuccessField = "success",
    string BusinessCodeField = "code",
    string ReceiptNoField = "receiptNo",
    string ErrorMessageField = "message",
    string RetryableField = "retryable",
    string BusinessKeyField = "idempotencyKey",
    string SuccessValues = "true,0,OK,SUCCESS",
    string AcceptedValues = "202,ACCEPTED,PENDING,PROCESSING",
    string RejectedValues = "false,REJECTED,FAIL,FAILED")
{
    public static MesReceiptMapping Legacy { get; } = new(Mode: MesReceiptMode.LegacyHttp2xx);

    public static MesReceiptMapping From(SystemSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new MesReceiptMapping(
            settings.MesReceiptMode,
            Or(settings.MesSuccessField, "success"),
            Or(settings.MesBusinessCodeField, "code"),
            Or(settings.MesReceiptNoField, "receiptNo"),
            Or(settings.MesErrorMessageField, "message"),
            Or(settings.MesRetryableField, "retryable"),
            "idempotencyKey",
            Or(settings.MesSuccessValues, "true,0,OK,SUCCESS"),
            Or(settings.MesAcceptedValues, "202,ACCEPTED,PENDING,PROCESSING"),
            "false,REJECTED,FAIL,FAILED");
    }

    public static MesReceiptMapping From(ConfigurationSystemSnapshot settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new MesReceiptMapping(
            settings.MesReceiptMode,
            Or(settings.MesSuccessField, "success"),
            Or(settings.MesBusinessCodeField, "code"),
            Or(settings.MesReceiptNoField, "receiptNo"),
            Or(settings.MesErrorMessageField, "message"),
            Or(settings.MesRetryableField, "retryable"),
            "idempotencyKey",
            Or(settings.MesSuccessValues, "true,0,OK,SUCCESS"),
            Or(settings.MesAcceptedValues, "202,ACCEPTED,PENDING,PROCESSING"),
            "false,REJECTED,FAIL,FAILED");
    }

    private static string Or(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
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

    /// <summary>
    /// 结构化回执解释：按配置字段显式映射，不靠正文关键词猜 success=false。
    /// 2xx 业务成功→已入账；2xx 业务失败→业务拒收；202→已受理；409 需证明同一事件；
    /// 429/5xx/超时→可重试；结构未知→待人工核对。
    /// </summary>
    public MesReceipt InterpretStructured(
        int? statusCode,
        string? body,
        MesReceiptMapping mapping,
        bool timedOut = false,
        bool networkError = false,
        string? idempotencyKey = null,
        string? knownReceiptNo = null,
        string? knownBusinessCode = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var text = (body ?? "").Trim();
        var summary = text.Length == 0 ? "" : (text.Length <= 200 ? text : text[..200]);

        if (timedOut)
        {
            return new MesReceipt(MesAckCategory.TemporarilyUnavailable, statusCode, "MES 请求超时", true, false, false);
        }

        if (networkError || statusCode is null)
        {
            return new MesReceipt(MesAckCategory.TemporarilyUnavailable, statusCode, "MES 网络不可达", true, false, false);
        }

        var code = statusCode.Value;
        var parsed = TryParseObject(text, out var root);
        string? receiptNo = null, businessCode = null, errorMessage = null, successRaw = null, retryableRaw = null;
        var hasSuccess = false;
        if (parsed)
        {
            receiptNo = ReadField(root, mapping.ReceiptNoField);
            businessCode = ReadField(root, mapping.BusinessCodeField);
            errorMessage = ReadField(root, mapping.ErrorMessageField);
            successRaw = ReadField(root, mapping.SuccessField, out hasSuccess);
            retryableRaw = ReadField(root, mapping.RetryableField);
        }

        var hasBusinessCode = businessCode is not null;
        var retryableHint = IsTruthy(retryableRaw);

        if (code is 408 or 425 or 429 or >= 500)
        {
            return new MesReceipt(
                MesAckCategory.TemporarilyUnavailable,
                code,
                string.IsNullOrWhiteSpace(errorMessage) ? $"HTTP {code}" : errorMessage!,
                true,
                false,
                false,
                receiptNo,
                businessCode);
        }

        if (code == 202)
        {
            return new MesReceipt(
                MesAckCategory.Accepted,
                code,
                string.IsNullOrWhiteSpace(errorMessage) ? "MES 已受理，等待回查或回调" : errorMessage!,
                false,
                false,
                false,
                receiptNo,
                businessCode);
        }

        if (code == 409)
        {
            var bodyKey = parsed ? ReadField(root, mapping.BusinessKeyField) : null;
            var keyMatched = !string.IsNullOrWhiteSpace(idempotencyKey)
                             && !string.IsNullOrWhiteSpace(bodyKey)
                             && string.Equals(bodyKey!.Trim(), idempotencyKey.Trim(), StringComparison.OrdinalIgnoreCase);
            var receiptMatched = !string.IsNullOrWhiteSpace(knownReceiptNo)
                                 && !string.IsNullOrWhiteSpace(receiptNo)
                                 && string.Equals(receiptNo!.Trim(), knownReceiptNo.Trim(), StringComparison.OrdinalIgnoreCase);
            var codeMatched = !string.IsNullOrWhiteSpace(knownBusinessCode)
                              && !string.IsNullOrWhiteSpace(businessCode)
                              && string.Equals(businessCode!.Trim(), knownBusinessCode.Trim(), StringComparison.OrdinalIgnoreCase);
            if (keyMatched || receiptMatched || codeMatched)
            {
                return new MesReceipt(
                    MesAckCategory.DuplicateRequest,
                    code,
                    string.IsNullOrWhiteSpace(errorMessage) ? "MES 重复请求已核对为同一事件" : errorMessage!,
                    false,
                    true,
                    true,
                    receiptNo,
                    businessCode);
            }

            return new MesReceipt(
                MesAckCategory.ManualReview,
                code,
                string.IsNullOrWhiteSpace(errorMessage)
                    ? $"HTTP 409 无法证明同一事件（原幂等键 {idempotencyKey ?? "-"}），待人工核对"
                    : $"HTTP 409 无法证明同一事件，待人工核对：{errorMessage}",
                false,
                false,
                false,
                receiptNo,
                businessCode,
                parsed);
        }

        if (code is 400 or 413 or 422)
        {
            if (retryableHint)
            {
                return new MesReceipt(
                    MesAckCategory.TemporarilyUnavailable,
                    code,
                    string.IsNullOrWhiteSpace(errorMessage) ? $"HTTP {code}" : errorMessage!,
                    true,
                    false,
                    false,
                    receiptNo,
                    businessCode);
            }

            return new MesReceipt(
                MesAckCategory.ParameterError,
                code,
                string.IsNullOrWhiteSpace(errorMessage) ? "MES 请求参数错误" : errorMessage!,
                false,
                true,
                false,
                receiptNo,
                businessCode,
                parsed);
        }

        if (code is 401 or 403 or 404 or 405)
        {
            return new MesReceipt(
                MesAckCategory.PermanentFailure,
                code,
                string.IsNullOrWhiteSpace(errorMessage) ? "MES 永久拒绝" : errorMessage!,
                false,
                true,
                false,
                receiptNo,
                businessCode,
                parsed);
        }

        if (code is >= 200 and < 300)
        {
            // 结构化模式必须能显式找到成功字段或业务码字段；找不到就是未知结构，交人工核对，绝不猜成功。
            if (!parsed || (!hasSuccess && !hasBusinessCode))
            {
                return new MesReceipt(
                    MesAckCategory.ManualReview,
                    code,
                    $"MES 回执结构未知，待人工核对：{(summary.Length == 0 ? response_placeholder : summary)}",
                    false,
                    false,
                    false,
                    receiptNo,
                    businessCode,
                    StructureRecognized: false);
            }

            var successByField = !hasSuccess || IsSuccessValue(successRaw, mapping.SuccessValues);
            var successByCode = !hasBusinessCode || IsSuccessValue(businessCode, mapping.SuccessValues);
            var isSuccess = successByField && successByCode;
            if (isSuccess)
            {
                return new MesReceipt(
                    MesAckCategory.BusinessSuccess,
                    code,
                    string.IsNullOrWhiteSpace(errorMessage) ? "MES 业务成功" : errorMessage!,
                    false,
                    true,
                    true,
                    receiptNo,
                    businessCode);
            }

            var failureMessage = !string.IsNullOrWhiteSpace(errorMessage)
                ? errorMessage!
                : $"MES 业务失败（业务码 {businessCode ?? "未提供"}）";
            if (retryableHint)
            {
                return new MesReceipt(
                    MesAckCategory.TemporarilyUnavailable,
                    code,
                    failureMessage,
                    true,
                    false,
                    false,
                    receiptNo,
                    businessCode);
            }

            return new MesReceipt(
                MesAckCategory.BusinessFailure,
                code,
                failureMessage,
                false,
                true,
                false,
                receiptNo,
                businessCode);
        }

        return new MesReceipt(
            MesAckCategory.ManualReview,
            code,
            string.IsNullOrWhiteSpace(errorMessage) ? $"MES 返回未识别状态码 HTTP {code}" : errorMessage!,
            false,
            false,
            false,
            receiptNo,
            businessCode,
            parsed);
    }

    private const string response_placeholder = "(空响应)";

    private static bool TryParseObject(string text, out JsonElement root)
    {
        root = default;
        if (text.Length == 0 || (text[0] != '{' && text[0] != '['))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadField(JsonElement root, string field)
        => ReadField(root, field, out _);

    private static string? ReadField(JsonElement root, string field, out bool found)
    {
        found = false;
        if (root.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(field))
        {
            return null;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, field.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            found = true;
            return property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => property.Value.GetRawText(),
                JsonValueKind.Null => null,
                _ => property.Value.GetRawText()
            };
        }

        return null;
    }

    private static bool IsSuccessValue(string? value, string successValues)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return successValues.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(candidate => string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTruthy(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && (string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value.Trim(), "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value.Trim(), "yes", StringComparison.OrdinalIgnoreCase));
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
