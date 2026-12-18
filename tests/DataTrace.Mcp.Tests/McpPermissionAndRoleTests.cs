using System.ComponentModel;
using System.Reflection;
using DataTrace.Application.Identity;
using DataTrace.Domain.Constants;
using DataTrace.Mcp;
using DataTrace.Mcp.Tools;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tests;

public sealed class McpPermissionAndRoleTests
{
    [Fact]
    public void Read_requires_authenticated_read_scope()
    {
        var anonymous = McpTestContext.Create(scopes: []);
        Assert.Throws<McpException>(anonymous.RequireRead);

        var writeOnly = McpTestContext.Create(scopes: [McpScopes.Write]);
        Assert.Throws<McpException>(writeOnly.RequireRead);

        var reader = McpTestContext.Create(scopes: [McpScopes.Read]);
        reader.RequireRead();
    }

    [Fact]
    public void Write_guard_enforces_switch_scope_and_role()
    {
        var mcpDisabled = McpTestContext.Create(new McpOptions { Enabled = false, AllowWrites = true });
        Assert.Throws<McpException>(mcpDisabled.RequireWritesEnabled);

        var writesDisabled = McpTestContext.Create(new McpOptions { Enabled = true, AllowWrites = false });
        Assert.Throws<McpException>(writesDisabled.RequireWritesEnabled);

        var noWriteScope = McpTestContext.Create(scopes: [McpScopes.Read]);
        Assert.Throws<McpException>(noWriteScope.RequireWritesEnabled);

        var viewer = McpTestContext.Create(roles: [AppRoles.Viewer]);
        Assert.Throws<McpException>(viewer.RequireWritesEnabled);

        foreach (var role in new[] { AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator })
        {
            var context = McpTestContext.Create(roles: [role]);
            context.RequireWritesEnabled();
        }
    }

    [Fact]
    public void Write_guard_requires_idempotency_version_confirmation_and_allowlisted_operation()
    {
        var context = McpTestContext.Create();
        Assert.Throws<McpException>(() => context.RequireIdempotencyKey(Guid.Empty));
        Assert.Throws<McpException>(() => context.RequireExpectedVersion(-1));
        Assert.Throws<McpException>(() => context.RequireConfirmation("create_quality_incident", false));
        Assert.Throws<McpException>(() => context.RequireWriteOperation("plc_write"));
        Assert.Throws<McpException>(() => context.RequireWriteOperation("unknown_operation"));

        context.RequireWriteOperation(McpWriteOperations.AcknowledgeAlarms);
        context.RequireIdempotencyKey(Guid.NewGuid());
        context.RequireExpectedVersion(0);
        context.RequireConfirmation("create_quality_incident", true);
    }

    [Fact]
    public void Tool_policies_match_least_privilege_roles()
    {
        AssertPolicy("query_records", McpPolicies.Read);
        AssertPolicy("get_line_status", McpPolicies.Read);
        AssertPolicy("list_quality_incidents", McpPolicies.Read);
        AssertPolicy("get_audit_logs", McpPolicies.Admin);
        AssertPolicy("get_operational_config", McpPolicies.Engineer);
        AssertPolicy("get_mes_outbox_status", McpPolicies.Engineer);
        AssertPolicy("acknowledge_alarms", McpPolicies.Write);
        AssertPolicy("create_quality_incident", McpPolicies.Write);
        AssertPolicy("update_quality_incident", McpPolicies.Write);
    }

    [Fact]
    public void Every_authorized_method_declares_a_known_policy()
    {
        var known = new[] { McpPolicies.Read, McpPolicies.Write, McpPolicies.Engineer, McpPolicies.Admin };
        var assemblies = new[] { typeof(StatusTools).Assembly, typeof(SystemHealthTools).Assembly };
        foreach (var method in assemblies
                     .SelectMany(assembly => assembly.GetTypes())
                     .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)))
        {
            var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
            if (attribute is null)
            {
                continue;
            }
            var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.Contains(authorize.Policy, known);
        }
    }

    private static void AssertPolicy(string toolName, string expectedPolicy)
    {
        var assemblies = new[] { typeof(StatusTools).Assembly, typeof(SystemHealthTools).Assembly };
        var method = assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == toolName);
        var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(authorize);
        Assert.Equal(expectedPolicy, authorize.Policy);
        Assert.NotNull(method.GetCustomAttribute<DescriptionAttribute>());
    }
}
