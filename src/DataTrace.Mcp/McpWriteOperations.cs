using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>
/// MCP 写入操作白名单。PLC 写入、用户管理、配置保存、备份恢复永久禁止通过 MCP 执行；
/// 任何新增写入工具都必须先在此登记，否则拒绝执行。
/// </summary>
public static class McpWriteOperations
{
    public const string AcknowledgeAlarms = "acknowledge_alarms";
    public const string CreateQualityIncident = "create_quality_incident";
    public const string UpdateQualityIncident = "update_quality_incident";

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        AcknowledgeAlarms,
        CreateQualityIncident,
        UpdateQualityIncident
    };

    private static readonly string[] ForbiddenPrefixes =
    [
        "plc",
        "write_plc",
        "user",
        "account",
        "role",
        "config",
        "setting",
        "backup",
        "restore",
        "sql",
        "shell",
        "file",
        "command"
    ];

    public static bool IsForbidden(string operation)
    {
        var normalized = (operation ?? "").Trim();
        return ForbiddenPrefixes.Any(prefix => normalized.Contains(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAllowed(string operation)
        => Allowed.Contains((operation ?? "").Trim());

    public static void RequireAllowed(string operation)
    {
        var normalized = (operation ?? "").Trim();
        if (IsForbidden(normalized))
        {
            throw new McpException(
                $"禁止通过 MCP 执行写入操作：{normalized}（PLC 写入、用户管理、配置保存、备份恢复均不开放）。");
        }
        if (!Allowed.Contains(normalized))
        {
            throw new McpException($"未登记的 MCP 写入操作：{normalized}。");
        }
    }
}
