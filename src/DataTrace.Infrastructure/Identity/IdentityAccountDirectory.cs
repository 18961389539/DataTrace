using DataTrace.Application.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Infrastructure.Identity;

/// <summary>按登录名从 Identity 库重新读取账号状态与当前角色，供业务服务二次授权复用。</summary>
public sealed class IdentityAccountDirectory(IServiceScopeFactory scopeFactory) : IIdentityAccountDirectory
{
    public async Task<IdentityAccountSnapshot> FindAsync(string userName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(userName))
        {
            return IdentityAccountSnapshot.Missing("");
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByNameAsync(userName.Trim()).ConfigureAwait(false);
        if (user is null)
        {
            return IdentityAccountSnapshot.Missing(userName.Trim());
        }

        var locked = await users.IsLockedOutAsync(user).ConfigureAwait(false);
        var roles = (await users.GetRolesAsync(user).ConfigureAwait(false)).ToArray();
        return new IdentityAccountSnapshot(
            user.UserName ?? userName.Trim(),
            Exists: true,
            user.IsDisabled,
            locked,
            user.SecurityStamp,
            user.PermissionVersion,
            roles);
    }
}
