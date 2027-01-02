using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace DataTrace.Security;

/// <summary>
/// 统一敏感信息脱敏器：供日志格式化器与支持包导出共用。
/// 移除密码、AI API Key、MCP Token（dtmcp_...）、Bearer 令牌、证书私钥、连接串与凭据 URL。
/// </summary>
public static class SecretRedactor
{
    private static readonly Regex PrivateKeyBlock = new(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 只吞连接串自己的键值，避免把后面的 correlationId 等追踪字段一并抹掉。
    private static readonly Regex ConnectionString = new(
        @"(?i)\b(?:Server|Data Source|Host|Endpoint|Address|Network Address)\s*=\s*[^;'""\r\n]+(?:\s*;\s*(?:Server|Data Source|Host|Endpoint|Address|Addr|Network Address|Initial Catalog|Database|User ID|UID|User Id|User|Username|Password|PWD|Integrated Security|Trusted_Connection|Encrypt|TrustServerCertificate|Trust Server Certificate|MultipleActiveResultSets|Multiple Active Result Sets|Connect Timeout|Connection Timeout|Timeout|Application Name|App|Workstation ID|WSID|Pooling|Port|Ssl Mode|SslMode)\s*=\s*[^;'""\r\n]+)*",
        RegexOptions.Compiled);

    private static readonly Regex SensitiveAssignment = new(
        @"(?i)\b(password|passwd|pwd|secret|token|api[_-]?key|authorization|certificatepassword|private[_-]?key|client_secret)\b(\s*[:=]\s*)(""?)([^""\s,;}\]]+)",
        RegexOptions.Compiled);

    private static readonly Regex BearerToken = new(
        @"\bBearer\s+[A-Za-z0-9._~+/=-]{8,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex UrlCredentials = new(
        @"(?i)(\w+://)[^/\s:@]+:[^/\s@]+@",
        RegexOptions.Compiled);

    private static readonly Regex HighConfidenceToken = new(
        @"\b(?:dtmcp_[A-Za-z0-9_]{8,}|ghp_[A-Za-z0-9]{36}|github_pat_[A-Za-z0-9_]{40,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|sk-[A-Za-z0-9_-]{16,})\b",
        RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, byte> RuntimeSecrets = new(StringComparer.Ordinal);

    /// <summary>登记运行时加载的明文密钥（如 AI API Key），确保即使格式非标准 sk- 前缀也会被日志与支持包脱敏。</summary>
    public static void RegisterRuntimeSecret(string? secret)
    {
        if (!string.IsNullOrWhiteSpace(secret) && secret.Trim().Length >= 6)
        {
            RuntimeSecrets.TryAdd(secret.Trim(), 0);
        }
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var value = PrivateKeyBlock.Replace(text, "<private-key-redacted>");
        value = ConnectionString.Replace(value, "<connection-string-redacted>");
        value = BearerToken.Replace(value, "******");
        value = UrlCredentials.Replace(value, "$1<credentials-redacted>@");
        value = HighConfidenceToken.Replace(value, "<token-redacted>");
        value = SensitiveAssignment.Replace(value, m => $"{m.Groups[1].Value}{m.Groups[2].Value}\"<redacted>\"");

        foreach (var secret in RuntimeSecrets.Keys)
        {
            if (value.Contains(secret, StringComparison.Ordinal))
            {
                value = value.Replace(secret, "<secret-redacted>", StringComparison.Ordinal);
            }
        }

        return value;
    }
}
