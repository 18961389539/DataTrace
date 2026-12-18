using DataTrace.Application.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Mcp;

/// <summary>MCP 端点的单令牌并发门禁；超限返回 429 并写入拒绝审计。</summary>
public sealed class McpConcurrencyMiddleware(
    RequestDelegate next,
    McpTokenConcurrencyLimiter limiter)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(McpAuthentication.Path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var tokenId = context.User.FindFirst(McpAuthentication.TokenIdClaim)?.Value;
        if (string.IsNullOrWhiteSpace(tokenId))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        using var lease = await limiter.TryAcquireAsync(tokenId, context.RequestAborted).ConfigureAwait(false);
        if (lease is null)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = "1";
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "too_many_concurrent_requests",
                message = "同一令牌并发请求过多，请稍后重试。"
            }).ConfigureAwait(false);
            await AuditRejectedAsync(context).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static async Task AuditRejectedAsync(HttpContext context)
    {
        try
        {
            var audit = context.RequestServices.GetService(typeof(IAuditLogger)) as IAuditLogger;
            if (audit is null)
            {
                return;
            }
            await audit.WriteAsync(
                context.User.Identity?.Name ?? "anonymous",
                "mcp.concurrency_limited",
                "MCP",
                "concurrency",
                null,
                null,
                CancellationToken.None,
                outcome: "Denied",
                source: "MCP",
                sourceIp: context.Connection.RemoteIpAddress?.ToString(),
                correlationId: context.TraceIdentifier).ConfigureAwait(false);
        }
        catch
        {
            // 拒绝响应优先，审计失败不影响 429。
        }
    }
}
