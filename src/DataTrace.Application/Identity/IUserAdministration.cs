namespace DataTrace.Application.Identity;

public sealed class UserAccount
{
    public required string UserName { get; init; }
    public string DisplayName { get; init; } = "";
    public IReadOnlyList<string> Roles { get; init; } = [];
    public DateTimeOffset? LockoutEnd { get; init; }
    public int AccessFailedCount { get; init; }
    public bool IsLocked { get; init; }

    /// <summary>账号已禁用（软删除）：保留账号与审计归属，但不能登录或被指派。</summary>
    public bool IsDisabled { get; init; }
    public DateTimeOffset? DisabledAt { get; init; }

    /// <summary>管理员重置或强制重置密码后，本人下次登录/改密前必须修改密码。</summary>
    public bool RequirePasswordChange { get; init; }
}

public enum UserAdminStatus
{
    Success,
    Warning,
    Error
}

public sealed class UserAdminResult
{
    public UserAdminStatus Status { get; init; }
    public string Message { get; init; } = "";
    public string? AuditError { get; init; }

    /// <summary>
    /// 机器可读的失败分类，供"把错误码带过重定向"这类场景使用（如改密页）。
    /// 界面直接显示 <see cref="Message"/> 时用不到它。
    /// </summary>
    public string? Code { get; init; }

    public static UserAdminResult Ok(string message) => new() { Status = UserAdminStatus.Success, Message = message };

    public static UserAdminResult Warn(string message) => new() { Status = UserAdminStatus.Warning, Message = message };

    public static UserAdminResult Fail(string message) => new() { Status = UserAdminStatus.Error, Message = message };
}

/// <summary>用户管理用例。页面只负责对话框和提示，账号规则在这里执行。</summary>
public interface IUserAdministration
{
    Task<IReadOnlyList<UserAccount>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets eligible quality-incident assignees after revalidating the current Admin/Engineer actor.</summary>
    Task<IReadOnlyList<UserAccount>> ListAssignableAsync(string actor, CancellationToken cancellationToken = default);

    Task<UserAdminResult> CreateAsync(
        string userName,
        string displayName,
        string password,
        string role,
        string actor,
        CancellationToken cancellationToken = default);

    Task<UserAdminResult> UpdateAsync(
        string userName,
        string displayName,
        IReadOnlyList<string> roles,
        string actor,
        CancellationToken cancellationToken = default);

    Task<UserAdminResult> UnlockAsync(string userName, string actor, CancellationToken cancellationToken = default);

    Task<UserAdminResult> ResetPasswordAsync(
        string userName,
        string password,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>管理员强制重置密码：用户必须先用临时密码登录并完成改密。</summary>
    Task<UserAdminResult> ForceResetPasswordAsync(
        string userName,
        string password,
        string actor,
        CancellationToken cancellationToken = default)
        => ResetPasswordAsync(userName, password, actor, cancellationToken);

    /// <summary>
    /// 本人改自己的密码：必须校验旧密码。与 <see cref="ResetPasswordAsync"/> 的区别是后者由管理员
    /// 发起、不需要旧密码，因此不能拿它顶替自助改密。
    /// </summary>
    Task<UserAdminResult> ChangePasswordAsync(
        string userName,
        string currentPassword,
        string newPassword,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>软删除：保留账号与历史审计关联，置为禁用并撤销所有现有会话。</summary>
    Task<UserAdminResult> DeleteAsync(string userName, string actor, CancellationToken cancellationToken = default);

    /// <summary>禁用账号（软删除），不得禁用当前登录账号或最后一个管理员。</summary>
    Task<UserAdminResult> DisableAsync(string userName, string actor, CancellationToken cancellationToken = default)
        => DeleteAsync(userName, actor, cancellationToken);

    /// <summary>重新启用已禁用的账号，并撤销禁用期间残留的旧会话。</summary>
    Task<UserAdminResult> EnableAsync(string userName, string actor, CancellationToken cancellationToken = default)
        => Task.FromResult(UserAdminResult.Fail("当前用户管理实现不支持启用账号"));
}
