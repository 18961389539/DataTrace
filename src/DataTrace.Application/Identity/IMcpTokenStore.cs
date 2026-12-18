namespace DataTrace.Application.Identity;

/// <summary>MCP 访问令牌的 scope。read 覆盖全部只读工具，write 为二期写入工具预留。</summary>
public static class McpScopes
{
    public const string Read = "read";
    public const string Write = "write";

    public static readonly IReadOnlyList<string> All = [Read, Write];

    public static bool IsKnown(string scope)
        => scope is Read or Write;
}

public sealed record McpTokenSummary(
    int Id,
    string Name,
    string UserName,
    string Prefix,
    IReadOnlyList<string> Scopes,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    DateTime? RevokedAt,
    DateTime? LastUsedAt,
    string? LastUsedIp,
    int UseCount = 0)
{
    public bool IsRevoked => RevokedAt is not null;

    public bool IsExpired(DateTime now) => ExpiresAt <= now;

    public bool IsActive(DateTime now) => RevokedAt is null && ExpiresAt > now;

    /// <summary>生命周期状态：已撤销 / 已过期 / 有效（自动过期由有效期判定）。</summary>
    public string LifecycleStatus(DateTime now)
        => RevokedAt is not null ? "已撤销" : ExpiresAt <= now ? "已过期" : "有效";
}

public sealed record CreatedMcpToken(McpTokenSummary Summary, string Plaintext);

/// <summary>认证通过后交给鉴权链的最小身份：绑定用户 + 令牌 scope。</summary>
public sealed record McpTokenPrincipal(int TokenId, string UserName, IReadOnlyList<string> Scopes);

public interface IMcpTokenStore
{
    Task<IReadOnlyList<McpTokenSummary>> ListAsync(CancellationToken cancellationToken = default);

    Task<CreatedMcpToken> CreateAsync(
        string userName,
        string name,
        IReadOnlyList<string> scopes,
        int lifetimeDays,
        string actor,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeAsync(int id, string actor, CancellationToken cancellationToken = default);

    /// <summary>轮换令牌：签发同用户同权限的新令牌并立即撤销旧令牌；令牌不存在或已撤销时返回 null。</summary>
    Task<CreatedMcpToken?> RotateAsync(int id, string actor, CancellationToken cancellationToken = default);

    /// <summary>撤销全部尚未撤销的令牌，返回本次撤销的数量。</summary>
    Task<int> RevokeAllAsync(string actor, CancellationToken cancellationToken = default);

    /// <summary>校验明文令牌；失败返回 null，不区分不存在、过期、撤销，避免信息泄漏。sourceIp 记录到最近使用来源。</summary>
    Task<McpTokenPrincipal?> ValidateAsync(
        string plaintext,
        string? sourceIp = null,
        CancellationToken cancellationToken = default);
}
