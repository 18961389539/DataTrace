using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using DataTrace.Mcp;
using DataTrace.Mcp.Models;
using DataTrace.Mcp.Tools;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tests;

public sealed class McpToolCatalogTests
{
    private static readonly Assembly McpAssembly = typeof(StatusTools).Assembly;
    private static readonly Assembly WebAssembly = typeof(SystemHealthTools).Assembly;

    private static List<(McpServerToolAttribute Attribute, MethodInfo Method)> FindTools(Assembly assembly)
        => assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => (Attribute: method.GetCustomAttribute<McpServerToolAttribute>(), Method: method))
            .Where(pair => pair.Attribute is not null)
            .Select(pair => (pair.Attribute!, pair.Method))
            .ToList();

    [Fact]
    public void Read_tools_have_unique_names_descriptions_and_read_policy()
    {
        var tools = FindTools(McpAssembly)
            .Concat(FindTools(WebAssembly))
            .Where(pair => pair.Method.DeclaringType != typeof(WriteTools))
            .ToList();

        Assert.Equal(18, tools.Count);
        Assert.Equal(tools.Count, tools.Select(pair => pair.Attribute.Name).Distinct().Count());

        foreach (var (attribute, method) in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(attribute.Name));
            Assert.True(attribute.ReadOnly, $"{attribute.Name} 必须标记 ReadOnly=true");
            Assert.NotNull(method.GetCustomAttribute<DescriptionAttribute>());
            var authorize = method.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.False(string.IsNullOrWhiteSpace(authorize.Policy));
        }
    }

    [Fact]
    public void Write_tools_are_exactly_the_three_allowlisted_operations()
    {
        var tools = FindTools(McpAssembly)
            .Where(pair => pair.Method.DeclaringType == typeof(WriteTools))
            .ToList();

        var names = tools.Select(pair => pair.Attribute.Name).OrderBy(x => x).ToArray();
        Assert.Equal(
            new[]
            {
                McpWriteOperations.AcknowledgeAlarms,
                McpWriteOperations.CreateQualityIncident,
                McpWriteOperations.UpdateQualityIncident
            },
            names);

        Assert.All(tools, pair =>
        {
            var authorize = pair.Method.GetCustomAttribute<AuthorizeAttribute>();
            Assert.NotNull(authorize);
            Assert.Equal(McpPolicies.Write, authorize.Policy);
        });
    }

    [Fact]
    public void Every_tool_returns_the_unified_envelope()
    {
        var tools = FindTools(McpAssembly)
            .Concat(FindTools(WebAssembly))
            .ToList();
        Assert.Equal(21, tools.Count);

        foreach (var (attribute, method) in tools)
        {
            var returnType = method.ReturnType;
            Assert.True(returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>),
                $"{attribute.Name} 必须返回 Task<McpToolResult<T>>");
            var resultType = returnType.GetGenericArguments()[0];
            Assert.True(resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(McpToolResult<>),
                $"{attribute.Name} 未返回统一 McpToolResult 外壳");
        }
    }

    [Fact]
    public void Serialized_envelope_contains_all_contract_fields()
    {
        var call = McpTestContext.Create();
        var result = McpResults.Ok(call, new { value = 1 }, new { take = 10 }, ["warning"], "next-1", truncated: true);
        var json = JsonSerializer.Serialize(result, McpJson.Options);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        foreach (var field in new[]
                 {
                     "success", "data", "query", "warnings", "nextCursor",
                     "truncated", "generatedAt", "dataFreshness", "elapsedMs", "traceId"
                 })
        {
            Assert.True(root.TryGetProperty(field, out _), $"缺少统一外壳字段 {field}");
        }
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("truncated").GetBoolean());
        Assert.Equal("next-1", root.GetProperty("nextCursor").GetString());
        Assert.Equal("trace-test", root.GetProperty("traceId").GetString());
    }

    [Fact]
    public void Forbidden_write_operations_are_rejected_and_unknown_operations_are_not_registered()
    {
        foreach (var forbidden in new[]
                 {
                     "plc_write", "write_plc_tag", "user_delete", "account_lock",
                     "config_save", "settings_update", "backup_restore", "restore_backup"
                 })
        {
            Assert.Throws<McpException>(() => McpWriteOperations.RequireAllowed(forbidden));
        }

        Assert.Throws<McpException>(() => McpWriteOperations.RequireAllowed("delete_everything"));
        McpWriteOperations.RequireAllowed(McpWriteOperations.AcknowledgeAlarms);
        McpWriteOperations.RequireAllowed(McpWriteOperations.CreateQualityIncident);
        McpWriteOperations.RequireAllowed(McpWriteOperations.UpdateQualityIncident);
    }
}
