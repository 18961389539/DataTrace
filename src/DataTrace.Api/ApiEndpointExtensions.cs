using DataTrace.Api.Endpoints;
using DataTrace.Application.Identity;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Api;

public static class ApiEndpointExtensions
{
    public static IServiceCollection AddDataTraceApi(this IServiceCollection services)
    {
        services.AddSingleton<ApiIdempotencyStore>();
        services.AddScoped<IdempotencyEndpointFilter>();
        services.AddSingleton<IAuthorizationHandler, ApiScopeAuthorizationHandler>();
        services.AddHttpClient(WebhookDispatcher.HttpClientName);
        services.AddSingleton<WebhookDispatcher>();

        services.AddAuthorization(options =>
        {
            AddScopePolicy(options, ApiPolicies.RecordsRead, McpScopes.RecordsRead);
            AddScopePolicy(options, ApiPolicies.TraceRead, McpScopes.TraceRead);
            AddScopePolicy(options, ApiPolicies.AlarmsRead, McpScopes.AlarmsRead);
            AddScopePolicy(options, ApiPolicies.AlarmsWrite, McpScopes.AlarmsWrite);
            AddScopePolicy(options, ApiPolicies.QualityRead, McpScopes.QualityRead);
            AddScopePolicy(options, ApiPolicies.QualityWrite, McpScopes.QualityWrite);
            AddScopePolicy(options, ApiPolicies.MesRead, McpScopes.MesRead);
            AddScopePolicy(options, ApiPolicies.WebhooksManage, McpScopes.WebhooksManage);
        });

        services.AddOpenApi("v1", options =>
        {
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "DataTrace Standardized REST API";
                document.Info.Version = ApiVersions.V1;
                document.Info.Description =
                    "标准化 REST API（v1）与 Webhook 管理接口，供设备集成商、MES、ERP 与客户门户调用。";
                return Task.CompletedTask;
            });
        });

        return services;
    }

    public static RouteGroupBuilder MapDataTraceApiV1(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1")
            .WithTags("DataTrace V1")
            .AddEndpointFilter(async (context, next) =>
            {
                var http = context.HttpContext;
                http.Response.Headers[ApiVersions.VersionHeader] = ApiVersions.V1;
                http.Response.Headers[ApiVersions.SupportedVersionsHeader] = string.Join(", ", ApiVersions.Supported);

                try
                {
                    return await next(context).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    var descriptor = ApiErrorEnvelopeFactory.Classify(ex);
                    var envelope = ApiErrorEnvelopeFactory.FromException(ex, http.TraceIdentifier);
                    return Results.Json(envelope, ContractJson.Default, statusCode: descriptor.HttpStatus);
                }
            });

        group.MapRecordsEndpoints();
        group.MapTraceEndpoints();
        group.MapAlarmsEndpoints();
        group.MapQualityEndpoints();
        group.MapMesEndpoints();
        group.MapWebhooksEndpoints();

        return group;
    }

    private static void AddScopePolicy(AuthorizationOptions options, string policyName, string requiredScope)
    {
        options.AddPolicy(policyName, policy =>
        {
            policy.AddAuthenticationSchemes(ApiAuthSchemes.Token)
                .RequireAuthenticatedUser()
                .AddRequirements(new ApiScopeRequirement(requiredScope));
        });
    }
}
