using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DataTrace.Domain.Constants;

namespace DataTrace.Mcp;

/// <summary>MCP 字段级数据分级：公开 / 操作员可见 / 工程师可见 / 管理员可见 / 仅系统内部。</summary>
public enum McpDataClassification
{
    Public = 0,
    Operator = 1,
    Engineer = 2,
    Administrator = 3,
    InternalOnly = 4
}

/// <summary>脱敏上下文：角色、是否启用脱敏以及允许访问的工站范围。</summary>
public sealed record McpRedactionContext(
    IReadOnlyCollection<string> Roles,
    bool MaskSensitive = true,
    IReadOnlySet<int>? AllowedStationIds = null,
    IReadOnlySet<string>? AllowedStationCodes = null)
{
    public static McpRedactionContext FromCall(McpCallContext call, IEnumerable<int>? allowedStationIds = null)
        => new(
            call.Roles,
            call.MaskSensitiveFields,
            allowedStationIds is null ? null : new HashSet<int>(allowedStationIds),
            null);
}

public sealed record McpFieldPolicyResult(string Json, IReadOnlyList<string> RedactedFields);

/// <summary>
/// 字段级脱敏策略与执行器：禁止返回密码、令牌、PLC 凭据、证书密码、内部路径、完整用户隐私、不必要 IP 与未授权工站数据。
/// </summary>
public static partial class McpFieldPolicy
{
    private static readonly HashSet<string> ForbiddenFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "passwordhash", "secret", "clientsecret",
        "token", "accesstoken", "refreshtoken", "idtoken", "apitoken", "authtoken",
        "apikey", "api_key", "connectionstring", "connectionstrings",
        "credential", "credentials", "plccredential", "plccredentials", "plcpassword",
        "certificatepassword", "certpassword", "certkey", "privatekey", "securitystamp",
        "authorization", "cookie", "setcookie", "sessiontoken", "mcpToken".ToLowerInvariant()
    };

    private static readonly HashSet<string> PathFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "filepath", "filepaths", "archivepath", "backupPath".ToLowerInvariant(),
        "datapath", "dataroot", "sourcepath", "configpath", "logpath", "storagepath",
        "workingdirectory", "directory", "folder", "relativepath", "fullpath"
    };

    private static readonly HashSet<string> PrivacyFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "email", "mail", "phone", "mobile", "telephone", "tel", "idcard", "identitynumber",
        "realname", "address", "contact", "useremail", "userphone"
    };

    private static readonly HashSet<string> AdminOnlyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "sourceIp", "sourceip", "clientIp", "remoteIp", "auditDetail", "auditDetails"
    };

    private static readonly HashSet<string> EngineerOnlyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "plcAddress", "deviceStateAddress", "plcEndpoint", "connectionFingerprint", "deviceEventId",
        "certificateThumbprint", "diagnosticsRaw"
    };

    private static readonly HashSet<string> OperatorOnlyFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "operatorNotes", "shiftHandover"
    };

    private static readonly JsonSerializerOptions OutputOptions = new(McpJson.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex WindowsPathPattern = new(@"[A-Za-z]:\\[^\s""']+", RegexOptions.Compiled);
    private static readonly Regex UncPathPattern = new(@"\\\\[^\s""']+", RegexOptions.Compiled);
    private static readonly Regex UnixPathPattern = new(@"(?<!\w)/(?:var|etc|home|opt|app|srv|tmp|data|mnt|root)/[^\s""']+", RegexOptions.Compiled);
    private static readonly Regex EmailPattern = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
    private static readonly Regex PhonePattern = new(@"(?<!\d)(?:\+?86[- ]?)?1[3-9]\d{9}(?!\d)", RegexOptions.Compiled);

    public static McpDataClassification Classify(string? fieldName)
    {
        var name = NormalizeName(fieldName);
        if (name.Length == 0)
        {
            return McpDataClassification.Public;
        }
        if (ForbiddenFieldNames.Contains(name) || PathFieldNames.Contains(name))
        {
            return McpDataClassification.InternalOnly;
        }
        if (PrivacyFieldNames.Contains(name) || AdminOnlyFields.Contains(name))
        {
            return McpDataClassification.Administrator;
        }
        if (EngineerOnlyFields.Contains(name))
        {
            return McpDataClassification.Engineer;
        }
        if (OperatorOnlyFields.Contains(name))
        {
            return McpDataClassification.Operator;
        }
        return McpDataClassification.Public;
    }

    public static bool IsFieldAllowed(string? fieldName, IEnumerable<string>? roles)
    {
        var classification = Classify(fieldName);
        if (classification == McpDataClassification.InternalOnly)
        {
            return false;
        }

        var set = new HashSet<string>((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)), StringComparer.OrdinalIgnoreCase);
        var isAdmin = set.Contains(AppRoles.Administrator);
        var isEngineer = isAdmin || set.Contains(AppRoles.Engineer);
        var isOperator = isEngineer || set.Contains(AppRoles.Operator);
        return classification switch
        {
            McpDataClassification.Public => true,
            McpDataClassification.Operator => isOperator,
            McpDataClassification.Engineer => isEngineer,
            McpDataClassification.Administrator => isAdmin,
            _ => false
        };
    }

    /// <summary>对任意 DTO 执行字段级脱敏并输出安全 JSON；未授权工站对象会被移除。</summary>
    public static McpFieldPolicyResult RedactToJson(object? payload, McpRedactionContext context)
    {
        var redacted = new List<string>();
        if (payload is null)
        {
            return new McpFieldPolicyResult("null", redacted);
        }

        var node = JsonSerializer.SerializeToNode(payload, McpJson.Options);
        var sanitized = Walk(node, null, context, redacted);
        return new McpFieldPolicyResult(sanitized?.ToJsonString(OutputOptions) ?? "null", redacted.Distinct().ToList());
    }

    /// <summary>直接对 JSON 字符串脱敏（用于资源/MCP 结果二次过滤）。</summary>
    public static McpFieldPolicyResult RedactJson(string? json, McpRedactionContext context)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new McpFieldPolicyResult("null", []);
        }
        try
        {
            var node = JsonNode.Parse(json);
            var redacted = new List<string>();
            var sanitized = Walk(node, null, context, redacted);
            return new McpFieldPolicyResult(sanitized?.ToJsonString(OutputOptions) ?? "null", redacted.Distinct().ToList());
        }
        catch (JsonException)
        {
            // 不是 JSON 的文本仍执行文本脱敏，避免泄漏直接透传。
            var fallback = context.MaskSensitive ? McpSensitiveData.SanitizeErrorText(json, true) ?? "" : json;
            return new McpFieldPolicyResult(JsonSerializer.Serialize(fallback), ["raw_text"]);
        }
    }

    private static JsonNode? Walk(JsonNode? node, string? propertyName, McpRedactionContext context, List<string> redacted)
    {
        if (node is null)
        {
            return null;
        }

        if (node is JsonObject obj)
        {
            if (IsUnauthorizedStation(obj, context))
            {
                redacted.Add("station");
                return null;
            }

            var result = new JsonObject();
            foreach (var pair in obj.ToList())
            {
                var name = pair.Key;
                var normalized = NormalizeName(name);
                if (ForbiddenFieldNames.Contains(normalized))
                {
                    result[name] = "[REDACTED]";
                    redacted.Add(name);
                    continue;
                }

                if (!IsFieldAllowed(name, context.Roles))
                {
                    result[name] = "[REDACTED]";
                    redacted.Add(name);
                    continue;
                }

                if (PathFieldNames.Contains(normalized))
                {
                    result[name] = "[内部路径已隐藏]";
                    redacted.Add(name);
                    continue;
                }

                var child = Walk(pair.Value, name, context, redacted);
                if (child is null && IsUnauthorizedStation(pair.Value as JsonObject, context))
                {
                    redacted.Add(name + ".station");
                    continue;
                }
                result[name] = child;
            }

            return result;
        }

        if (node is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var item in array)
            {
                if (item is JsonObject itemObject && IsUnauthorizedStation(itemObject, context))
                {
                    redacted.Add("station");
                    continue;
                }
                result.Add(Walk(item, propertyName, context, redacted));
            }
            return result;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            var sanitized = SanitizeText(text, propertyName, context, redacted);
            return JsonValue.Create(sanitized);
        }

        return node.DeepClone();
    }

    private static bool IsUnauthorizedStation(JsonObject? obj, McpRedactionContext context)
    {
        if (obj is null)
        {
            return false;
        }

        if (context.AllowedStationIds is not null && TryGetInt(obj, "stationId", out var stationId))
        {
            return !context.AllowedStationIds.Contains(stationId);
        }

        if (context.AllowedStationCodes is not null && TryGetString(obj, "stationCode", out var stationCode))
        {
            return !context.AllowedStationCodes.Contains(stationCode!);
        }

        return false;
    }

    private static bool TryGetInt(JsonObject obj, string key, out int value)
    {
        value = 0;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jsonValue)
        {
            return false;
        }
        if (jsonValue.TryGetValue<int>(out value))
        {
            return true;
        }
        if (jsonValue.TryGetValue<long>(out var longValue))
        {
            value = (int)longValue;
            return true;
        }
        return false;
    }

    private static bool TryGetString(JsonObject obj, string key, out string? value)
    {
        value = null;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue jsonValue)
        {
            return false;
        }
        return jsonValue.TryGetValue<string>(out value);
    }

    private static string SanitizeText(string text, string? propertyName, McpRedactionContext context, List<string> redacted)
    {
        if (!context.MaskSensitive)
        {
            return text;
        }

        var normalized = NormalizeName(propertyName);
        if (PrivacyFieldNames.Contains(normalized))
        {
            redacted.Add(propertyName ?? "privacy");
            return McpSensitiveData.MaskPrivacy(text);
        }

        if (AdminOnlyFields.Contains(normalized) || normalized.Contains("ip", StringComparison.Ordinal) && IPAddress.TryParse(text, out _))
        {
            redacted.Add(propertyName ?? "ip");
            return McpSensitiveData.MaskIp(text, true) ?? "***";
        }

        var sanitized = McpSensitiveData.SanitizeErrorText(text, true) ?? "";
        if (WindowsPathPattern.IsMatch(sanitized) || UncPathPattern.IsMatch(sanitized) || UnixPathPattern.IsMatch(sanitized))
        {
            sanitized = WindowsPathPattern.Replace(sanitized, "[内部路径已隐藏]");
            sanitized = UncPathPattern.Replace(sanitized, "[内部路径已隐藏]");
            sanitized = UnixPathPattern.Replace(sanitized, "[内部路径已隐藏]");
            redacted.Add(propertyName ?? "text.path");
        }

        if (EmailPattern.IsMatch(sanitized) || PhonePattern.IsMatch(sanitized))
        {
            sanitized = EmailPattern.Replace(sanitized, match => McpSensitiveData.MaskPrivacy(match.Value));
            sanitized = PhonePattern.Replace(sanitized, match => McpSensitiveData.MaskPrivacy(match.Value));
            redacted.Add(propertyName ?? "text.privacy");
        }

        return sanitized;
    }

    private static string NormalizeName(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? ""
            : name.Replace("_", "").Replace("-", "").Trim();
}
