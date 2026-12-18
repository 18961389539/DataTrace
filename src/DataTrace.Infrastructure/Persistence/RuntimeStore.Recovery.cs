using DataTrace.Application.Runtime;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

// 托盘会话恢复读取/补齐：启动恢复屏障用它读取断电遗留的未完成会话、末站进展与关闭修正。
public sealed partial class RuntimeStore : IPalletSessionRecoveryStore
{
    public async Task<IReadOnlyList<UnfinishedSessionInfo>> ListUnfinishedSessionsAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new List<UnfinishedSessionInfo>();
        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            if (!_factory.Exists(monthKey))
            {
                continue;
            }

            await using var db = _factory.Open(monthKey);
            var sessions = await db.PalletSessions.AsNoTracking()
                .Where(x => x.Status != SessionStatus.Closed || x.EndTime == null)
                .OrderBy(x => x.StartTime)
                .ThenBy(x => x.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (sessions.Count == 0)
            {
                continue;
            }

            var ids = sessions.Select(x => x.Id).ToList();
            var records = await db.CollectRecords.AsNoTracking()
                .Where(x => ids.Contains(x.PalletSessionId))
                .Select(x => new
                {
                    x.PalletSessionId,
                    x.StationId,
                    x.StationCode,
                    x.RecipeCode,
                    x.TriggerTime,
                    x.CompleteTime,
                    x.Id
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var session in sessions)
            {
                var own = records
                    .Where(x => x.PalletSessionId == session.Id)
                    .OrderBy(x => x.TriggerTime)
                    .ThenBy(x => x.Id)
                    .ToList();
                var recipeCode = own.Select(x => x.RecipeCode)
                    .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
                var last = own.LastOrDefault();
                result.Add(new UnfinishedSessionInfo(
                    monthKey,
                    session.Id,
                    session.Status,
                    session.SerialNo,
                    session.PalletCode,
                    session.PalletIdentity,
                    session.EventIdentity,
                    session.TriggerValue,
                    session.AckValue,
                    session.DeviceTargetFingerprint,
                    session.StartTime,
                    session.EndTime,
                    session.CloseReason,
                    session.LastConfirmedAt,
                    recipeCode,
                    session.RecipeSnapshot,
                    last?.StationId ?? 0,
                    last?.StationCode ?? "",
                    last?.CompleteTime));
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<SessionStationProgress>> ListSessionProgressAsync(
        string monthKey,
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_factory.Exists(monthKey) || sessionId <= 0)
        {
            return [];
        }

        await using var db = _factory.Open(monthKey);
        return await db.CollectRecords.AsNoTracking()
            .Where(x => x.PalletSessionId == sessionId)
            .OrderBy(x => x.TriggerTime)
            .ThenBy(x => x.Id)
            .Select(x => new SessionStationProgress(
                x.StationId,
                x.StationCode,
                x.TriggerTime,
                x.CompleteTime,
                x.ResultCode,
                x.Judgement,
                x.EventIdentity))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SessionRecoveryState?> FindSessionAsync(
        string monthKey,
        long sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_factory.Exists(monthKey) || sessionId <= 0)
        {
            return null;
        }

        await using var db = _factory.Open(monthKey);
        return await db.PalletSessions.AsNoTracking()
            .Where(x => x.Id == sessionId)
            .Select(x => new SessionRecoveryState(
                monthKey,
                x.Id,
                x.SerialNo,
                x.PalletCode,
                x.Status,
                x.EndTime,
                x.CloseReason))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> CompleteRecoveredSessionAsync(
        string monthKey,
        long sessionId,
        DateTime endedAt,
        string closeReason,
        string? eventIdentity = null,
        short? ackValue = null,
        CancellationToken cancellationToken = default)
    {
        if (!_factory.Exists(monthKey) || sessionId <= 0)
        {
            return false;
        }

        await using var db = _factory.Open(monthKey);
        var session = await db.PalletSessions.FindAsync([sessionId], cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return false;
        }

        var changed = PalletSessionStateMachine.CompleteLastStation(
            session,
            endedAt,
            ackValue,
            confirmedAt: null,
            eventIdentity,
            closeReason);
        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }
}
