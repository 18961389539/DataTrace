using System.Security.Claims;
using DataTrace.Domain.Constants;

namespace DataTrace.Web.Services;

/// <summary>工作台三种业务视角模式：操作员、工程师、质量管理。</summary>
public enum DashboardWorkspaceMode
{
    Operator = 0,
    Engineer = 1,
    Quality = 2
}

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
        new("trace", "统一查询", "扫描或输入 SN、托盘、工单、零部件、MES 回执或质量单号，自动进入档案或对应页面", "/lookup", "追溯")
    ];

    private static readonly WorkspaceCard[] EngineerCards =
    [
        new("plc", "PLC 配置", "查看与维护 PLC 连接和点位", "/config/plc", "配置"),
        new("stations", "工站配置", "维护工站、采集与节拍配置", "/config/stations", "配置"),
        new("point-test", "点位测试", "仿真与点位读写测试", "/simulate", "调试"),
        new("curve-baseline", "曲线基线", "维护曲线基线与包络", "/curve-baseline", "评估"),
        new("diagnostics", "诊断页", "系统健康、存储与采集诊断", "/diagnostics", "运维"),
        new("spool", "补传队列", "查看补传积压、重放与隔离文件", "/diagnostics#diag-spool", "运维")
    ];

    private static readonly WorkspaceCard[] AdminCards =
    [
        new("users", "用户权限", "管理用户、角色与登录安全", "/users", "安全"),
        new("publish", "配置发布", "配置校验、审核与发布", "/config/settings", "配置"),
        new("backup", "备份恢复", "备份、恢复演练与存储维护", "/diagnostics#diag-health", "运维"),
        new("audit", "审计", "查看审计记录与操作日志", "/logs", "安全"),
        new("mcp", "MCP 令牌", "管理 MCP 令牌与权限范围", "/config/mcp-tokens", "安全"),
        new("security", "系统安全", "安全状态、诊断与告警", "/alarms", "安全")
    ];

    private static readonly WorkspaceCard[] QualityCards =
    [
        new("quality", "质量异常", "登记、推进与复核质量异常单", "/quality/incidents", "质量"),
        new("closed-report", "质量异常结案报表", "查看原因分类、纠正措施与结案时长", "/quality/incidents/closed-report", "质量"),
        new("tag-quality", "点位数据诊断", "查看数据质量诊断与过程漂移提示", "/diagnostics/tag-quality", "质量"),
        new("reports", "质量与 SPC 报表", "查看良率、趋势与过程能力报表", "/reports", "质量"),
        new("trace", "统一查询", "按 SN/托盘/工单/零部件/回执/质量单号查询产品档案与追溯", "/lookup", "追溯"),
        new("alarms", "当前报警", "查看并处理与质量相关的当前报警", "/alarms", "现场")
    ];

    private static readonly WorkspaceCard[] ViewerCards =
    [
        new("dashboard", "看板", "查看产线看板", "/", "只读"),
        new("query", "数据查询", "查询生产与追溯数据", "/query", "只读"),
        new("reports", "报表", "查看生产报表", "/reports", "只读")
    ];

    private static readonly HashSet<string> QualityRoleAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        AppRoles.QualityEngineer, "Quality", "QualityManager", "质量工程师"
    };

    public bool IsQualityEngineer(IEnumerable<string>? roles)
        => (roles ?? []).Any(role => !string.IsNullOrWhiteSpace(role) && QualityRoleAliases.Contains(role.Trim()));

    public RoleWorkspaceDefinition ForRoles(IEnumerable<string>? roles)
    {
        var set = new HashSet<string>((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)), StringComparer.OrdinalIgnoreCase);
        if (set.Contains(AppRoles.Administrator))
        {
            return new RoleWorkspaceDefinition(AppRoles.Administrator, "管理员工作台", "配置发布、权限、备份恢复与系统安全", AdminCards);
        }

        if (IsQualityEngineer(set))
        {
            return new RoleWorkspaceDefinition(AppRoles.QualityEngineer, "质量工程师工作台", "质量异常、连续不良、过程能力、纠正措施与复发提醒", QualityCards);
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

    public DashboardWorkspaceMode DefaultModeForPrincipal(ClaimsPrincipal? principal)
    {
        var roles = (principal?.FindAll(ClaimTypes.Role).Select(c => c.Value)
                    .Concat(principal?.FindAll("role").Select(c => c.Value) ?? []) ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (IsQualityEngineer(roles))
        {
            return DashboardWorkspaceMode.Quality;
        }

        if (roles.Contains(AppRoles.Engineer))
        {
            return DashboardWorkspaceMode.Engineer;
        }

        return DashboardWorkspaceMode.Operator;
    }

    public RoleWorkspaceDefinition ForMode(DashboardWorkspaceMode mode) => mode switch
    {
        DashboardWorkspaceMode.Engineer => new RoleWorkspaceDefinition(
            AppRoles.Engineer, "工程师模式工作台", "设备配置、PLC 连接、点位诊断与补传队列", EngineerCards),
        DashboardWorkspaceMode.Quality => new RoleWorkspaceDefinition(
            AppRoles.QualityEngineer, "质量管理模式工作台", "质量异常、SPC 趋势、曲线基线与 CAPA 结案", QualityCards),
        _ => new RoleWorkspaceDefinition(
            AppRoles.Operator, "操作员模式工作台", "设备状态、报警接手、当前任务与托盘追溯", OperatorCards)
    };
}
