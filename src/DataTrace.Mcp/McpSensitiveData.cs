using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>MCP 输出的敏感字段脱敏与错误信息脱敏。</summary>
public static partial class McpSensitiveData
{
    private static readonly Regex SecretPattern = new(
        @"(?i)(password|passwd|pwd|secret|token|apikey|api_key|connectionstring|certificatepassword|certpassword|plcpassword|credential|privatekey)\s*[=:]\s*[^;,\s]+",
        RegexOptions.Compiled);

    private static readonly Regex ErrorPathPattern = new(
        @"(?i)(?:[A-Za-z]:\\[^\s""']+|\\\\[^\s""']+|(?<!\w)/(?:var|etc|home|opt|app|srv|tmp|data|mnt|root)/[^\s""']+)",
        RegexOptions.Compiled);

    /// <summary>托盘码、流水号等追溯标识默认保留首尾各两位，中间用 *** 代替。</summary>
    public static string? MaskIdentifier(string? value, bool enabled)
    {
        if (!enabled || string.IsNullOrEmpty(value))
        {
            return value;
        }
        return value.Length switch
        {
            <= 2 => "***",
            <= 4 => value[..1] + "***",
            _ => value[..2] + "***" + value[^2..]
        };
    }

    /// <summary>来源 IP 只保留网段前缀，IPv4 保留前两段，IPv6 全部隐藏。</summary>
    public static string? MaskIp(string? value, bool enabled)
    {
        if (!enabled || string.IsNullOrEmpty(value))
        {
            return value;
        }
        if (!IPAddress.TryParse(value, out var address))
        {
            return "***";
        }
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var parts = value.Split('.');
            return parts.Length == 4 ? $"{parts[0]}.{parts[1]}.*.*" : "***";
        }
        return "***";
    }

    /// <summary>错误字段脱敏：去掉换行、遮蔽常见凭据、限制长度。</summary>
    public static string? SanitizeErrorText(string? value, bool enabled = true)
    {
        if (!enabled || string.IsNullOrEmpty(value))
        {
            return value;
        }
        var text = SecretPattern.Replace(value, "$1=***")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        if (ErrorPathPattern.IsMatch(text))
        {
            text = ErrorPathPattern.Replace(text, "[内部路径已隐藏]");
        }
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    /// <summary>用户隐私脱敏：邮箱保留首字符与域名，手机号保留前 3 后 2，其余内容按标识符脱敏。</summary>
    public static string MaskPrivacy(string? value, bool enabled = true)
    {
        if (!enabled || string.IsNullOrEmpty(value))
        {
            return value ?? "";
        }
        var at = value.IndexOf('@');
        if (at > 0 && at < value.Length - 1)
        {
            return value[..1] + "***@" + value[(at + 1)..];
        }
        var digits = value.Count(char.IsAsciiDigit);
        if (digits >= 7 && digits >= value.Length - 2)
        {
            var cleaned = new string(value.Where(char.IsAsciiDigit).ToArray());
            return cleaned.Length >= 7 ? $"{cleaned[..3]}****{cleaned[^2..]}" : "***";
        }
        return MaskIdentifier(value, true) ?? "***";
    }

    /// <summary>结构化客户端错误信封 JSON；message 已脱敏且不包含堆栈。</summary>
    public static string ForClientEnvelope(Exception exception, string? traceId)
    {
        var errorCode = McpErrorCodes.Classify(exception);
        var message = ForClient(exception, null);
        var envelope = new McpErrorEnvelope(
            "DT-MCP-001",
            errorCode,
            string.IsNullOrWhiteSpace(traceId) ? "" : traceId!,
            message,
            []);
        return System.Text.Json.JsonSerializer.Serialize(envelope, McpJson.Options);
    }

    /// <summary>返回给 MCP 客户端的错误：业务错误保留提示，内部异常只给通用文案 + traceId。</summary>
    public static string ForClient(Exception exception, string? traceId)
    {
        var message = exception switch
        {
            McpException => SanitizeErrorText(exception.Message) ?? "请求失败。",
            OperationCanceledException => "请求已取消或超时。",
            TimeoutException => "查询超时，请缩小查询范围后重试。",
            _ => "工具执行失败，请稍后重试。"
        };
        return string.IsNullOrWhiteSpace(traceId) ? message : $"{message}（traceId: {traceId}）";
    }

    /// <summary>写入内部审计的错误摘要：保留异常类型与脱敏后的短消息，便于排查。</summary>
    public static string ForAudit(Exception exception)
    {
        var message = SanitizeErrorText(exception.Message) ?? "";
        return $"{exception.GetType().Name}: {message}";
    }
}
