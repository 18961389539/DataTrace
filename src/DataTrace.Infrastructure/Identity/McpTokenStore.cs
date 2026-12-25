using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Identity;

public sealed class McpTokenStore(
    IDbContextFactory<ConfigDbContext> dbFactory,
    UserManager<ApplicationUser> users,
    IAuditLogger audit,
    ILogger<McpTokenStore> logger,
    IIdentitySessionValidator? validator = null) : IMcpTokenStore
{
    private static readonly TimeSpan LastUsedWriteInterval = TimeSpan.FromMinutes(5);
    private const string TokenPrefix = "dtmcp_";
    public const int MaxForcedLifetimeDays = 90;

    /// <summary>令牌管理属管理员操作：服务端重新按当前 Identity 账号与统一授权矩阵复核发起人。</summary>
    private async Task RequireTokenAdminAsync(string actor, CancellationToken cancellationToken)
    {
        if (validator is null)
        {
            return;
        }

        var result = await validator.ValidateActorAsync(actor, AppPermission.UserManage, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsValid)
        {
            throw new ConfigurationAuthorizationException(
                result.FailureReason ?? "当前账号没有管理 MCP 令牌的权限，操作已拒绝");
        }
    }

    public async Task<IReadOnlyList<McpTokenSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.McpAccessTokens.AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(ToSummary).ToList();
    }

    public async Task<CreatedMcpToken> CreateAsync(
        string userName,
        string name,
        IReadOnlyList<string> scopes,
        int lifetimeDays,
        string actor,
        CancellationToken cancellationToken = default)
    {
        userName = (userName ?? "").Trim();
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            throw new InvalidOperationException("令牌用途不能为空。");
        }
        if (name.Length > 100)
        {
            throw new InvalidOperationException("令牌用途不能超过 100 个字符。");
        }
        if (lifetimeDays is < 1 or > MaxForcedLifetimeDays)
        {
            throw new InvalidOperationException($"有效期必须在 1–{MaxForcedLifetimeDays} 天之间（强制过期策略）。");
        }
        if (scopes.Count == 0 || scopes.Any(s => !McpScopes.IsKnown(s)))
        {
            throw new InvalidOperationException("存在不支持的 scope。");
        }
        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);

        var user = await users.FindByNameAsync(userName).ConfigureAwait(false)
            ?? throw new InvalidOperationException("绑定用户不存在。");
        if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            throw new InvalidOperationException("绑定用户已被锁定，不能创建令牌。");
        }

        var secret = CreateSecret();
        var now = DateTime.Now;
        var effectiveScopes = scopes.Contains(McpScopes.Write, StringComparer.OrdinalIgnoreCase)
            ? scopes.Concat(McpScopes.All).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : scopes.ToList();
        var entity = new McpAccessToken
        {
            UserName = user.UserName ?? userName,
            Name = name,
            Prefix = secret[..8],
            TokenHash = Hash(secret),
            Scopes = string.Join(',', effectiveScopes.Distinct(StringComparer.OrdinalIgnoreCase)),
            CreatedAt = now,
            CreatedBy = actor,
            ExpiresAt = now.AddDays(lifetimeDays)
        };

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.McpAccessTokens.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var summary = ToSummary(entity);
        await WriteAuditAsync(
            actor,
            "mcp.token.create",
            entity.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null,
            JsonSerializer.Serialize(new { entity.UserName, entity.Name, entity.Scopes, entity.ExpiresAt }),
            cancellationToken).ConfigureAwait(false);

        return new CreatedMcpToken(summary, $"{TokenPrefix}{entity.Id}_{secret}");
    }

    public async Task<bool> RevokeAsync(int id, string actor, CancellationToken cancellationToken = default)
    {
        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.McpAccessTokens.FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return false;
        }
        if (entity.RevokedAt is null)
        {
            entity.RevokedAt = DateTime.Now;
            entity.RevokedBy = actor;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await BumpBoundUserPermissionVersionAsync(entity.UserName, cancellationToken).ConfigureAwait(false);
            await WriteAuditAsync(
                actor,
                "mcp.token.revoke",
                entity.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                JsonSerializer.Serialize(new { entity.UserName, entity.Name }),
                null,
                cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    public async Task<CreatedMcpToken?> RotateAsync(int id, string actor, CancellationToken cancellationToken = default)
    {
        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var old = await db.McpAccessTokens.FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (old is null || old.RevokedAt is not null)
        {
            return null;
        }

        var user = await users.FindByNameAsync(old.UserName).ConfigureAwait(false)
            ?? throw new InvalidOperationException("绑定用户不存在。");
        if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            throw new InvalidOperationException("绑定用户已被锁定，不能轮换令牌。");
        }

        var lifetimeDays = (int)Math.Clamp(
            Math.Ceiling((old.ExpiresAt - old.CreatedAt).TotalDays), 1, 365);
        var now = DateTime.Now;
        var secret = CreateSecret();
        var replacement = new McpAccessToken
        {
            UserName = old.UserName,
            Name = old.Name,
            Prefix = secret[..8],
            TokenHash = Hash(secret),
            Scopes = old.Scopes,
            CreatedAt = now,
            CreatedBy = actor,
            ExpiresAt = now.AddDays(lifetimeDays)
        };
        old.RevokedAt = now;
        old.RevokedBy = actor;
        db.McpAccessTokens.Add(replacement);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpBoundUserPermissionVersionAsync(old.UserName, cancellationToken).ConfigureAwait(false);

        await WriteAuditAsync(
            actor,
            "mcp.token.rotate",
            replacement.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonSerializer.Serialize(new { oldId = old.Id, old.UserName, old.Name }),
            JsonSerializer.Serialize(new
            {
                newId = replacement.Id,
                replacement.UserName,
                replacement.Name,
                replacement.Scopes,
                replacement.ExpiresAt
            }),
            cancellationToken).ConfigureAwait(false);

        return new CreatedMcpToken(ToSummary(replacement), $"{TokenPrefix}{replacement.Id}_{secret}");
    }

    public async Task<int> RevokeAllAsync(string actor, CancellationToken cancellationToken = default)
    {
        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var active = await db.McpAccessTokens
            .Where(x => x.RevokedAt == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (active.Count == 0)
        {
            return 0;
        }

        var now = DateTime.Now;
        foreach (var entity in active)
        {
            entity.RevokedAt = now;
            entity.RevokedBy = actor;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var userName in active.Select(x => x.UserName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await BumpBoundUserPermissionVersionAsync(userName, cancellationToken).ConfigureAwait(false);
        }

        await WriteAuditAsync(
            actor,
            "mcp.token.revoke_all",
            "all",
            JsonSerializer.Serialize(new { count = active.Count, ids = active.Select(x => x.Id).ToArray() }),
            null,
            cancellationToken).ConfigureAwait(false);
        return active.Count;
    }

    public async Task<int> RevokeBatchAsync(
        IReadOnlyCollection<int> ids,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (ids is null || ids.Count == 0)
        {
            return 0;
        }

        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        var idSet = ids.Distinct().ToList();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var active = await db.McpAccessTokens
            .Where(x => idSet.Contains(x.Id) && x.RevokedAt == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (active.Count == 0)
        {
            return 0;
        }

        var now = DateTime.Now;
        foreach (var entity in active)
        {
            entity.RevokedAt = now;
            entity.RevokedBy = actor;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var userName in active.Select(x => x.UserName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await BumpBoundUserPermissionVersionAsync(userName, cancellationToken).ConfigureAwait(false);
        }

        await WriteAuditAsync(
            actor,
            "mcp.token.revoke_batch",
            string.Join(',', active.Select(x => x.Id)),
            JsonSerializer.Serialize(new { count = active.Count, ids = active.Select(x => x.Id).ToArray() }),
            null,
            cancellationToken).ConfigureAwait(false);
        return active.Count;
    }

    public async Task<int> RevokeByUserAsync(
        string userName,
        string actor,
        CancellationToken cancellationToken = default)
    {
        userName = (userName ?? "").Trim();
        if (string.IsNullOrEmpty(userName))
        {
            return 0;
        }

        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var active = await db.McpAccessTokens
            .Where(x => x.RevokedAt == null && x.UserName == userName)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (active.Count == 0)
        {
            return 0;
        }

        var now = DateTime.Now;
        foreach (var entity in active)
        {
            entity.RevokedAt = now;
            entity.RevokedBy = actor;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpBoundUserPermissionVersionAsync(userName, cancellationToken).ConfigureAwait(false);

        await WriteAuditAsync(
            actor,
            "mcp.token.revoke_user",
            userName,
            JsonSerializer.Serialize(new { count = active.Count, ids = active.Select(x => x.Id).ToArray() }),
            null,
            cancellationToken).ConfigureAwait(false);
        return active.Count;
    }

    public async Task<int> RevokeExpiredAsync(string actor, CancellationToken cancellationToken = default)
    {
        await RequireTokenAdminAsync(actor, cancellationToken).ConfigureAwait(false);
        var now = DateTime.Now;
        var maxCreatedCutoff = now.AddDays(-MaxForcedLifetimeDays);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var expired = await db.McpAccessTokens
            .Where(x => x.RevokedAt == null && (x.ExpiresAt <= now || x.CreatedAt <= maxCreatedCutoff))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (expired.Count == 0)
        {
            return 0;
        }

        foreach (var entity in expired)
        {
            entity.RevokedAt = now;
            entity.RevokedBy = actor;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await WriteAuditAsync(
            actor,
            "mcp.token.revoke_expired",
            "expired",
            JsonSerializer.Serialize(new { count = expired.Count, ids = expired.Select(x => x.Id).ToArray() }),
            null,
            cancellationToken).ConfigureAwait(false);
        return expired.Count;
    }

    public async Task<McpTokenPrincipal?> ValidateAsync(
        string plaintext,
        string? sourceIp = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryParse(plaintext, out var id, out var secret))
        {
            return null;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.McpAccessTokens.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        var now = DateTime.Now;
        if (entity is null
            || entity.RevokedAt is not null
            || entity.ExpiresAt <= now
            || (now - entity.CreatedAt).TotalDays > MaxForcedLifetimeDays)
        {
            return null;
        }

        var boundUser = await users.FindByNameAsync(entity.UserName).ConfigureAwait(false);
        if (boundUser is null || boundUser.IsDisabled || await users.IsLockedOutAsync(boundUser).ConfigureAwait(false))
        {
            return null;
        }

        var expected = Convert.FromBase64String(entity.TokenHash);
        var actual = Convert.FromBase64String(Hash(secret));
        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return null;
        }

        await TouchLastUsedAsync(id, sourceIp, cancellationToken).ConfigureAwait(false);
        return new McpTokenPrincipal(
            entity.Id,
            entity.UserName,
            entity.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private async Task TouchLastUsedAsync(int id, string? sourceIp, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var entity = await db.McpAccessTokens.FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (entity is null)
            {
                return;
            }
            var now = DateTime.Now;
            var ip = string.IsNullOrWhiteSpace(sourceIp) ? null : sourceIp.Trim();
            if (ip is { Length: > 64 })
            {
                ip = ip[..64];
            }
            var recent = entity.LastUsedAt is { } last && now - last < LastUsedWriteInterval;
            if (!recent || !string.Equals(entity.LastUsedIp, ip, StringComparison.Ordinal))
            {
                entity.LastUsedAt = now;
                entity.LastUsedIp = ip;
            }
            // 使用次数每次成功鉴权都累计；最近使用时间/来源 IP 仍按间隔节流，避免高频查询放大写盘。
            entity.UseCount++;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 最近使用时间只是运维信息，写失败不能影响鉴权。
            logger.LogDebug(ex, "更新 MCP 令牌最近使用信息失败：{TokenId}", id);
        }
    }

    /// <summary>
    /// 令牌撤销/轮换后递增绑定用户的权限版本，使该用户的 Blazor 长连接在下次复核时察觉并重新登录。
    /// 绑定用户不存在时忽略；递增失败不能阻碍撤销本身。
    /// </summary>
    private async Task BumpBoundUserPermissionVersionAsync(string userName, CancellationToken cancellationToken)
    {
        try
        {
            var user = await users.FindByNameAsync(userName).ConfigureAwait(false);
            if (user is null)
            {
                return;
            }
            user.PermissionVersion++;
            await users.UpdateAsync(user).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "递增 MCP 令牌绑定用户权限版本失败：{UserName}", userName);
        }
    }

    private async Task WriteAuditAsync(
        string actor,
        string action,
        string entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken)
    {
        try
        {
            await audit.WriteAsync(
                actor,
                action,
                "McpAccessToken",
                entityKey,
                oldValue,
                newValue,
                cancellationToken,
                source: "MCP Token 管理").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "写入 MCP 令牌审计失败：{Action} {EntityKey}", action, entityKey);
        }
    }

    private static bool TryParse(string plaintext, out int id, out string secret)
    {
        id = 0;
        secret = "";
        if (string.IsNullOrWhiteSpace(plaintext) || !plaintext.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }
        var rest = plaintext[TokenPrefix.Length..];
        var separator = rest.IndexOf('_');
        if (separator <= 0 || separator == rest.Length - 1)
        {
            return false;
        }
        if (!int.TryParse(rest[..separator], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out id))
        {
            return false;
        }
        secret = rest[(separator + 1)..];
        return secret.Length is >= 20 and <= 128;
    }

    private static string CreateSecret()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string Hash(string secret)
        => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static McpTokenSummary ToSummary(McpAccessToken entity)
        => new(
            entity.Id,
            entity.Name,
            entity.UserName,
            entity.Prefix,
            entity.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            entity.CreatedAt,
            entity.ExpiresAt,
            entity.RevokedAt,
            entity.LastUsedAt,
            entity.LastUsedIp,
            entity.UseCount);
}
