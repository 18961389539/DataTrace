using DataTrace.Domain.Constants;

namespace DataTrace.Application.Identity;

/// <summary>统一授权矩阵的权限项。页面入口、业务服务与 MCP 工具共用同一套权限定义。</summary>
public enum AppPermission
{
    View,
    Query,
    Export,
    AlarmTakeover,
    QualityIncidentCreate,
    QualityIncidentClose,
    ConfigModify,
    ConfigPublish,
    UserManage,
    BackupRestore,
    McpRead,
    McpWrite
}

/// <summary>
/// 统一授权矩阵：角色 → 权限。业务服务不得只依赖页面上的 [Authorize]，
/// 必须用 <see cref="IConfigurationAuthorizer.AuthorizePermissionAsync"/> 或
/// <see cref="PermissionMatrix.Allows"/> 在写入前重新校验。
/// </summary>
public static class PermissionMatrix
{
    private static readonly IReadOnlyDictionary<AppPermission, IReadOnlyList<string>> Matrix =
        new Dictionary<AppPermission, IReadOnlyList<string>>
        {
            [AppPermission.View] =
                [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator, AppRoles.Viewer],
            [AppPermission.Query] =
                [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator, AppRoles.Viewer],
            [AppPermission.Export] = [AppRoles.Administrator, AppRoles.Engineer],
            [AppPermission.AlarmTakeover] = [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator],
            [AppPermission.QualityIncidentCreate] = [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator],
            [AppPermission.QualityIncidentClose] = [AppRoles.Administrator, AppRoles.Engineer],
            [AppPermission.ConfigModify] = [AppRoles.Administrator, AppRoles.Engineer],
            [AppPermission.ConfigPublish] = [AppRoles.Administrator],
            [AppPermission.UserManage] = [AppRoles.Administrator],
            [AppPermission.BackupRestore] = [AppRoles.Administrator],
            [AppPermission.McpRead] =
                [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator, AppRoles.Viewer],
            [AppPermission.McpWrite] = [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator]
        };

    public static IReadOnlyList<AppPermission> All { get; } = Enum.GetValues<AppPermission>();

    /// <summary>该权限至少需要的角色集合（空集合表示无人拥有）。</summary>
    public static IReadOnlyList<string> RolesFor(AppPermission permission)
        => Matrix.TryGetValue(permission, out var roles) ? roles : [];

    /// <summary>角色集合是否具备指定权限；任一角色命中即允许。</summary>
    public static bool Allows(IReadOnlyCollection<string>? roles, AppPermission permission)
    {
        if (roles is null || roles.Count == 0)
        {
            return false;
        }

        var allowed = RolesFor(permission);
        return allowed.Count > 0
               && roles.Any(role => allowed.Contains(role, StringComparer.Ordinal));
    }

    /// <summary>权限项的中文说明，用于拒绝提示、诊断与测试断言。</summary>
    public static string Describe(AppPermission permission) => permission switch
    {
        AppPermission.View => "查看",
        AppPermission.Query => "查询",
        AppPermission.Export => "导出",
        AppPermission.AlarmTakeover => "报警接手",
        AppPermission.QualityIncidentCreate => "质量异常创建",
        AppPermission.QualityIncidentClose => "质量异常关闭",
        AppPermission.ConfigModify => "配置修改",
        AppPermission.ConfigPublish => "配置发布",
        AppPermission.UserManage => "用户管理",
        AppPermission.BackupRestore => "备份恢复",
        AppPermission.McpRead => "MCP 只读",
        AppPermission.McpWrite => "MCP 写入",
        _ => permission.ToString()
    };
}
