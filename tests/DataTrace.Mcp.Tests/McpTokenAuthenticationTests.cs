using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Mcp;
using DataTrace.Web.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DataTrace.Mcp.Tests;

public sealed class McpTokenAuthenticationTests
{
    [Fact]
    public async Task Missing_or_cookie_only_request_returns_no_result()
    {
        using var host = new McpTokenTestHost();
        using var scope = host.CreateScope();

        var missing = await AuthenticateAsync(scope.ServiceProvider, authorization: null, cookie: null);
        Assert.True(missing.None);

        var cookieOnly = await AuthenticateAsync(
            scope.ServiceProvider, authorization: null, cookie: ".AspNetCore.Identity.Application=cookie");
        Assert.True(cookieOnly.None);

        var basic = await AuthenticateAsync(scope.ServiceProvider, authorization: "Basic abc", cookie: null);
        Assert.True(basic.None);
    }

    [Fact]
    public async Task Valid_bearer_token_authenticates_with_claims_and_records_source_ip()
    {
        using var host = new McpTokenTestHost();
        using var scope = host.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMcpTokenStore>();
        var created = await store.CreateAsync("admin", "认证测试", [McpScopes.Read, McpScopes.Write], 30, "admin");

        var result = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {created.Plaintext}", cookie: null);

        Assert.True(result.Succeeded);
        var principal = result.Principal!;
        Assert.Equal("admin", principal.Identity?.Name);
        Assert.Equal(created.Summary.Id.ToString(), principal.FindFirst(McpAuthentication.TokenIdClaim)?.Value);
        Assert.Contains(principal.FindAll(McpAuthentication.ScopeClaim), c => c.Value == McpScopes.Read);
        Assert.Contains(principal.FindAll(McpAuthentication.ScopeClaim), c => c.Value == McpScopes.Write);
        Assert.Contains(principal.FindAll(ClaimTypes.Role), c => c.Value == "Administrator");

        var rows = await store.ListAsync();
        Assert.Equal("10.9.8.7", rows.Single(x => x.Id == created.Summary.Id).LastUsedIp);
    }

