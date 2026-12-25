using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Validation;
using DataTrace.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Identity;

public sealed class UserAdministration : IUserAdministration
{
    private readonly UserManager<ApplicationUser> _users;
    private readonly IAuditLogger _audit;
    private readonly ConfigDbContext _db;
    private readonly IConfigurationAuthorizer _authorizer;

    public UserAdministration(
        UserManager<ApplicationUser> users,
        IAuditLogger audit,
        ConfigDbContext db,
        IConfigurationAuthorizer authorizer)
    {
        _users = users;
        _audit = audit;
        _db = db;
        _authorizer = authorizer;
    }

    public async Task<IReadOnlyList<UserAccount>> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _authorizer.AuthorizeCurrentPermissionAsync(AppPermission.UserManage, cancellationToken).ConfigureAwait(false);
        }
        catch (ConfigurationAuthorizationException ex)
        {
            await TryWriteAuditAsync("", "List", "users", null, $"authorization denied: {ex.Message}", "Denied", cancellationToken)
                .ConfigureAwait(false);
            throw;
        }

        return await ListAccountsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<UserAccount>> ListAssignableAsync(
        string actor,
        CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(
            actor,
            [AppRoles.Administrator, AppRoles.Engineer],
            "ListAssignable",
            "",
            cancellationToken).ConfigureAwait(false);

        var accounts = await ListAccountsAsync(cancellationToken).ConfigureAwait(false);
        return accounts
            .Where(account => !account.IsDisabled
                              && !account.RequirePasswordChange
                              && !account.IsLocked
                              && account.Roles.Any(role => role is AppRoles.Administrator or AppRoles.Engineer or AppRoles.Operator))
            .ToList();
    }

    private async Task<IReadOnlyList<UserAccount>> ListAccountsAsync(CancellationToken cancellationToken)
    {
        var list = await _users.Users.ToListAsync(cancellationToken).ConfigureAwait(false);
        if (list.Count == 0)
        {
            return [];
        }

        // 角色关系一次取回来：原来在循环里对每个用户各调一次 GetRolesAsync，是 N+1 查询。
        var ids = list.Select(user => user.Id).ToList();
        var links = await _db.UserRoles
            .Where(link => ids.Contains(link.UserId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var roleIds = links.Select(link => link.RoleId).Distinct().ToList();
        var roleRows = await _db.Roles
            .Where(role => roleIds.Contains(role.Id))
            .Select(role => new { role.Id, role.Name })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var nameById = new Dictionary<string, string>();
        foreach (var row in roleRows)
        {
            nameById[row.Id] = row.Name ?? "";
        }

        var rolesByUser = links
            .GroupBy(link => link.UserId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(link => nameById.TryGetValue(link.RoleId, out var name) ? name : "")
                    .Where(name => name.Length > 0)
                    .ToList());

        var accounts = new List<UserAccount>(list.Count);
        foreach (var user in list)
        {
            var roles = rolesByUser.TryGetValue(user.Id, out var found) ? found : new List<string>();
            accounts.Add(ToAccount(user, roles));
        }

        return accounts
            .OrderBy(account => account.UserName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<UserAdminResult> CreateAsync(
        string userName,
        string displayName,
        string password,
        string role,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, [AppRoles.Administrator], "Create", userName, cancellationToken).ConfigureAwait(false);
        if (await _users.FindByNameAsync(userName).ConfigureAwait(false) is not null)
        {
            return await FinishAsync(
                    actor, "Create", userName, null, "duplicate username", "Failure",
                    UserAdminResult.Fail("该用户名已存在"), cancellationToken)
                .ConfigureAwait(false);
        }

        var user = new ApplicationUser
        {
            UserName = userName,
            DisplayName = displayName,
            Email = $"{userName}@datatrace.local",
            RequirePasswordChange = true
        };
        var created = await _users.CreateAsync(user, password).ConfigureAwait(false);
        if (!created.Succeeded)
        {
            var detail = IdentityErrorText.Format(created);
            return await FinishAsync(actor, "Create", userName, null, "create failed; " + detail, "Failure", UserAdminResult.Fail(detail), cancellationToken)
                .ConfigureAwait(false);
        }

        var roleResult = await _users.AddToRoleAsync(user, role).ConfigureAwait(false);
        if (!roleResult.Succeeded)
        {
            var detail = IdentityErrorText.Format(roleResult);
            // 不能留下"已创建但没有任何角色"的账号：它能不能登录、能看见什么全看授权配置，
            // 是个不确定的中间态。分配不成功就把账号撤掉，让管理员重来一次。
            var rolledBack = await _users.DeleteAsync(user).ConfigureAwait(false);
            var rollbackNote = rolledBack.Succeeded ? "已自动撤销该账号" : "撤销账号也失败了，请手动删除";
            return await FinishAsync(
                    actor,
                    "Create",
                    userName,
                    null,
                    $"rolled back; role={role} failed; {detail}; {rollbackNote}",
                    "Failure",
                    UserAdminResult.Fail($"创建失败（{rollbackNote}）：角色分配失败，{detail}"),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return await FinishAsync(
                actor,
                "Create",
                userName,
                null,
                $"display={displayName}; role={role}; requirePasswordChange=true",
                "Success",
                UserAdminResult.Ok($"已创建 {userName}"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<UserAdminResult> UpdateAsync(
        string userName,
        string displayName,
        IReadOnlyList<string> roles,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, [AppRoles.Administrator], "Update", userName, cancellationToken).ConfigureAwait(false);
        if (UserRoleRules.Error(roles) is { } roleError)
        {
            return await FinishAsync(
                    actor, "Update", userName, null, $"invalid roles; {roleError}", "Failure",
                    UserAdminResult.Warn(roleError), cancellationToken)
                .ConfigureAwait(false);
        }

        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return await FinishAsync(
                    actor, "Update", userName, null, "user not found", "Failure",
                    UserAdminResult.Fail("用户不存在，可能已被删除"), cancellationToken)
                .ConfigureAwait(false);
        }

        if (user.IsDisabled)
        {
            return await FinishAsync(
                    actor, "Update", userName, null, "disabled; update rejected", "Failure",
                    UserAdminResult.Fail("账号已禁用，请先启用后再修改"), cancellationToken)
                .ConfigureAwait(false);
        }

        var currentRoles = (await _users.GetRolesAsync(user).ConfigureAwait(false)).ToList();
        var previousDisplay = user.DisplayName;
        var administrators = await _users.GetUsersInRoleAsync(AppRoles.Administrator).ConfigureAwait(false);
        var activeAdminCount = administrators.Count(admin => !admin.IsDisabled);
        if (UserRoleRules.RemovesLastAdministrator(currentRoles, roles, activeAdminCount))
        {
            return await FinishAsync(
                    actor, "Update", userName,
                    $"display={previousDisplay}; roles={string.Join(',', currentRoles)}",
                    "rejected: removes last administrator", "Failure",
                    UserAdminResult.Fail("系统至少需要保留一个管理员账号，不能撤掉最后一个管理员"),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var failures = new List<string>();
        var toRemove = currentRoles.Except(roles).ToList();
        var toAdd = roles.Except(currentRoles).ToList();
        if (toRemove.Count > 0)
        {
            var removed = await _users.RemoveFromRolesAsync(user, toRemove).ConfigureAwait(false);
            if (!removed.Succeeded)
            {
                failures.Add("撤销角色失败：" + IdentityErrorText.Format(removed));
            }
        }

        if (toAdd.Count > 0)
        {
            var added = await _users.AddToRolesAsync(user, toAdd).ConfigureAwait(false);
            if (!added.Succeeded)
            {
                failures.Add("分配角色失败：" + IdentityErrorText.Format(added));
            }
        }

        if (user.DisplayName != displayName)
        {
            user.DisplayName = displayName;
            var updated = await _users.UpdateAsync(user).ConfigureAwait(false);
            if (!updated.Succeeded)
            {
                failures.Add("更新显示名失败：" + IdentityErrorText.Format(updated));
            }
        }

        // 权限发生变化立即轮换安全戳并递增权限版本：旧 Cookie / 旧电路在下次请求或敏感操作校验时被拒绝，同时撤销该用户的活跃 MCP 令牌。
        if (toRemove.Count > 0 || toAdd.Count > 0)
        {
            user.PermissionVersion++;
            var stamped = await _users.UpdateSecurityStampAsync(user).ConfigureAwait(false);
            if (!stamped.Succeeded)
            {
                failures.Add("轮换安全戳失败：" + IdentityErrorText.Format(stamped));
            }
            await RevokeUserMcpTokensAsync(user.UserName ?? userName, actor, cancellationToken).ConfigureAwait(false);
        }

        var actualUser = await _users.FindByIdAsync(user.Id).ConfigureAwait(false);
        var actualRoles = actualUser is null
            ? currentRoles
            : (await _users.GetRolesAsync(actualUser).ConfigureAwait(false)).ToList();
        var actualDisplay = actualUser?.DisplayName ?? displayName;
        var details = failures.Count == 0
            ? $"display={actualDisplay}; roles={string.Join(',', actualRoles)}"
            : $"partial; actual display={actualDisplay}; actual roles={string.Join(',', actualRoles)}; errors={string.Join(" | ", failures)}";
        var outcome = failures.Count == 0 ? UserAdminResult.Ok($"已更新 {userName}") : UserAdminResult.Fail("部分修改未生效：" + string.Join("；", failures));
        return await FinishAsync(
                actor,
                "Update",
                userName,
                $"display={previousDisplay}; roles={string.Join(',', currentRoles)}",
                details,
                failures.Count == 0 ? "Success" : "Failure",
                outcome,
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<UserAdminResult> UnlockAsync(string userName, string actor, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, [AppRoles.Administrator], "Unlock", userName, cancellationToken).ConfigureAwait(false);
        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return await FinishAsync(
                    actor, "Unlock", userName, null, "user not found", "Failure",
                    UserAdminResult.Fail("用户不存在，可能已被删除"), cancellationToken)
                .ConfigureAwait(false);
        }

        if (user.IsDisabled)
        {
            return await FinishAsync(
                    actor, "Unlock", userName, "disabled", "unlock rejected: disabled account", "Failure",
                    UserAdminResult.Warn("账号已禁用，请先启用账号后再解除锁定"), cancellationToken)
                .ConfigureAwait(false);
        }

        var failedBefore = user.AccessFailedCount;
        var cleared = await _users.SetLockoutEndDateAsync(user, null).ConfigureAwait(false);
        var counted = await _users.ResetAccessFailedCountAsync(user).ConfigureAwait(false);
        if (cleared.Succeeded && counted.Succeeded)
        {
            return await FinishAsync(
                    actor,
                    "Unlock",
                    userName,
                    $"failed={failedBefore}",
                    "lockout cleared",
                    "Success",
                    UserAdminResult.Ok($"已解除 {userName} 的登录锁定"),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var detail = IdentityErrorText.Format(cleared.Succeeded ? counted : cleared);
        return await FinishAsync(
                actor,
                "Unlock",
                userName,
                $"failed={failedBefore}",
                detail,
                "Failure",
                UserAdminResult.Fail("解除锁定失败：" + detail),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<UserAdminResult> ResetPasswordAsync(
        string userName,
        string password,
        string actor,
        CancellationToken cancellationToken = default)
        => ResetPasswordCoreAsync(userName, password, actor, "ResetPassword", cancellationToken);

    public Task<UserAdminResult> ForceResetPasswordAsync(
        string userName,
        string password,
        string actor,
        CancellationToken cancellationToken = default)
        => ResetPasswordCoreAsync(userName, password, actor, "ForceResetPassword", cancellationToken);

    private async Task<UserAdminResult> ResetPasswordCoreAsync(
        string userName,
        string password,
        string actor,
        string action,
        CancellationToken cancellationToken)
    {
        await AuthorizeAsync(actor, [AppRoles.Administrator], action, userName, cancellationToken).ConfigureAwait(false);
        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return await FinishAsync(
                    actor, action, userName, null, "user not found", "Failure",
                    UserAdminResult.Fail("用户不存在，可能已被删除"), cancellationToken)
                .ConfigureAwait(false);
        }

        if (user.IsDisabled)
        {
            return await FinishAsync(
                    actor, action, userName, null, "reset rejected: disabled account", "Failure",
                    UserAdminResult.Fail("账号已禁用，请先启用后再重置密码"), cancellationToken)
                .ConfigureAwait(false);
        }

        var token = await _users.GeneratePasswordResetTokenAsync(user).ConfigureAwait(false);
        var reset = await _users.ResetPasswordAsync(user, token, password).ConfigureAwait(false);
        if (!reset.Succeeded)
        {
            var detail = IdentityErrorText.Format(reset);
            return await FinishAsync(
                    actor, action, userName, null, detail, "Failure",
                    UserAdminResult.Fail("重置失败：" + detail), cancellationToken)
                .ConfigureAwait(false);
        }

        // 管理员重置即强制改密：清除锁定痕迹，设置下次登录必须改密，并再次轮换安全戳使旧会话立即失效。
        user.RequirePasswordChange = true;
        user.MustChangePassword = false;
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
        user.PermissionVersion++;
        var updated = await _users.UpdateAsync(user).ConfigureAwait(false);
        if (!updated.Succeeded)
        {
            var detail = IdentityErrorText.Format(updated);
            return await FinishAsync(
                    actor, action, userName, null, $"password reset; flag update failed: {detail}", "Failure",
                    UserAdminResult.Fail("密码已重置，但强制改密标记保存失败：" + detail), cancellationToken)
                .ConfigureAwait(false);
        }

        var stamped = await _users.UpdateSecurityStampAsync(user).ConfigureAwait(false);
        if (!stamped.Succeeded)
        {
            var detail = IdentityErrorText.Format(stamped);
            return await FinishAsync(
                    actor, action, userName, null, $"password reset; stamp update failed: {detail}", "Failure",
                    UserAdminResult.Fail("密码已重置，但旧会话失效处理失败：" + detail), cancellationToken)
                .ConfigureAwait(false);
        }

        return await FinishAsync(
                actor,
                action,
                userName,
                "password reset",
                "requirePasswordChange=true; security stamp rotated",
                "Success",
                UserAdminResult.Ok($"已重置 {userName} 的密码"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<UserAdminResult> ChangePasswordAsync(
        string userName,
        string currentPassword,
        string newPassword,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(userName, actor, StringComparison.OrdinalIgnoreCase))
        {
            await AuthorizeAsync(actor, [AppRoles.Administrator], "ChangePassword", userName, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await AuthorizeAsync(actor, AppRoles.All, "ChangePassword", userName, cancellationToken)
                .ConfigureAwait(false);
        }

        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return await FinishAsync(
                    actor, "ChangePassword", userName, null, "user not found", "Failure",
                    UserAdminResult.Fail("用户不存在，可能已被删除"), cancellationToken)
                .ConfigureAwait(false);
        }

        if (user.IsDisabled)
        {
            return await FinishAsync(
                    actor, "ChangePassword", userName, null, "change rejected: disabled account", "Failure",
                    UserAdminResult.Fail("账号已禁用，无法修改密码"), cancellationToken)
                .ConfigureAwait(false);
        }

        // 先单独验一次旧密码：ChangePasswordAsync 失败时只回 Identity 的错误码，
        // 单独验过才能明确说"当前密码不正确"，而不是让用户去猜那串英文码。
        if (!await _users.CheckPasswordAsync(user, currentPassword).ConfigureAwait(false))
        {
            var wrong = new UserAdminResult
            {
                Status = UserAdminStatus.Error,
                Message = "当前密码不正确",
                Code = "current"
            };
            return await FinishAsync(
                    actor, "ChangePassword", userName, null, "current password incorrect", "Failure",
                    wrong, cancellationToken)
                .ConfigureAwait(false);
        }

        // 清理旧版本留下的标记与强制改密标记，与新密码一并持久化，并递增权限版本使旧主体失效。
        user.MustChangePassword = false;
        user.RequirePasswordChange = false;
        user.PermissionVersion++;

        var changed = await _users.ChangePasswordAsync(user, currentPassword, newPassword).ConfigureAwait(false);
        if (!changed.Succeeded)
        {
            var detail = IdentityErrorText.Format(changed);
            // 旧密码已经单独验过，走到这里基本只剩"新密码不合策略"一类，故归类为 policy。
            return await FinishAsync(
                    actor,
                    "ChangePassword",
                    userName,
                    null,
                    detail,
                    "Failure",
                    new UserAdminResult
                    {
                        Status = UserAdminStatus.Error,
                        Message = "修改密码失败：" + detail,
                        Code = "policy"
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return await FinishAsync(
                actor,
                "ChangePassword",
                userName,
                null,
                "password changed by self; requirePasswordChange=false",
                "Success",
                UserAdminResult.Ok("密码已修改，下次登录请使用新密码"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<UserAdminResult> DeleteAsync(string userName, string actor, CancellationToken cancellationToken = default)
        => DisableCoreAsync(userName, actor, "Delete", cancellationToken);

    public Task<UserAdminResult> DisableAsync(string userName, string actor, CancellationToken cancellationToken = default)
        => DisableCoreAsync(userName, actor, "Disable", cancellationToken);

    private async Task<UserAdminResult> DisableCoreAsync(
        string userName,
        string actor,
        string action,
        CancellationToken cancellationToken)
    {
        await AuthorizeAsync(actor, [AppRoles.Administrator], action, userName, cancellationToken).ConfigureAwait(false);
        if (string.Equals(userName, actor, StringComparison.OrdinalIgnoreCase))
        {
            return await FinishAsync(
                    actor, action, userName, null, "rejected: self", "Failure",
                    UserAdminResult.Warn(action == "Delete" ? "不能删除当前登录账号" : "不能禁用当前登录账号"),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return await FinishAsync(
                    actor, action, userName, null, "user not found", "Failure",
                    UserAdminResult.Fail("用户不存在，可能已被删除"), cancellationToken)
                .ConfigureAwait(false);
        }

        var roles = (await _users.GetRolesAsync(user).ConfigureAwait(false)).ToList();
        if (user.IsDisabled)
        {
            return await FinishAsync(
                    actor, action, userName, $"roles={string.Join(',', roles)}", "already disabled", "Failure",
                    UserAdminResult.Warn($"账号 {userName} 已处于禁用状态"), cancellationToken)
                .ConfigureAwait(false);
        }

        if (roles.Contains(AppRoles.Administrator))
        {
            var administrators = await _users.GetUsersInRoleAsync(AppRoles.Administrator).ConfigureAwait(false);
            if (administrators.Count(admin => !admin.IsDisabled) <= 1)
            {
                return await FinishAsync(
                        actor, action, userName, $"roles={string.Join(',', roles)}",
                        "rejected: last administrator", "Failure",
                        UserAdminResult.Fail("系统至少需要保留一个管理员账号"), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        // 软删除：不物理删除账号，保留历史审计归属；禁用标记 + 锁定 + 安全戳轮换使登录与会话立即失效。
        user.IsDisabled = true;
        user.DisabledAt = DateTimeOffset.Now;
        user.LockoutEnabled = true;
        user.LockoutEnd = DateTimeOffset.MaxValue;
        user.AccessFailedCount = 0;
        user.PermissionVersion++;
        var updated = await _users.UpdateAsync(user).ConfigureAwait(false);
        if (!updated.Succeeded)
        {
            var detail = IdentityErrorText.Format(updated);
            return await FinishAsync(
                    actor, action, userName, $"roles={string.Join(',', roles)}", detail, "Failure",
                    UserAdminResult.Fail(detail), cancellationToken)
                .ConfigureAwait(false);
        }

        var stamped = await _users.UpdateSecurityStampAsync(user).ConfigureAwait(false);
        if (!stamped.Succeeded)
        {
            var detail = IdentityErrorText.Format(stamped);
            return await FinishAsync(
                    actor, action, userName, $"roles={string.Join(',', roles)}", detail, "Failure",
                    UserAdminResult.Fail(detail), cancellationToken)
                .ConfigureAwait(false);
        }

        await RevokeUserMcpTokensAsync(user.UserName ?? userName, actor, cancellationToken).ConfigureAwait(false);

        var successMessage = action == "Delete" ? $"已删除 {userName}（已禁用，可重新启用）" : $"已禁用 {userName}";
        return await FinishAsync(
                actor,
                action,
                userName,
                $"roles={string.Join(',', roles)}; disabled=false",
                "soft-deleted; disabled=true; security stamp rotated",
                "Success",
                UserAdminResult.Ok(successMessage),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<UserAdminResult> EnableAsync(
        string userName,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, [AppRoles.Administrator], "Enable", userName, cancellationToken).ConfigureAwait(false);
        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            return await FinishAsync(
                    actor, "Enable", userName, null, "user not found", "Failure",
                    UserAdminResult.Fail("用户不存在，可能已被删除"), cancellationToken)
                .ConfigureAwait(false);
        }

        if (!user.IsDisabled)
        {
            return await FinishAsync(
                    actor, "Enable", userName, "disabled=false", "already enabled", "Failure",
                    UserAdminResult.Warn($"账号 {userName} 当前未禁用"), cancellationToken)
                .ConfigureAwait(false);
        }

        user.IsDisabled = false;
        user.DisabledAt = null;
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
        user.PermissionVersion++;
        var updated = await _users.UpdateAsync(user).ConfigureAwait(false);
        if (!updated.Succeeded)
        {
            var detail = IdentityErrorText.Format(updated);
            return await FinishAsync(
                    actor, "Enable", userName, "disabled=true", detail, "Failure",
                    UserAdminResult.Fail(detail), cancellationToken)
                .ConfigureAwait(false);
        }

        await _users.UpdateSecurityStampAsync(user).ConfigureAwait(false);
        return await FinishAsync(
                actor,
                "Enable",
                userName,
                "disabled=true",
                "disabled=false; security stamp rotated",
                "Success",
                UserAdminResult.Ok($"已启用 {userName}"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task AuthorizeAsync(
        string actor,
        IReadOnlyCollection<string> allowedRoles,
        string action,
        string key,
        CancellationToken cancellationToken)
    {
        try
        {
            // 用户管理写入统一按权限矩阵复核，不再依赖页面的 [Authorize(Roles)]。
            if (allowedRoles.Count == 1 && allowedRoles.Contains(AppRoles.Administrator))
            {
                await _authorizer.AuthorizePermissionAsync(actor, AppPermission.UserManage, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await _authorizer.AuthorizeRoleAsync(actor, allowedRoles, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ConfigurationAuthorizationException ex)
        {
            await TryWriteAuditAsync(actor, action, key, null, $"authorization denied: {ex.Message}", "Denied", cancellationToken)
                .ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryWriteAuditAsync(
        string actor,
        string action,
        string key,
        string? oldValue,
        string? newValue,
        string outcome,
        CancellationToken cancellationToken)
    {
        try
        {
            await _audit.WriteAsync(actor, action, "User", key, oldValue, newValue, cancellationToken, outcome)
                .ConfigureAwait(false);
        }
        catch
        {
            // 权限拒绝是主流程要抛出的异常；审计写入失败不能把原拒绝原因吞掉。
        }
    }

    private async Task RevokeUserMcpTokensAsync(string userName, string actor, CancellationToken cancellationToken)
    {
        try
        {
            var active = await _db.McpAccessTokens
                .Where(t => t.UserName == userName && t.RevokedAt == null)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (active.Count == 0)
            {
                return;
            }

            var now = DateTime.Now;
            foreach (var token in active)
            {
                token.RevokedAt = now;
                token.RevokedBy = actor;
            }
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task<UserAdminResult> FinishAsync(
        string actor,
        string action,
        string key,
        string? oldValue,
        string? newValue,
        string outcome,
        UserAdminResult result,
        CancellationToken cancellationToken)
    {
        try
        {
            if (outcome == "Success")
            {
                await _audit.WriteAsync(actor, action, "User", key, oldValue, newValue, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await _audit.WriteAsync(actor, action, "User", key, oldValue, newValue, cancellationToken, outcome)
                    .ConfigureAwait(false);
            }
            return result;
        }
        catch (Exception ex)
        {
            return new UserAdminResult
            {
                Status = result.Status,
                Message = result.Message,
                AuditError = ex.Message,
                Code = result.Code
            };
        }
    }

    private static UserAccount ToAccount(ApplicationUser user, IList<string> roles)
    {
        var locked = !user.IsDisabled && user.LockoutEnd is { } end && end > DateTimeOffset.Now;
        return new UserAccount
        {
            UserName = user.UserName ?? "",
            DisplayName = user.DisplayName,
            Roles = roles.ToList(),
            LockoutEnd = user.IsDisabled ? null : user.LockoutEnd,
            AccessFailedCount = user.AccessFailedCount,
            IsLocked = locked,
            IsDisabled = user.IsDisabled,
            DisabledAt = user.DisabledAt,
            RequirePasswordChange = user.RequirePasswordChange
        };
    }
}
