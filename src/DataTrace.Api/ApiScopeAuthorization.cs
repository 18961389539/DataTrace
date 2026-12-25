using DataTrace.Application.Identity;
using Microsoft.AspNetCore.Authorization;

namespace DataTrace.Api;

public static class ApiPolicies
{
    public const string RecordsRead = "Api.Records.Read";
    public const string TraceRead = "Api.Trace.Read";
    public const string AlarmsRead = "Api.Alarms.Read";
    public const string AlarmsWrite = "Api.Alarms.Write";
    public const string QualityRead = "Api.Quality.Read";
    public const string QualityWrite = "Api.Quality.Write";
    public const string MesRead = "Api.Mes.Read";
    public const string WebhooksManage = "Api.Webhooks.Manage";
}

public sealed class ApiScopeRequirement(string requiredScope) : IAuthorizationRequirement
{
    public string RequiredScope { get; } = requiredScope;
}

public sealed class ApiScopeAuthorizationHandler : AuthorizationHandler<ApiScopeRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        ApiScopeRequirement requirement)
    {
        var scopes = context.User
            .FindAll(ApiAuthSchemes.ScopeClaim)
            .Select(c => c.Value)
            .ToList();

        if (scopes.Count > 0 && McpScopes.Satisfies(scopes, requirement.RequiredScope))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
