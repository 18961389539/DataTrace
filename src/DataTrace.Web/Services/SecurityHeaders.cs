using Microsoft.Extensions.Primitives;

namespace DataTrace.Web.Services;

/// <summary>全站安全响应头策略：统一配置 CSP、内容嗅探、引用策略、权限策略、HSTS 与点击劫持防护。</summary>
public sealed class SecurityHeadersOptions
{
    private static readonly DataTrace.Security.SecurityHeaderPolicy Defaults = DataTrace.Security.SecurityHeaderPolicy.Default;

    public string ContentSecurityPolicy { get; init; } = Defaults.ContentSecurityPolicy;
    public string XContentTypeOptions { get; init; } = Defaults.XContentTypeOptions;
    public string ReferrerPolicy { get; init; } = Defaults.ReferrerPolicy;
    public string PermissionsPolicy { get; init; } = Defaults.PermissionsPolicy;
    public string XFrameOptions { get; init; } = Defaults.XFrameOptions;
    public string HstsValue { get; init; } = Defaults.HstsValue;
    public bool EnableHsts { get; init; } = Defaults.EnableHsts;

    public void Apply(IHeaderDictionary headers, bool isHttps)
    {
        headers["Content-Security-Policy"] = ContentSecurityPolicy;
        headers["X-Content-Type-Options"] = XContentTypeOptions;
        headers["Referrer-Policy"] = ReferrerPolicy;
        headers["Permissions-Policy"] = PermissionsPolicy;
        headers["X-Frame-Options"] = XFrameOptions;
        if (isHttps && EnableHsts && !headers.ContainsKey("Strict-Transport-Security"))
        {
            headers["Strict-Transport-Security"] = HstsValue;
        }
    }
}

public sealed class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SecurityHeadersOptions _options;

    public SecurityHeadersMiddleware(RequestDelegate next, SecurityHeadersOptions options)
    {
        _next = next;
        _options = options;
    }

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            _options.Apply(context.Response.Headers, context.Request.IsHttps);
            return Task.CompletedTask;
        });
        return _next(context);
    }
}

public static class SecurityHeadersMiddlewareExtensions
{
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, SecurityHeadersOptions? options = null)
        => options is null
            ? app.UseMiddleware<SecurityHeadersMiddleware>()
            : app.UseMiddleware<SecurityHeadersMiddleware>(options);
}
