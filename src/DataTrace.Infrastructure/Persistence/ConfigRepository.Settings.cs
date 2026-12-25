using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class ConfigRepository
{
    public async Task SaveSettingsAsync(SaveSettingsCommand command, CancellationToken cancellationToken = default)
    {
        var settings = command.ToEntity();
        // 界面的 Min/Max 只是输入框行为，脚本与历史脏数据可以直接写库：
        // 保留年数为 0 会被清理任务当成 1 年（删数据），扫描间隔为 0 会被采集端当成 20ms（压垮 PLC 通讯）。
        if (SettingsLimits.Error(settings) is { } error)
        {
            throw new InvalidOperationException(error);
        }

        if (settings.Id == 0)
        {
            _db.SystemSettings.Add(settings);
        }
        else
        {
            var existing = await _db.SystemSettings
                .FirstOrDefaultAsync(x => x.Id == settings.Id, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                _db.SystemSettings.Add(settings);
            }
            else
            {
                _db.Entry(existing).CurrentValues.SetValues(settings);
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _timeZoneProvider?.Invalidate();
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<MesOutboxSnapshot> GetMesOutboxStatusAsync(CancellationToken cancellationToken = default)
        => ReadAsync(db => LoadMesOutboxStatusAsync(db, cancellationToken), cancellationToken);

    public Task<bool> HasPendingMesOutboxForMonthAsync(string monthKey, CancellationToken cancellationToken = default)
        => ReadAsync(db => db.MesOutbox.AsNoTracking()
            .AnyAsync(x => x.MonthKey == monthKey
                && (x.Status == MesOutboxStatus.Pending
                    || x.Status == MesOutboxStatus.Sending
                    || x.Status == MesOutboxStatus.RetryWaiting
                    || x.Status == MesOutboxStatus.Accepted
                    || x.Status == MesOutboxStatus.ManualReview), cancellationToken), cancellationToken);

    public Task<MesSessionOutbox?> FindMesOutboxAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
        => ReadAsync(
            async db => await db.MesOutbox.AsNoTracking()
                .Where(x => x.MonthKey == monthKey && x.PalletSessionId == sessionId)
                // 同一个会话理论上只有一行；取最新的一行是为了容忍历史脏数据里重复入队过的那种。
                .OrderByDescending(x => x.Id)
                .Select(x => new MesSessionOutbox
                {
                    Status = x.Status,
                    AttemptCount = x.AttemptCount,
                    CreatedAt = x.CreatedAt,
                    LastAttemptAt = x.LastAttemptAt,
                    LastError = x.LastError,
                    IdempotencyKey = x.IdempotencyKey,
                    LastResponseStatusCode = x.LastResponseStatusCode,
                    CustomerReceiptNo = x.CustomerReceiptNo,
                    BusinessCode = x.BusinessCode,
                    AcceptedAt = x.AcceptedAt,
                    FinalizedAt = x.FinalizedAt
                })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false),
            cancellationToken);

    private static async Task<MesOutboxSnapshot> LoadMesOutboxStatusAsync(ConfigDbContext db, CancellationToken cancellationToken)
    {
        var now = DateTime.Now;
        var openStatuses = new[]
        {
            MesOutboxStatus.Pending,
            MesOutboxStatus.Sending,
            MesOutboxStatus.RetryWaiting,
            MesOutboxStatus.Accepted,
            MesOutboxStatus.ManualReview
        };

        var open = await db.MesOutbox.AsNoTracking()
            .Where(x => openStatuses.Contains(x.Status))
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(x => x.CreatedAt) })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var statusCounts = await db.MesOutbox.AsNoTracking()
            .GroupBy(x => x.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // 成功与失败都写 LastAttemptAt，所以按它倒序取第一行就是"最近一次尝试"。
        var lastAttempt = await db.MesOutbox.AsNoTracking()
            .Where(x => x.LastAttemptAt != null)
            .OrderByDescending(x => x.LastAttemptAt)
            .Select(x => new { x.LastAttemptAt, x.Status, x.LastError })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var lastSuccessAt = await db.MesOutbox.AsNoTracking()
            .Where(x => (x.Status == MesOutboxStatus.Sent || x.Status == MesOutboxStatus.Booked) && x.LastAttemptAt != null)
            .OrderByDescending(x => x.LastAttemptAt)
            .Select(x => x.LastAttemptAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var lastFailureAt = await db.MesOutbox.AsNoTracking()
            .Where(x => x.LastAttemptAt != null
                        && x.Status != MesOutboxStatus.Sent
                        && x.Status != MesOutboxStatus.Booked
                        && x.Status != MesOutboxStatus.Accepted)
            .OrderByDescending(x => x.LastAttemptAt)
            .Select(x => x.LastAttemptAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var timeoutMinutes = await db.SystemSettings.AsNoTracking()
            .OrderBy(x => x.Id)
            .Select(x => (int?)x.MesAcceptedTimeoutMinutes)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? 30;
        var acceptedCutoff = now.AddMinutes(-Math.Max(1, timeoutMinutes));
        var acceptedRows = await db.MesOutbox.AsNoTracking()
            .Where(x => x.Status == MesOutboxStatus.Accepted && x.AcceptedAt != null)
            .Select(x => new { x.AcceptedAt, x.InterfaceConfigSnapshotJson })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        // 已受理超时按每条消息锁定的快照判断；无快照的旧消息回退当前配置时限。
        var acceptedOverdue = acceptedRows.Count(x =>
            MesInterfaceConfigSnapshot.TryParse(x.InterfaceConfigSnapshotJson) is { AcceptedTimeoutMinutes: > 0 } snapshot
                ? x.AcceptedAt < now.AddMinutes(-Math.Max(1, snapshot.AcceptedTimeoutMinutes))
                : x.AcceptedAt < acceptedCutoff);
        var openSnapshotRows = await db.MesOutbox.AsNoTracking()
            .Where(x => openStatuses.Contains(x.Status))
            .Select(x => x.InterfaceConfigSnapshotJson)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var unboundBacklog = openSnapshotRows.Count(string.IsNullOrWhiteSpace);

        var byStation = await LoadBucketAsync(db, x => x.StationCode ?? "(未标记)", cancellationToken).ConfigureAwait(false);
        var byMessageType = await LoadBucketAsync(db, x => x.MessageType, cancellationToken).ConfigureAwait(false);

        return new MesOutboxSnapshot
        {
            PendingCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.Pending)?.Count ?? 0,
            SendingCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.Sending)?.Count ?? 0,
            RetryWaitingCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.RetryWaiting)?.Count ?? 0,
            DeadLetterCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.DeadLetter)?.Count ?? 0,
            ManuallyResolvedCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.ManuallyResolved)?.Count ?? 0,
            AcceptedCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.Accepted)?.Count ?? 0,
            SentCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.Sent)?.Count ?? 0,
            BookedCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.Booked)?.Count ?? 0,
            BusinessRejectedCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.BusinessRejected)?.Count ?? 0,
            ManualReviewCount = statusCounts.FirstOrDefault(x => x.Status == MesOutboxStatus.ManualReview)?.Count ?? 0,
            AcceptedOverdueCount = acceptedOverdue,
            UnboundBacklogCount = unboundBacklog,
            OldestPendingAt = open?.Oldest,
            OldestMessageAge = open?.Oldest is { } oldest ? now - oldest : null,
            LastAttemptAt = lastAttempt?.LastAttemptAt,
            LastAttemptSucceeded = lastAttempt is null
                ? null
                : lastAttempt.Status is MesOutboxStatus.Sent or MesOutboxStatus.Booked,
            LastError = lastAttempt?.LastError,
            LastSuccessAt = lastSuccessAt,
            LastFailureAt = lastFailureAt,
            ByStation = byStation,
            ByMessageType = byMessageType
        };
    }

    private static async Task<IReadOnlyList<MesOutboxCountBy>> LoadBucketAsync(
        ConfigDbContext db,
        System.Linq.Expressions.Expression<Func<MesOutboxItem, string>> keySelector,
        CancellationToken cancellationToken)
    {
        var grouped = await db.MesOutbox.AsNoTracking()
            .GroupBy(keySelector)
            .Select(g => new
            {
                Key = g.Key,
                Pending = g.Count(x => x.Status == MesOutboxStatus.Pending),
                Sending = g.Count(x => x.Status == MesOutboxStatus.Sending),
                RetryWaiting = g.Count(x => x.Status == MesOutboxStatus.RetryWaiting),
                DeadLetter = g.Count(x => x.Status == MesOutboxStatus.DeadLetter),
                Sent = g.Count(x => x.Status == MesOutboxStatus.Sent),
                Booked = g.Count(x => x.Status == MesOutboxStatus.Booked),
                Accepted = g.Count(x => x.Status == MesOutboxStatus.Accepted),
                BusinessRejected = g.Count(x => x.Status == MesOutboxStatus.BusinessRejected),
                ManualReview = g.Count(x => x.Status == MesOutboxStatus.ManualReview),
                ManuallyResolved = g.Count(x => x.Status == MesOutboxStatus.ManuallyResolved)
            })
            .OrderBy(x => x.Key)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return grouped
            .Select(x => new MesOutboxCountBy(
                x.Key, x.Pending, x.Sending, x.RetryWaiting, x.DeadLetter, x.Sent,
                x.Booked, x.Accepted, x.BusinessRejected, x.ManualReview, x.ManuallyResolved))
            .ToList();
    }

    public async Task BumpVersionAsync(CancellationToken cancellationToken = default)
    {
        var row = await _db.ConfigVersions.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            _db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
        }
        else
        {
            row.Version++;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
