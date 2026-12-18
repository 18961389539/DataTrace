using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Infrastructure.Identity;
using DataTrace.Mcp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace DataTrace.Web.Security;

public sealed class McpTokenAuthenticationOptions : AuthenticationSchemeOptions
{
}

/// <summary>
/// 只接受 Authorization: Bearer dtmcp_... 的 MCP 认证。刻意不读取 Identity Cookie：
/// 浏览器携带的会话凭据不能用来调用工具，避免 CSRF/DNS rebinding 绕过。
/// </summary>
public sealed class McpTokenAuthenticationHandler(
    IOptionsMonitor<McpTokenAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IMcpTokenStore tokens,
    UserManager<ApplicationUser> users,
    IAuditLogger audit)
    : AuthenticationHandler<McpTokenAuthenticationOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var plaintext = header["Bearer ".Length..].Trim();
        var sourceIp = Context.Connection.RemoteIpAddress?.ToString();
        var token = await tokens.ValidateAsync(plaintext, sourceIp, Context.RequestAborted).ConfigureAwait(false);
        if (token is null)
        {
            await AuditFailureAsync("invalid_token").ConfigureAwait(false);
            return AuthenticateResult.Fail("invalid_token");
        }

        var user = await users.FindByNameAsync(token.UserName).ConfigureAwait(false);
        if (user is null || user.IsDisabled || await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            await AuditFailureAsync("user_unavailable").ConfigureAwait(false);
            return AuthenticateResult.Fail("user_unavailable");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? token.UserName),
            new(McpAuthentication.TokenIdClaim, token.TokenId.ToString(CultureInfo.InvariantCulture))
        };
        foreach (var scope in token.Scopes)
        {
            claims.Add(new Claim(McpAuthentication.ScopeClaim, scope));
        }
        foreach (var role in await users.GetRolesAsync(user).ConfigureAwait(false))
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name, ClaimTypes.Name, ClaimTypes.Role);
        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    private async Task AuditFailureAsync(string reason)
    {
        try
        {
            await audit.WriteAsync(
                "anonymous",
                "mcp.auth.failed",
                "MCP",
                "auth",
                null,
                JsonSerializer.Serialize(new { reason }),
                CancellationToken.None,
                outcome: "Denied",
                source: "MCP",
                sourceIp: Context.Connection.RemoteIpAddress?.ToString(),
                correlationId: Context.TraceIdentifier).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "写入 MCP 认证失败审计失败：{Reason}", reason);
        }
    }
}