    [Fact]
    public async Task Invalid_expired_and_revoked_tokens_fail_and_are_audited_with_source_ip()
    {
        using var host = new McpTokenTestHost();
        using var scope = host.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMcpTokenStore>();

        var invalid = await AuthenticateAsync(scope.ServiceProvider, "Bearer dtmcp_999_deadbeef", cookie: null);
        Assert.False(invalid.Succeeded);
        Assert.Equal("invalid_token", invalid.Failure?.Message);

        var expired = await store.CreateAsync("admin", "过期测试", [McpScopes.Read], 1, "admin");
        await using (var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>()
                         .CreateDbContextAsync())
        {
            var entity = await db.McpAccessTokens.SingleAsync(x => x.Id == expired.Summary.Id);
            entity.ExpiresAt = DateTime.Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        var expiredResult = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {expired.Plaintext}", cookie: null);
        Assert.False(expiredResult.Succeeded);
        Assert.Equal("invalid_token", expiredResult.Failure?.Message);

        var revoked = await store.CreateAsync("admin", "撤销测试", [McpScopes.Read], 30, "admin");
        Assert.True(await store.RevokeAsync(revoked.Summary.Id, "admin"));
        var revokedResult = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {revoked.Plaintext}", cookie: null);
        Assert.False(revokedResult.Succeeded);
        Assert.Equal("invalid_token", revokedResult.Failure?.Message);

        await using var auditDb = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>()
            .CreateDbContextAsync();
        var failures = await auditDb.AuditLogs.AsNoTracking()
            .Where(x => x.Action == "mcp.auth.failed")
            .ToListAsync();
        Assert.True(failures.Count >= 3);
        Assert.All(failures, row =>
        {
            Assert.Equal("Denied", row.Outcome);
            Assert.Equal("MCP", row.Source);
            Assert.Equal("10.9.8.7", row.SourceIp);
            Assert.Equal("trace-auth", row.CorrelationId);
        });
    }

    [Fact]
    public async Task Locked_user_fails_with_user_unavailable()
    {
        using var host = new McpTokenTestHost();
        using var scope = host.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMcpTokenStore>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var created = await store.CreateAsync("admin", "锁定测试", [McpScopes.Read], 30, "admin");

        var user = await users.FindByNameAsync("admin") ?? throw new InvalidOperationException("缺少测试用户");
        await users.SetLockoutEnabledAsync(user, true);
        await users.SetLockoutEndDateAsync(user, DateTimeOffset.Now.AddHours(1));

        var result = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {created.Plaintext}", cookie: null);
        Assert.False(result.Succeeded);
        Assert.Equal("user_unavailable", result.Failure?.Message);

        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>()
            .CreateDbContextAsync();
        var failure = await db.AuditLogs.AsNoTracking()
            .SingleAsync(x => x.Action == "mcp.auth.failed");
        Assert.Contains("user_unavailable", failure.NewValue ?? "");
    }

    [Fact]
    public async Task Rotate_and_revoke_all_invalidate_tokens_and_audit()
    {
        using var host = new McpTokenTestHost();
        using var scope = host.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMcpTokenStore>();

        var created = await store.CreateAsync("admin", "轮换测试", [McpScopes.Read], 30, "admin");
        var rotated = await store.RotateAsync(created.Summary.Id, "admin");
        Assert.NotNull(rotated);

        var oldResult = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {created.Plaintext}", cookie: null);
        Assert.False(oldResult.Succeeded);
        var newResult = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {rotated!.Plaintext}", cookie: null);
        Assert.True(newResult.Succeeded);

        await store.CreateAsync("admin", "第二个令牌", [McpScopes.Read], 30, "admin");
        var revokedCount = await store.RevokeAllAsync("admin");
        Assert.Equal(2, revokedCount);
        var afterRevoke = await AuthenticateAsync(scope.ServiceProvider, $"Bearer {rotated.Plaintext}", cookie: null);
        Assert.False(afterRevoke.Succeeded);

        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>()
            .CreateDbContextAsync();
        var actions = await db.AuditLogs.AsNoTracking()
            .Where(x => x.EntityType == "McpAccessToken")
            .Select(x => x.Action)
            .ToListAsync();
        Assert.Contains("mcp.token.rotate", actions);
        Assert.Contains("mcp.token.revoke_all", actions);
    }

    [Fact]
    public async Task Forced_max_expiry_and_batch_revocation_work()
    {
        using var host = new McpTokenTestHost();
        using var scope = host.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMcpTokenStore>();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateAsync("admin", "超长有效期", [McpScopes.Read], 180, "admin"));

        var t1 = await store.CreateAsync("admin", "批量1", [McpScopes.Read], 30, "admin");
        var t2 = await store.CreateAsync("admin", "批量2", [McpScopes.Read], 30, "admin");
        var t3 = await store.CreateAsync("admin", "保留3", [McpScopes.Read], 30, "admin");

        var batchRevoked = await store.RevokeBatchAsync([t1.Summary.Id, t2.Summary.Id], "admin");
        Assert.Equal(2, batchRevoked);

        Assert.Null(await store.ValidateAsync(t1.Plaintext));
        Assert.Null(await store.ValidateAsync(t2.Plaintext));
        Assert.NotNull(await store.ValidateAsync(t3.Plaintext));

        var byUser = await store.RevokeByUserAsync("admin", "admin");
        Assert.Equal(1, byUser);
        Assert.Null(await store.ValidateAsync(t3.Plaintext));
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(
        IServiceProvider services,
        string? authorization,
        string? cookie)
    {
        var handler = new McpTokenAuthenticationHandler(
            new TestOptionsMonitor<McpTokenAuthenticationOptions>(new McpTokenAuthenticationOptions()),
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            services.GetRequiredService<IMcpTokenStore>(),
            services.GetRequiredService<UserManager<ApplicationUser>>(),
            services.GetRequiredService<IAuditLogger>());

        var http = new DefaultHttpContext { RequestServices = services, TraceIdentifier = "trace-auth" };
        http.Connection.RemoteIpAddress = IPAddress.Parse("10.9.8.7");
        if (authorization is not null)
        {
            http.Request.Headers.Authorization = authorization;
        }
        if (cookie is not null)
        {
            http.Request.Headers.Cookie = cookie;
        }

        await ((IAuthenticationHandler)handler).InitializeAsync(
            new AuthenticationScheme(McpAuthentication.Scheme, null, typeof(McpTokenAuthenticationHandler)),
            http);

        var method = typeof(McpTokenAuthenticationHandler).GetMethod(
            "HandleAuthenticateAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("找不到 HandleAuthenticateAsync");
        return await (Task<AuthenticateResult>)method.Invoke(handler, null)!;
    }

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
