using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataTrace.Api;

public static class ApiAuthSchemes
{
    public const string Token = "ApiToken";
    public const string ScopeClaim = "api_scope";
    public const string TokenIdClaim = "api_token_id";
}

public sealed class ApiTokenAuthenticationOptions : AuthenticationSchemeOptions
{
}

/// <summary>
/// 标准化 REST API 认证处理器：支持 Authorization: Bearer &lt;token&gt; 与 X-Api-Key: &lt;token&gt;，
/// 刻意不读取浏览器 Identity Cookie，防止 CSRF 越权。
/// </summary>
public sealed class ApiTokenAuthenticationHandler(
    IOptionsMonitor<ApiTokenAuthenticationOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IMcpTokenStore tokens,
    IIdentityAccountDirectory accounts,
    IAuditLogger? audit = null)
    : AuthenticationHandler<ApiTokenAuthenticationOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var plaintext = ExtractToken();
        if (plaintext is null)
        {
            return AuthenticateResult.NoResult();
        }

        var sourceIp = Context.Connection.RemoteIpAddress?.ToString();
        var token = await tokens.ValidateAsync(plaintext, sourceIp, Context.RequestAborted).ConfigureAwait(false);
        if (token is null)
        {
            await AuditFailureAsync("invalid_token").ConfigureAwait(false);
            return AuthenticateResult.Fail("invalid_token");
        }

        var account = await accounts.FindAsync(token.UserName, Context.RequestAborted).ConfigureAwait(false);
        if (!account.IsUsable)
        {
            await AuditFailureAsync("user_unavailable").ConfigureAwait(false);
            return AuthenticateResult.Fail("user_unavailable");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, account.UserName),
            new(ClaimTypes.Name, account.UserName),
            new(ApiAuthSchemes.TokenIdClaim, token.TokenId.ToString(CultureInfo.InvariantCulture))
        };
        foreach (var scope in token.Scopes)
        {
            claims.Add(new Claim(ApiAuthSchemes.ScopeClaim, scope));
        }
        foreach (var role in account.Roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name, ClaimTypes.Name, ClaimTypes.Role);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    private string? ExtractToken()
    {
        var authHeader = Request.Headers.Authorization.ToString();
        if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            return token.Length > 0 ? token : null;
        }

        if (Request.Headers.TryGetValue(ApiVersions.ApiKeyHeader, out var apiKeyValues))
        {
            var apiKey = apiKeyValues.ToString().Trim();
            return apiKey.Length > 0 ? apiKey : null;
        }

        return null;
    }

    private async Task AuditFailureAsync(string reason)
    {
        if (audit is null)
        {
            return;
        }

        try
        {
            await audit.WriteAsync(
                "anonymous",
                "api.auth.failed",
                "API",
                "auth",
                null,
                JsonSerializer.Serialize(new { reason }),
                CancellationToken.None,
                outcome: "Denied",
                source: "API",
                sourceIp: Context.Connection.RemoteIpAddress?.ToString(),
                correlationId: Context.TraceIdentifier).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogDebug(ex, "写入 API 认证失败审计失败：{Reason}", reason);
        }
    }
}
