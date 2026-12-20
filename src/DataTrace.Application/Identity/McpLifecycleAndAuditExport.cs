using System.Text;
using System.Text.Json;

namespace DataTrace.Application.Identity;

/// <summary>MCP 令牌生命周期摘要：创建、摘要查看、过期、轮换、撤销、最近使用、IP、调用/失败次数与角色。</summary>
public sealed record McpTokenLifecycleSummary(
    int Id,
    string UserName,
    IReadOnlyList<string> Roles,
    string Name,
    string Prefix,
    IReadOnlyList<string> Scopes,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    DateTime? RevokedAt,
    string? RevokedBy,
    DateTime? LastUsedAt,
    string? LastUsedIp,
    int UseCount,
    int FailureCount,
    bool NeedsRotation,
    string Status)
{
    public bool IsActive => RevokedAt is null && ExpiresAt > DateTime.Now;

    /// <summary>日志/界面只展示前缀与末两位掩码，绝不包含令牌原文。</summary>
    public string MaskedPrefix => $"{Prefix}***";
}

public sealed record McpTokenLifecyclePolicy(
    int RotationWarningDays = 7,
    int MaxLifetimeDays = 90,
    bool RequireMinimalScopes = true,
    bool RevokeOnUserDisable = true,
    bool AllowWriteScope = true)
{
    public static McpTokenLifecyclePolicy Default { get; } = new();
}

/// <summary>MCP 令牌生命周期规则：过期/轮换提示、最小权限 Scope 规范化、令牌脱敏。</summary>
public static class McpTokenLifecycleRules
{
    public static McpTokenLifecycleSummary Summarize(
        McpTokenSummary token,
        DateTime now,
        IReadOnlyList<string>? roles = null,
        int failureCount = 0,
        McpTokenLifecyclePolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        policy ??= McpTokenLifecyclePolicy.Default;
        var needsRotation = token.RevokedAt is null
                            && token.ExpiresAt > now
                            && token.ExpiresAt - now <= TimeSpan.FromDays(Math.Max(1, policy.RotationWarningDays));
        var status = token.RevokedAt is not null
            ? "已撤销"
            : token.ExpiresAt <= now ? "已过期" : needsRotation ? "待轮换" : "有效";
        return new McpTokenLifecycleSummary(
            token.Id,
            token.UserName,
            roles ?? [],
            token.Name,
            token.Prefix,
            token.Scopes,
            token.CreatedAt,
            token.ExpiresAt,
            token.RevokedAt,
            null,
            token.LastUsedAt,
            token.LastUsedIp,
            token.UseCount,
            failureCount,
            needsRotation,
            status);
    }

    /// <summary>规范化并校验 scope：只允许已知 scope，去重；禁止未实现写入工具时申请 write。</summary>
    public static IReadOnlyList<string> NormalizeScopes(
        IReadOnlyList<string>? requested,
        McpTokenLifecyclePolicy? policy = null)
    {
        policy ??= McpTokenLifecyclePolicy.Default;
        var scopes = (requested ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (scopes.Count == 0)
        {
            throw new InvalidOperationException("MCP 令牌至少需要一个 scope（read 或 write）。");
        }

        if (scopes.Any(s => !McpScopes.IsKnown(s)))
        {
            throw new InvalidOperationException("scope 只能包含 read 或 write。");
        }

        if (!policy.AllowWriteScope && scopes.Contains(McpScopes.Write))
        {
            throw new InvalidOperationException("当前环境未启用 MCP 写入工具，不能申请 write scope。");
        }

        if (policy.RequireMinimalScopes && scopes.Contains(McpScopes.Write) && !scopes.Contains(McpScopes.Read))
        {
            scopes = [McpScopes.Write];
        }

        return scopes;
    }

    public static DateTime EffectiveExpiry(DateTime createdAt, int lifetimeDays, McpTokenLifecyclePolicy? policy = null)
    {
        policy ??= McpTokenLifecyclePolicy.Default;
        var days = Math.Clamp(lifetimeDays, 1, Math.Max(1, policy.MaxLifetimeDays));
        return createdAt.AddDays(days);
    }

    /// <summary>令牌脱敏：保留前缀，其余全部掩码；用于日志与审计。</summary>
    public static string RedactToken(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return "(empty)";
        }

        var prefix = plaintext.Length <= 6 ? plaintext[..Math.Min(2, plaintext.Length)] : plaintext[..6];
        return $"{prefix}***";
    }

    public static bool ContainsPlaintext(string? logText, string? plaintext)
        => !string.IsNullOrEmpty(logText)
           && !string.IsNullOrEmpty(plaintext)
           && logText.Contains(plaintext, StringComparison.Ordinal);
}

