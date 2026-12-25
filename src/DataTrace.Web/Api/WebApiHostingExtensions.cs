using DataTrace.Api;

namespace DataTrace.Web.Api;

public static class WebApiHostingExtensions
{
    public static IServiceCollection AddDataTraceWebApi(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<ApiTokenAuthenticationOptions, ApiTokenAuthenticationHandler>(
                ApiAuthSchemes.Token, _ => { });
        services.AddDataTraceApi();
        services.AddHostedService<WebhookDeliveryHostedService>();
        return services;
    }

    public static WebApplication MapDataTraceWebApi(this WebApplication app)
    {
        app.MapOpenApi("/openapi/{documentName}.json");
        app.MapDataTraceApiV1();
        return app;
    }
}
