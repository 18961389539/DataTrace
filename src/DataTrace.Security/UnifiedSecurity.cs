using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DataTrace.Security;

/// <summary>统一安全响应头策略：Web 层只负责写入，策略本身集中在 Security 模块便于复用与测试。</summary>
public sealed record SecurityHeaderPolicy
{
    public static readonly SecurityHeaderPolicy Default = new();

    public string ContentSecurityPolicy { get; init; } =
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline' 'unsafe-eval' https://cdn.jsdelivr.net; " +
        "style-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; " +
        "font-src 'self' data: https://cdn.jsdelivr.net; " +
        "img-src 'self' data: blob:; " +
        "connect-src 'self' ws: wss:; " +
        "frame-ancestors 'self'; base-uri 'self'; form-action 'self'; object-src 'none'";

    public string XContentTypeOptions { get; init; } = "nosniff";
    public string ReferrerPolicy { get; init; } = "strict-origin-when-cross-origin";
    public string PermissionsPolicy { get; init; } = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    public string XFrameOptions { get; init; } = "SAMEORIGIN";
    public string HstsValue { get; init; } = "max-age=31536000; includeSubDomains";
    public bool EnableHsts { get; init; } = true;

    public IReadOnlyDictionary<string, string> BuildHeaders(bool isHttps)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Security-Policy"] = ContentSecurityPolicy,
            ["X-Content-Type-Options"] = XContentTypeOptions,
            ["Referrer-Policy"] = ReferrerPolicy,
            ["Permissions-Policy"] = PermissionsPolicy,
            ["X-Frame-Options"] = XFrameOptions
        };
        if (isHttps && EnableHsts)
        {
            headers["Strict-Transport-Security"] = HstsValue;
        }
        return headers;
    }
}

/// <summary>统一 URL 白名单与外部跳转检查：防止开放重定向、javascript/data/file 协议与白名单绕过。</summary>
public sealed record UrlPolicyOptions
{
    public IReadOnlyCollection<string> AllowedExternalHosts { get; init; } = [];
    public bool AllowRelative { get; init; } = true;
    public bool AllowHttp { get; init; } = false;
    public bool AllowExternal { get; init; } = false;
}

public sealed record UrlValidationResult(bool Allowed, string? Reason, Uri? ResolvedUri = null);

public static class UrlAllowlist
{
    private static readonly Regex HostPattern = new(@"^[a-z0-9.-]+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static UrlValidationResult Validate(string? url, UrlPolicyOptions policy, string? baseOrigin = null)
    {
        policy ??= new UrlPolicyOptions();
        if (string.IsNullOrWhiteSpace(url))
        {
            return new UrlValidationResult(false, "URL 为空");
        }
        var value = url.Trim();
        if (value.Any(c => char.IsControl(c)))
        {
            return new UrlValidationResult(false, "URL 包含控制字符");
        }
        if (value.Contains('\\'))
        {
            return new UrlValidationResult(false, "URL 不允许包含反斜杠");
        }
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return new UrlValidationResult(false, "URL 不允许协议相对跳转");
        }

        if (!Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out var uri))
        {
            return new UrlValidationResult(false, "URL 格式非法");
        }

        if (!uri.IsAbsoluteUri)
        {
            if (!policy.AllowRelative)
            {
                return new UrlValidationResult(false, "不允许相对地址");
            }
            if (value.StartsWith('/') && value.StartsWith("/\\", StringComparison.Ordinal))
            {
                return new UrlValidationResult(false, "相对地址非法");
            }
            return new UrlValidationResult(true, null, uri);
        }

        if (uri.Scheme is "javascript" or "data" or "vbscript" or "file")
        {
            return new UrlValidationResult(false, $"禁止的协议：{uri.Scheme}");
        }

