using DataTrace.Domain.Constants;

namespace DataTrace.Application.Identity;

public static class IdentityClaimTypes
{
    /// <summary>管理员重置密码或强制改密后写入主体；中间件据此强制跳转改密页。</summary>
    public const string RequirePasswordChange = "datatrace:require_password_change";

    /// <summary>账号权限版本：角色变更、禁用/启用、改密、MCP 令牌撤销时递增，长连接据此复核旧主体。</summary>
    public const string PermissionVersion = "datatrace:permission_version";
}

/// <summary>
/// 身份安全策略集中配置（密码复杂度与账号锁定），配置节 Identity。
/// Infrastructure 在注册 Identity 时统一应用到 IdentityOptions，页面与后端共用同一份策略。
/// </summary>
public sealed class IdentitySecurityOptions
{
    public const string SectionName = "Identity";

    public PasswordPolicyOptions Password { get; set; } = new();
    public LockoutPolicyOptions Lockout { get; set; } = new();

    public IdentitySecurityOptions Normalize() => new()
    {
        Password = Password?.Normalize() ?? new PasswordPolicyOptions(),
        Lockout = Lockout?.Normalize() ?? new LockoutPolicyOptions()
    };
}

public sealed class PasswordPolicyOptions
{
    public int RequiredLength { get; set; } = 8;
    public bool RequireUppercase { get; set; } = true;
    public bool RequireLowercase { get; set; } = true;
    public bool RequireDigit { get; set; } = true;
    public bool RequireNonAlphanumeric { get; set; }
    public int RequiredUniqueChars { get; set; } = 1;

    public PasswordPolicyOptions Normalize()
    {
        var length = RequiredLength is >= 6 and <= 128 ? RequiredLength : 8;
        var unique = RequiredUniqueChars >= 1 && RequiredUniqueChars <= length ? RequiredUniqueChars : 1;
        return new PasswordPolicyOptions
        {
            RequiredLength = length,
            RequireUppercase = RequireUppercase,
            RequireLowercase = RequireLowercase,
            RequireDigit = RequireDigit,
            RequireNonAlphanumeric = RequireNonAlphanumeric,
            RequiredUniqueChars = unique
        };
    }
}

public sealed class LockoutPolicyOptions
{
    public int MaxFailedAccessAttempts { get; set; } = SystemDefaults.LockoutMaxFailedAttempts;
    public int Minutes { get; set; } = SystemDefaults.LockoutMinutes;
    public bool AllowedForNewUsers { get; set; } = true;

    public LockoutPolicyOptions Normalize()
    {
        var attempts = MaxFailedAccessAttempts is >= 1 and <= 100
            ? MaxFailedAccessAttempts
            : SystemDefaults.LockoutMaxFailedAttempts;
        var minutes = Minutes is >= 1 and <= 24 * 60
            ? Minutes
            : SystemDefaults.LockoutMinutes;
        return new LockoutPolicyOptions
        {
            MaxFailedAccessAttempts = attempts,
            Minutes = minutes,
            AllowedForNewUsers = AllowedForNewUsers
        };
    }
}
