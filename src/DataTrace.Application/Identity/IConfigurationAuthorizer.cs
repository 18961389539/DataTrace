namespace DataTrace.Application.Identity;

/// <summary>Validates the current interactive identity against current account state before a sensitive configuration mutation.</summary>
public interface IConfigurationAuthorizer
{
    /// <summary>Throws <see cref="ConfigurationAuthorizationException"/> when the circuit's identity is no longer allowed to edit configuration.</summary>
    Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default);

    /// <summary>Checks the current circuit identity against an explicit current role set.</summary>
    Task AuthorizeRoleAsync(
        string actor,
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken = default);

    /// <summary>Checks the current circuit identity against an explicit current role set when the caller has no actor argument.</summary>
    Task AuthorizeCurrentRoleAsync(
        IReadOnlyCollection<string> allowedRoles,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 按统一授权矩阵校验当前账号是否具备指定权限，并重新读取账号状态与权限版本。
    /// 默认实现把权限映射到角色集合后复用 <see cref="AuthorizeRoleAsync"/>，测试替身无需重复实现。
    /// </summary>
    Task AuthorizePermissionAsync(
        string actor,
        AppPermission permission,
        CancellationToken cancellationToken = default)
        => AuthorizeRoleAsync(actor, PermissionMatrix.RolesFor(permission), cancellationToken);

    /// <summary>无 actor 参数时按统一授权矩阵校验当前电路身份。</summary>
    Task AuthorizeCurrentPermissionAsync(
        AppPermission permission,
        CancellationToken cancellationToken = default)
        => AuthorizeCurrentRoleAsync(PermissionMatrix.RolesFor(permission), cancellationToken);
}

/// <summary>A sensitive action was rejected because the current account or circuit is no longer authorized.</summary>
public sealed class ConfigurationAuthorizationException(string message) : Exception(message);