public sealed record SecurityAuditEntry(
    long Id,
    DateTime OccurredAtUtc,
    string Actor,
    string SourceIp,
    string UserAgent,
    string SessionId,
    string RequestId,
    string Action,
    string TargetType,
    string TargetId,
    string? OldValueSummary,
    string? NewValueSummary,
    bool Succeeded,
    string? FailureReason,
    string? CorrelationId = null);

public sealed class SecurityAuditQuery
{
    public string? Actor { get; init; }
    public string? SourceIp { get; init; }
    public string? Action { get; init; }
    public string? TargetType { get; init; }
    public DateTime? FromUtc { get; init; }
    public DateTime? ToUtc { get; init; }
    public bool? OnlyFailures { get; init; }
    public int Take { get; init; } = 500;
}

/// <summary>安全审计导出：完整字段查询，支持 JSON/CSV，并对令牌、密码等敏感字段脱敏。</summary>
public static class SecurityAuditExporter
{
    private static readonly string[] SensitiveMarkers =
    [
        "token", "password", "secret", "plaintext", "authorization", "cookie", "apikey", "api_key"
    ];

    public static IReadOnlyList<SecurityAuditEntry> Filter(IEnumerable<SecurityAuditEntry> entries, SecurityAuditQuery query)
    {
        var result = entries ?? [];
        if (!string.IsNullOrWhiteSpace(query.Actor))
        {
            result = result.Where(x => string.Equals(x.Actor, query.Actor.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query.SourceIp))
        {
            result = result.Where(x => string.Equals(x.SourceIp, query.SourceIp.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query.Action))
        {
            result = result.Where(x => string.Equals(x.Action, query.Action.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query.TargetType))
        {
            result = result.Where(x => string.Equals(x.TargetType, query.TargetType.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (query.FromUtc is { } from)
        {
            result = result.Where(x => x.OccurredAtUtc >= from);
        }

        if (query.ToUtc is { } to)
        {
            result = result.Where(x => x.OccurredAtUtc <= to);
        }

        if (query.OnlyFailures == true)
        {
            result = result.Where(x => !x.Succeeded);
        }

        return result
            .OrderByDescending(x => x.OccurredAtUtc)
            .Take(Math.Max(1, query.Take))
            .ToList();
    }

    public static string ToJson(IEnumerable<SecurityAuditEntry> entries)
        => JsonSerializer.Serialize(
            entries.Select(Sanitize).ToList(),
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    public static string ToCsv(IEnumerable<SecurityAuditEntry> entries)
    {
        var builder = new StringBuilder();
        builder.AppendLine("Id,OccurredAtUtc,Actor,SourceIp,UserAgent,SessionId,RequestId,Action,TargetType,TargetId,OldValueSummary,NewValueSummary,Succeeded,FailureReason,CorrelationId");
        foreach (var entry in entries.Select(Sanitize))
        {
            builder.AppendLine(string.Join(',',
                entry.Id.ToString(),
                Csv(entry.OccurredAtUtc.ToString("O")),
                Csv(entry.Actor),
                Csv(entry.SourceIp),
                Csv(entry.UserAgent),
                Csv(entry.SessionId),
                Csv(entry.RequestId),
                Csv(entry.Action),
                Csv(entry.TargetType),
                Csv(entry.TargetId),
                Csv(entry.OldValueSummary),
                Csv(entry.NewValueSummary),
                entry.Succeeded ? "true" : "false",
                Csv(entry.FailureReason),
                Csv(entry.CorrelationId)));
        }

        return builder.ToString();
    }

    /// <summary>把旧值/新值摘要中的令牌、密码等敏感字段替换为掩码。</summary>
    public static SecurityAuditEntry Sanitize(SecurityAuditEntry entry)
        => entry with
        {
            OldValueSummary = SanitizeText(entry.OldValueSummary),
            NewValueSummary = SanitizeText(entry.NewValueSummary),
            FailureReason = SanitizeText(entry.FailureReason)
        };

    public static string? SanitizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var lowered = text.ToLowerInvariant();
        if (SensitiveMarkers.Any(m => lowered.Contains(m, StringComparison.Ordinal))
            && (text.Contains("dtmcp_", StringComparison.Ordinal) || text.Contains("=", StringComparison.Ordinal) || text.Contains(":", StringComparison.Ordinal)))
        {
            return "[REDACTED]";
        }

        return text;
    }

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var safe = value.Replace("\r", " ").Replace("\n", " ");
        if (safe.Contains(',') || safe.Contains('"'))
        {
            return $"\"{safe.Replace("\"", "\"\"")}\"";
        }

        return safe;
    }
}
