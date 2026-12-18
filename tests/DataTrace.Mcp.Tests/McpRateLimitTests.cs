using System.Net;
using System.Security.Claims;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DataTrace.Mcp.Tests;

public sealed class McpRateLimitTests
{
    [Fact]
    public async Task Single_token_concurrency_limiter_rejects_excess_and_releases()
    {
        var limiter = new McpTokenConcurrencyLimiter(
            Options.Create(new McpOptions { MaxConcurrentRequestsPerToken = 1 }));

        var first = await limiter.TryAcquireAsync("42", CancellationToken.None);
        Assert.NotNull(first);
        Assert.Null(await limiter.TryAcquireAsync("42", CancellationToken.None));

        var otherToken = await limiter.TryAcquireAsync("43", CancellationToken.None);
        Assert.NotNull(otherToken);

        first!.Dispose();
        var afterRelease = await limiter.TryAcquireAsync("42", CancellationToken.None);
        Assert.NotNull(afterRelease);
        afterRelease!.Dispose();
        otherToken!.Dispose();
    }

    [Fact]
    public async Task Concurrency_middleware_returns_429_audits_and_isolates_tokens()
    {
        var audit = new RecordingAuditLogger();
        using var provider = new ServiceCollection()
            .AddSingleton<IAuditLogger>(audit)
            .BuildServiceProvider();
        var limiter = new McpTokenConcurrencyLimiter(
            Options.Create(new McpOptions { MaxConcurrentRequestsPerToken = 1 }));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextCalls = 0;
        var middleware = new McpConcurrencyMiddleware(async context =>
        {
            Interlocked.Increment(ref nextCalls);
            if (context.Request.Headers["X-Hold"].ToString() == "1")
            {
                entered.TrySetResult();
                await release.Task;
            }
            context.Response.StatusCode = StatusCodes.Status200OK;
        }, limiter);

        var firstContext = CreateContext(provider, "42");
        firstContext.Request.Headers["X-Hold"] = "1";
        var firstTask = middleware.InvokeAsync(firstContext);
        await entered.Task;

        var rejectedContext = CreateContext(provider, "42");
        await middleware.InvokeAsync(rejectedContext);
        Assert.Equal(StatusCodes.Status429TooManyRequests, rejectedContext.Response.StatusCode);
        Assert.Equal("1", rejectedContext.Response.Headers.RetryAfter.ToString());
        rejectedContext.Response.Body.Position = 0;
        using (var reader = new StreamReader(rejectedContext.Response.Body, Encoding.UTF8))
        {
            var body = await reader.ReadToEndAsync();
            Assert.Contains("too_many_concurrent_requests", body);
        }
        Assert.Contains(audit.Records, record =>
            record.Action == "mcp.concurrency_limited"
            && record.Outcome == "Denied"
            && record.SourceIp == "10.1.2.3"
            && record.CorrelationId == "trace-rate");

        var otherTokenContext = CreateContext(provider, "43");
        await middleware.InvokeAsync(otherTokenContext);
        Assert.Equal(StatusCodes.Status200OK, otherTokenContext.Response.StatusCode);

        release.SetResult();
        await firstTask;
        Assert.Equal(StatusCodes.Status200OK, firstContext.Response.StatusCode);
        Assert.Equal(2, nextCalls);
    }

    [Fact]
    public async Task Concurrency_middleware_ignores_non_mcp_paths()
    {
        var limiter = new McpTokenConcurrencyLimiter(
            Options.Create(new McpOptions { MaxConcurrentRequestsPerToken = 1 }));
        var called = false;
        var middleware = new McpConcurrencyMiddleware(_ =>
        {
            called = true;
            return Task.CompletedTask;
        }, limiter);
        var context = CreateContext(new ServiceCollection().BuildServiceProvider(), "42");
        context.Request.Path = "/health";
        await middleware.InvokeAsync(context);
        Assert.True(called);
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services, string tokenId)
    {
        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "admin"),
                new Claim(McpAuthentication.TokenIdClaim, tokenId)
            ],
            McpAuthentication.Scheme);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = services,
            TraceIdentifier = "trace-rate"
        };
        context.Request.Path = "/mcp";
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.1.2.3");
        context.Response.Body = new MemoryStream();
        return context;
    }
}
