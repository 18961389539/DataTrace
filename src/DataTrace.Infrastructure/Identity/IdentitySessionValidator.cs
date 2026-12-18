using System.Globalization;
using System.Security.Claims;
using DataTrace.Application.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DataTrace.Infrastructure.Identity;

/// <summary>
/// 身份复核实现：每次复核都创建全新 scope 与 DbContext，绝不使用长期电路缓存的账号对象。
/// 覆盖用户存在性、禁用、锁定、密码安全戳、角色集合与权限版本六项。
/// </summary>
public sealed class IdentitySessionValidator : IIdentitySessionValidator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IdentityOptions _identityOptions;

    public IdentitySessionValidator(IServiceScopeFactory scopeFactory, IOptions<IdentityOptions> identityOptions)
    {
        _scopeFactory = scopeFactory;
        _identityOptions = identityOptions.Value;
    }

    public async Task<IdentitySessionValidationResult> ValidateAsync(
        ClaimsPrincipal principal,
        IReadOnlyCollection<string>? allowedRoles = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Unauthenticated, "当前会话未登录，请重新登录");
        }

        var id = principal.FindFirstValue(_identityOptions.ClaimsIdentity.UserIdClaimType);
        var name = principal.Identity.Name;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.MissingIdentity, "当前会话缺少身份标识，请重新登录");
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(id).ConfigureAwait(false);
        if (user is null || !string.Equals(user.UserName, name, StringComparison.OrdinalIgnoreCase))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Deleted, "账号已删除或已失效，请重新登录");
        }

        if (user.IsDisabled)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Disabled, "账号已禁用，请重新登录");
        }

        var lockoutEnd = await users.GetLockoutEndDateAsync(user).ConfigureAwait(false);
        if (lockoutEnd is { } until && until > DateTimeOffset.UtcNow)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Locked, "账号当前处于锁定状态，请稍后重试或重新登录");
        }

        var stampClaim = principal.FindFirstValue(_identityOptions.ClaimsIdentity.SecurityStampClaimType);
        var currentStamp = await users.GetSecurityStampAsync(user).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stampClaim)
            || !string.Equals(stampClaim, currentStamp, StringComparison.Ordinal))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.SecurityStampChanged, "账号凭据已变更，旧会话已失效，请重新登录");
        }

        var storedRoles = (await users.GetRolesAsync(user).ConfigureAwait(false)).ToArray();
        var principalRoles = principal.FindAll(_identityOptions.ClaimsIdentity.RoleClaimType)
            .Select(claim => claim.Value)
            .Where(role => !string.IsNullOrWhiteSpace(role))
            .ToHashSet(StringComparer.Ordinal);
        if (!storedRoles.ToHashSet(StringComparer.Ordinal).SetEquals(principalRoles))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.RoleChanged, "账号角色已变更，旧会话已失效，请重新登录");
        }

        var versionClaim = principal.FindFirstValue(IdentityClaimTypes.PermissionVersion);
        if (!int.TryParse(versionClaim, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
            || version != user.PermissionVersion)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.PermissionVersionChanged, "账号权限版本已变化，旧会话已失效，请重新登录");
        }

        if (allowedRoles is { Count: > 0 }
            && !storedRoles.Any(role => allowedRoles.Contains(role, StringComparer.Ordinal)))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.NotAuthorized, "当前账号已无执行该操作的权限，操作已拒绝");
        }

        return IdentitySessionValidationResult.Valid(storedRoles, user.PermissionVersion);
    }

    public async Task<IdentitySessionValidationResult> ValidateActorAsync(
        string actor,
        AppPermission? permission = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(actor))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.MissingIdentity, "缺少操作人身份，已拒绝操作");
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync(actor.Trim()).ConfigureAwait(false);
        if (user is null)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Deleted, "账号已删除或不存在，请重新登录");
        }

        if (user.IsDisabled)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Disabled, "账号已禁用，无法执行该操作");
        }

        var lockoutEnd = await users.GetLockoutEndDateAsync(user).ConfigureAwait(false);
        if (lockoutEnd is { } until && until > DateTimeOffset.UtcNow)
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.Locked, "账号当前处于锁定状态，无法执行该操作");
        }

        var roles = (await users.GetRolesAsync(user).ConfigureAwait(false)).ToArray();
        if (permission is { } required && !PermissionMatrix.Allows(roles, required))
        {
            return IdentitySessionValidationResult.Fail(
                IdentitySessionState.NotAuthorized,
                $"当前账号没有“{PermissionMatrix.Describe(required)}”权限，操作已拒绝");
        }

        return IdentitySessionValidationResult.Valid(roles, user.PermissionVersion);
    }
}
