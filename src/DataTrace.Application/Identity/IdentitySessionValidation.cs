using System.Security.Claims;

namespace DataTrace.Application.Identity;

/// <summary>长连接身份复核结果分类；任一非 Valid 都意味着当前电路必须重新登录/刷新主体。</summary>
public enum IdentitySessionState
{
    Valid,
    Unauthenticated,
    MissingIdentity,
    Deleted,
    Disabled,
    Locked,
    SecurityStampChanged,
    RoleChanged,
    PermissionVersionChanged,
    NotAuthorized
}

public sealed record IdentitySessionValidationResult(
    IdentitySessionState State,
    string? FailureReason,
    IReadOnlyList<string> Roles,
    int PermissionVersion)
{
    public bool IsValid => State == IdentitySessionState.Valid;

    public static IdentitySessionValidationResult Valid(IReadOnlyList<string> roles, int permissionVersion)
        => new(IdentitySessionState.Valid, null, roles, permissionVersion);

    public static IdentitySessionValidationResult Fail(IdentitySessionState state, string reason)
        => new(state, reason, [], 0);
}

/// <summary>
/// 针对 Blazor 长连接与敏感业务操作的身份复核：每次从新的数据库上下文读取
/// 用户存在性、禁用/锁定状态、密码安全戳、角色集合与权限版本，禁止复用电路缓存的账号对象。
/// </summary>
public interface IIdentitySessionValidator
{
    Task<IdentitySessionValidationResult> ValidateAsync(
        ClaimsPrincipal principal,
        IReadOnlyCollection<string>? allowedRoles = null,
        CancellationToken cancellationToken = default);

    /// <summary>按登录名复核账号当前状态，并返回数据库中的当前角色；用于业务服务自身二次授权。</summary>
    Task<IdentitySessionValidationResult> ValidateActorAsync(
        string actor,
        AppPermission? permission = null,
        CancellationToken cancellationToken = default);
}

/// <summary>按登录名读取当前账号状态（存在、禁用、锁定、角色、权限版本）。</summary>
public sealed record IdentityAccountSnapshot(
    string UserName,
    bool Exists,
    bool IsDisabled,
    bool IsLocked,
    string? SecurityStamp,
    int PermissionVersion,
    IReadOnlyList<string> Roles)
{
    public bool IsUsable => Exists && !IsDisabled && !IsLocked;

    public static IdentityAccountSnapshot Missing(string userName)
        => new(userName, false, false, false, null, 0, []);
}

public interface IIdentityAccountDirectory
{
    Task<IdentityAccountSnapshot> FindAsync(string userName, CancellationToken cancellationToken = default);
}
