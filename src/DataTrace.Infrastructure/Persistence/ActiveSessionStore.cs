using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class ActiveSessionStore : IActiveSessionStore
{
    private readonly ConfigDbContext _db;
    private readonly IDbContextFactory<ConfigDbContext>? _factory;

    /// <summary>
    /// 独立操作默认走工厂新建上下文，避免同一电路/作用域里多个更新或查询并发使用同一个 DbContext；
    /// 测试可只传 ConfigDbContext，沿用共享上下文便于断言。
    /// </summary>
    public ActiveSessionStore(ConfigDbContext db, IDbContextFactory<ConfigDbContext>? factory = null)
    {
        _db = db;
        _factory = factory;
    }

    public async Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
    {
        await using var owned = _factory?.CreateDbContext();
        var db = owned ?? _db;
        return await db.ActiveSessions.FirstOrDefaultAsync(x => x.PalletCode == palletCode, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default)
    {
        await using var owned = _factory?.CreateDbContext();
        var db = owned ?? _db;
        var existing = await db.ActiveSessions.FirstOrDefaultAsync(x => x.PalletCode == session.PalletCode, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            db.ActiveSessions.Add(session);
        }
        else
        {
            existing.SerialNo = session.SerialNo;
            existing.SessionId = session.SessionId;
            existing.MonthKey = session.MonthKey;
            existing.StartTime = session.StartTime;
            existing.RecipeCode = session.RecipeCode ?? "";
            // 快照只在首站写一次：后续工站的索引更新不带快照，null 时保留首站固化的参数，
            // 不能被覆盖成空 —— 否则“冻结”就只剩名字。
            existing.RecipeSnapshot = session.RecipeSnapshot ?? existing.RecipeSnapshot;
            existing.LastStationId = session.LastStationId;
            existing.LastStationCode = session.LastStationCode ?? "";
            existing.LastActivityAt = session.LastActivityAt;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
    {
        await using var owned = _factory?.CreateDbContext();
        var db = owned ?? _db;
        var existing = await db.ActiveSessions.FirstOrDefaultAsync(x => x.PalletCode == palletCode, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        db.ActiveSessions.Remove(existing);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var owned = _factory?.CreateDbContext();
        var db = owned ?? _db;
        return await db.ActiveSessions.AsNoTracking()
            .OrderBy(x => x.StartTime)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
