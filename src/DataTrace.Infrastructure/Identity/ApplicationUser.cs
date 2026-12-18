using Microsoft.AspNetCore.Identity;

namespace DataTrace.Infrastructure.Identity;

public class ApplicationUser : IdentityUser
{
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// 为兼容旧配置库保留。当前版本不再要求首次登录改密，并会在启动时清除此标记。
    /// </summary>
    public bool MustChangePassword { get; set; }

    /// <summary>账号已禁用（软删除）：不能登录、不会被指派，但保留历史审计归属。</summary>
    public bool IsDisabled { get; set; }

    public DateTimeOffset? DisabledAt { get; set; }

    /// <summary>管理员重置/强制重置密码后，本人下次登录必须先完成改密。</summary>
    public bool RequirePasswordChange { get; set; }

    /// <summary>
    /// 权限版本：角色变更、启用/禁用、改密、MCP 令牌撤销时递增。
    /// Blazor 长连接在周期复核与敏感操作前比对主体上的版本，旧主体立即失效。
    /// </summary>
    public int PermissionVersion { get; set; }
}