        if (uri.Scheme == Uri.UriSchemeMailto)
        {
            return policy.AllowExternal ? new UrlValidationResult(true, null, uri) : new UrlValidationResult(false, "不允许外部 mailto 跳转");
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(policy.AllowHttp && uri.Scheme == Uri.UriSchemeHttp))
        {
            return new UrlValidationResult(false, $"协议不在白名单：{uri.Scheme}");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return new UrlValidationResult(false, "URL 不允许携带用户信息");
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (!HostPattern.IsMatch(host))
        {
            return new UrlValidationResult(false, "主机名非法");
        }

        if (!policy.AllowExternal && policy.AllowedExternalHosts.Count == 0)
        {
            // 仅允许同源（baseOrigin 的主机与协议）。
            if (string.IsNullOrWhiteSpace(baseOrigin) || !Uri.TryCreate(baseOrigin, UriKind.Absolute, out var origin))
            {
                return new UrlValidationResult(false, "未配置允许的外部主机");
            }
            if (!string.Equals(origin.Scheme, uri.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(origin.IdnHost.TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase)
                || origin.Port != uri.Port)
            {
                return new UrlValidationResult(false, "不允许跳转到外部域名");
            }
            return new UrlValidationResult(true, null, uri);
        }

        if (policy.AllowExternal)
        {
            return new UrlValidationResult(true, null, uri);
        }

        var allowed = policy.AllowedExternalHosts.Any(h => HostMatches(host, h, uri.Port));
        return allowed
            ? new UrlValidationResult(true, null, uri)
            : new UrlValidationResult(false, $"主机不在白名单：{host}");
    }

    public static bool IsAllowed(string? url, IEnumerable<string> allowedHosts, bool allowRelative = true, bool allowHttp = false)
        => Validate(url, new UrlPolicyOptions
        {
            AllowedExternalHosts = allowedHosts.ToList(),
            AllowRelative = allowRelative,
            AllowHttp = allowHttp
        }, baseOrigin: "https://localhost").Allowed;

    /// <summary>统一安全跳转：校验通过返回规范化地址，否则返回 fallback（内部地址）。</summary>
    public static string SafeRedirect(string? returnUrl, string fallback, UrlPolicyOptions? policy = null, string? baseOrigin = null)
    {
        if (string.IsNullOrWhiteSpace(fallback) || !fallback.StartsWith('/') || fallback.StartsWith("//", StringComparison.Ordinal) || fallback.Contains('\\'))
        {
            fallback = "/";
        }
        var result = Validate(returnUrl, policy ?? new UrlPolicyOptions(), baseOrigin);
        if (!result.Allowed || result.ResolvedUri is null)
        {
            return fallback;
        }
        return result.ResolvedUri.IsAbsoluteUri ? result.ResolvedUri.ToString() : returnUrl!.Trim();
    }

    public static string? SanitizeLinkAttribute(string? url, UrlPolicyOptions? policy = null)
        => Validate(url, policy ?? new UrlPolicyOptions(), baseOrigin: "https://localhost").Allowed ? url?.Trim() : null;

    private static bool HostMatches(string host, string allowed, int port)
    {
        var pattern = allowed.Trim();
        if (pattern == "*")
        {
            return false; // 明确禁止通配所有外部主机
        }
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            var suffix = pattern[1..]; // ".example.com"
            return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && host.Length > suffix.Length;
        }
        // 允许配置 host 或 host:port
        var colon = pattern.LastIndexOf(':');
        if (colon > 0 && int.TryParse(pattern[(colon + 1)..], out var allowedPort))
        {
            return port == allowedPort && string.Equals(host, pattern[..colon], StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>统一 CSRF 令牌服务：HMAC 签名、绑定用户身份、带时间戳过期，支持 Header/表单双提交校验。</summary>
public sealed class CsrfTokenService
{
    public const string DefaultHeaderName = "X-CSRF-Token";
    public const string DefaultFormFieldName = "__RequestVerificationToken";
    public const string DefaultCookieName = ".DataTrace.Csrf";

    private readonly byte[] _secret;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lifetime;

    public CsrfTokenService(byte[] secret, TimeProvider? clock = null, TimeSpan? lifetime = null)
    {
        if (secret is null || secret.Length < 32)
        {
            throw new ArgumentException("CSRF 密钥至少需要 32 字节。", nameof(secret));
        }
        _secret = secret.ToArray();
        _clock = clock ?? TimeProvider.System;
        _lifetime = lifetime is { } custom && custom > TimeSpan.Zero ? custom : TimeSpan.FromHours(2);
    }

    public string IssueToken(string identity, string? nonce = null)
    {
        identity ??= "";
        nonce = string.IsNullOrWhiteSpace(nonce) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) : nonce!;
        var stamp = _clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var payload = $"v1.{stamp}.{nonce}.{identity}";
        var signature = Convert.ToHexString(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        return $"v1.{stamp}.{nonce}.{signature}";
    }

    public bool ValidateToken(string identity, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }
        var parts = token.Split('.');
        if (parts.Length != 4 || parts[0] != "v1")
        {
            return false;
        }
        if (!long.TryParse(parts[1], out var stamp))
        {
            return false;
        }
        var issuedAt = DateTimeOffset.FromUnixTimeSeconds(stamp);
        var now = _clock.GetUtcNow();
        if (issuedAt > now.AddMinutes(5) || now - issuedAt > _lifetime)
        {
            return false;
        }
        var payload = $"v1.{parts[1]}.{parts[2]}.{identity ?? ""}";
        var expected = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(payload));
        byte[] actual;
        try
        {
            actual = Convert.FromHexString(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>校验每次状态变更请求：请求方法必须受保护、Cookie 与 Header/表单令牌一致且签名有效。</summary>
    public CsrfValidationResult ValidateRequest(
        string method,
        string? cookieToken,
        string? submittedToken,
        string identity)
    {
        if (!CsrfPolicy.IsStateChangingMethod(method))
        {
            return new CsrfValidationResult(true, null);
        }
        if (string.IsNullOrWhiteSpace(cookieToken) || string.IsNullOrWhiteSpace(submittedToken))
        {
            return new CsrfValidationResult(false, "缺少 CSRF 令牌");
        }
        var cookieBytes = Encoding.UTF8.GetBytes(cookieToken);
        var submittedBytes = Encoding.UTF8.GetBytes(submittedToken);
        if (!CryptographicOperations.FixedTimeEquals(cookieBytes, submittedBytes))
        {
            return new CsrfValidationResult(false, "CSRF 令牌不匹配");
        }
        return ValidateToken(identity, submittedToken)
            ? new CsrfValidationResult(true, null)
            : new CsrfValidationResult(false, "CSRF 令牌无效或已过期");
    }
}

public sealed record CsrfValidationResult(bool Allowed, string? Reason);

public static class CsrfPolicy
{
    private static readonly HashSet<string> SafeMethods = new(StringComparer.OrdinalIgnoreCase) { "GET", "HEAD", "OPTIONS", "TRACE" };

    public static bool IsStateChangingMethod(string? method)
        => !string.IsNullOrWhiteSpace(method) && !SafeMethods.Contains(method.Trim());

    public static bool IsSameOrigin(string? originOrReferer, string? expectedOrigin)
    {
        if (string.IsNullOrWhiteSpace(originOrReferer))
        {
            return false;
        }
        if (!Uri.TryCreate(originOrReferer, UriKind.Absolute, out var actual)
            || !Uri.TryCreate(expectedOrigin, UriKind.Absolute, out var expected))
        {
            return false;
        }
        return string.Equals(actual.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(actual.IdnHost, expected.IdnHost, StringComparison.OrdinalIgnoreCase)
               && actual.Port == expected.Port;
    }
}

/// <summary>统一敏感操作确认：按操作风险等级要求二次确认/重新认证/输入确认短语，并生成一次性确认票。</summary>
public enum SensitiveOperationRisk
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3
}

public sealed record SensitiveOperationRule(
    string Operation,
    SensitiveOperationRisk Risk,
    bool RequireReauthentication = false,
    bool RequireTypedPhrase = false,
    string? RequiredPhrase = null,
    TimeSpan? Validity = null);

public sealed record SensitiveOperationTicket(
    string TicketId,
    string Operation,
    string UserId,
    DateTimeOffset IssuedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public static class SensitiveOperationPolicy
{
    public static readonly IReadOnlyDictionary<string, SensitiveOperationRule> DefaultRules =
        new Dictionary<string, SensitiveOperationRule>(StringComparer.OrdinalIgnoreCase)
        {
            ["alarm_acknowledge"] = new("alarm_acknowledge", SensitiveOperationRisk.Low),
            ["quality_review"] = new("quality_review", SensitiveOperationRisk.Medium, RequireReauthentication: true),
            ["config_publish"] = new("config_publish", SensitiveOperationRisk.High, RequireReauthentication: true, RequireTypedPhrase: true, RequiredPhrase: "PUBLISH"),
            ["backup_restore"] = new("backup_restore", SensitiveOperationRisk.Critical, RequireReauthentication: true, RequireTypedPhrase: true, RequiredPhrase: "RESTORE"),
            ["user_role_change"] = new("user_role_change", SensitiveOperationRisk.Critical, RequireReauthentication: true, RequireTypedPhrase: true, RequiredPhrase: "CHANGE ROLE"),
            ["mcp_token_revoke"] = new("mcp_token_revoke", SensitiveOperationRisk.High, RequireReauthentication: true)
        };

    public static SensitiveOperationRule Resolve(string operation)
        => DefaultRules.TryGetValue(operation, out var rule)
            ? rule
            : new SensitiveOperationRule(operation, SensitiveOperationRisk.Medium, RequireReauthentication: true);
}

public sealed class SensitiveOperationGuard
{
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, (SensitiveOperationTicket Ticket, SensitiveOperationRule Rule)> _tickets = new(StringComparer.OrdinalIgnoreCase);

    public SensitiveOperationGuard(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    public SensitiveOperationTicket Issue(string operation, string userId, bool reauthenticated, string? typedPhrase = null)
    {
        var rule = SensitiveOperationPolicy.Resolve(operation);
        if (rule.RequireReauthentication && !reauthenticated)
        {
            throw new InvalidOperationException($"操作 {operation} 需要重新认证后才能确认。");
        }
        if (rule.RequireTypedPhrase && !string.Equals(typedPhrase?.Trim(), rule.RequiredPhrase, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"操作 {operation} 需要输入确认短语 {rule.RequiredPhrase}。");
        }
        var now = _clock.GetUtcNow();
        var ticket = new SensitiveOperationTicket(
            Guid.NewGuid().ToString("N"),
            operation,
            userId,
            now,
            now.Add(rule.Validity ?? TimeSpan.FromMinutes(5)));
        _tickets[ticket.TicketId] = (ticket, rule);
        return ticket;
    }

    public bool Confirm(string operation, string userId, SensitiveOperationTicket? ticket)
    {
        if (ticket is null || !_tickets.TryGetValue(ticket.TicketId, out var stored))
        {
            return false;
        }
        if (!string.Equals(stored.Ticket.Operation, operation, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(stored.Ticket.UserId, userId, StringComparison.Ordinal)
            || stored.Ticket.ExpiresAtUtc <= _clock.GetUtcNow())
        {
            _tickets.Remove(ticket.TicketId);
            return false;
        }
        _tickets.Remove(ticket.TicketId);
        return true;
    }
}
