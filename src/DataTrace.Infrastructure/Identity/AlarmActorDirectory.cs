using DataTrace.Application.Alarms;
using DataTrace.Application.Identity;

namespace DataTrace.Infrastructure.Identity;

/// <summary>
/// 按登录名查询 Identity 角色，供报警模块后端授权复用统一权限矩阵。
/// 每次查询都重新读取账号状态；已删除、禁用或锁定的账号不再具备任何角色。
/// </summary>
public sealed class AlarmActorDirectory(IIdentityAccountDirectory accounts) : IAlarmActorDirectory
{
    public async Task<IReadOnlyList<string>> GetRolesAsync(string userName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(userName))
        {
            return [];
        }

        var account = await accounts.FindAsync(userName, cancellationToken).ConfigureAwait(false);
        return account.IsUsable ? account.Roles : [];
    }
}
