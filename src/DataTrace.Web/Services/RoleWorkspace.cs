using System.Security.Claims;
using DataTrace.Domain.Constants;

namespace DataTrace.Web.Services;

public sealed record WorkspaceCard(string Key, string Title, string Description, string Href, string Group);

public sealed record RoleWorkspaceDefinition(
    string Role,
    string Title,
    string Subtitle,
    IReadOnlyList<WorkspaceCard> Cards);

/// <summary>角色化工作台：操作员/工程师/管理员进入系统后看到各自最常用的入口。</summary>
public sealed class RoleWorkspaceService
{
    private static readonly WorkspaceCard[] OperatorCards =
    [
        new("alarms", "当前报警", "查看并接手当前报警", "/alarms", "现场"),
        new("stations", "当前工站状态", "查看产线工站实时状态与节拍", "/", "现场"),
        new("throughput", "生产节拍", "查看当前班次产出与节拍", "/reports", "现场"),
        new("quality", "质量异常处理", "处理待办质量异常与现场记录", "/quality/incidents", "质量"),
        new("trace", "托盘查询", "按托盘/序列号追溯生产记录", "/query", "追溯")
    ];

    private static readonly WorkspaceCard[] EngineerCards =
    [
        new("plc", "PLC 配置", "查看与维护 PLC 连接和点位", "/config/plc", "配置"),
        new("stations", "工站配置", "维护工站、采集与节拍配置", "/config/stations", "配置"),
        new("point-test", "点位测试", "仿真与点位读写测试", "/simulate", "调试"),
        new("curve-baseline", "曲线基线", "维护曲线基线与包络", "/curve-baseline", "评估"),
        new("diagnostics", "诊断页", "系统健康、存储与采集诊断", "/diagnostics", "运维"),
        new("spool", "补传队列", "查看补传积压、重放与隔离文件", "/diagnostics", "运维")
    ];

    private static readonly WorkspaceCard[] AdminCards =
    [
        new("users", "用户权限", "管理用户、角色与登录安全", "/users", "安全"),
        new("publish", "配置发布", "配置校验、审核与发布", "/config/settings", "配置"),
        new("backup", "备份恢复", "备份、恢复演练与存储维护", "/diagnostics", "运维"),
        new("audit", "审计", "查看审计记录与操作日志", "/logs", "安全"),
        new("mcp", "MCP 令牌", "管理 MCP 令牌与权限范围", "/config/mcp-tokens", "安全"),
        new("security", "系统安全", "安全状态、诊断与告警", "/diagnostics", "安全")
    ];

    private static readonly WorkspaceCard[] ViewerCards =
    [
        new("dashboard", "看板", "查看产线看板", "/", "只读"),
        new("query", "数据查询", "查询生产与追溯数据", "/query", "只读"),
        new("reports", "报表", "查看生产报表", "/reports", "只读")
    ];

    public RoleWorkspaceDefinition ForRoles(IEnumerable<string>? roles)
    {
        var set = new HashSet<string>((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)), StringComparer.OrdinalIgnoreCase);
        if (set.Contains(AppRoles.Administrator))
        {
            return new RoleWorkspaceDefinition(AppRoles.Administrator, "管理员工作台", "配置发布、权限、备份恢复与系统安全", AdminCards);
        }

        if (set.Contains(AppRoles.Engineer))
        {
            return new RoleWorkspaceDefinition(AppRoles.Engineer, "工程师工作台", "设备配置、点位调试、曲线基线与诊断", EngineerCards);
        }

        if (set.Contains(AppRoles.Operator))
        {
            return new RoleWorkspaceDefinition(AppRoles.Operator, "操作员工作台", "当前报警、工站状态、质量异常与托盘追溯", OperatorCards);
        }

        return new RoleWorkspaceDefinition(AppRoles.Viewer, "只读工作台", "只读查看看板、数据与报表", ViewerCards);
    }

    public RoleWorkspaceDefinition ForPrincipal(ClaimsPrincipal? principal)
    {
        var roles = principal?.FindAll(ClaimTypes.Role).Select(c => c.Value)
                    .Concat(principal?.FindAll("role").Select(c => c.Value) ?? []);
        return ForRoles(roles);
    }
}
