using DataTrace.Application.Runtime;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class CollectionEventReceiptStore : ICollectionEventReceiptStore
{
    private readonly RuntimeDbFactory _factory;

    public CollectionEventReceiptStore(RuntimeDbFactory factory)
    {
        _factory = factory;
    }

    public async Task<CollectionEventReceiveResult> TryReceiveAsync(
        CollectionEventReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (string.IsNullOrWhiteSpace(receipt.EventIdentity))
        {
            throw new ArgumentException("EventIdentity 不能为空", nameof(receipt));
        }

        // 1. 先跨月查找：同一设备事件跨月重复到达或重启恢复时，必须命中原月库记录，绝不新建第二条。
        var existingCrossMonth = await FindMatchingCrossMonthAsync(receipt, cancellationToken).ConfigureAwait(false);
        if (existingCrossMonth is not null)
        {
            await IncrementAttemptAsync(existingCrossMonth.MonthKey, existingCrossMonth.EventIdentity, cancellationToken)
                .ConfigureAwait(false);
            existingCrossMonth.Attempts++;
            return new CollectionEventReceiveResult(existingCrossMonth, IsDuplicate: true);
        }

        var nowUtc = DateTime.UtcNow;
        if (receipt.CreatedAtUtc == default) receipt.CreatedAtUtc = nowUtc;
        receipt.UpdatedAtUtc = nowUtc;
        if (string.IsNullOrWhiteSpace(receipt.MonthKey))
        {
            receipt.MonthKey = (receipt.TriggerTime == default ? DateTime.Now : receipt.TriggerTime)
                .ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);
        }

        await using var db = _factory.Open(receipt.MonthKey);
        db.CollectionEventReceipts.Add(receipt);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new CollectionEventReceiveResult(receipt, IsDuplicate: false);
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            var existing = await FindMatchingInDbAsync(db, receipt, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                existing.Attempts++;
                existing.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new CollectionEventReceiveResult(existing, IsDuplicate: true);
            }

            throw;
        }
    }

    public async Task<CollectionEventReceipt?> FindByEventIdentityAsync(
        string eventIdentity,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(eventIdentity))
        {
            return null;
        }

        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderByDescending(x => x))
        {
            if (!_factory.Exists(monthKey)) continue;
            await using var db = _factory.Open(monthKey);
            var hit = await db.CollectionEventReceipts.AsNoTracking()
                .FirstOrDefaultAsync(x => x.EventIdentity == eventIdentity, cancellationToken)
                .ConfigureAwait(false);
            if (hit is not null)
            {
                return hit;
            }
        }

        return null;
    }

    public async Task MarkEvaluatedAsync(
        string monthKey,
        string eventIdentity,
        string palletCode,
        string serialNo,
        short resultCode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(monthKey) || string.IsNullOrWhiteSpace(eventIdentity) || !_factory.Exists(monthKey))
            return;

        await using var db = _factory.Open(monthKey);
        var row = await db.CollectionEventReceipts
            .FirstOrDefaultAsync(x => x.EventIdentity == eventIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return;

        if (!string.IsNullOrWhiteSpace(palletCode)) row.PalletCode = palletCode;
        if (!string.IsNullOrWhiteSpace(serialNo)) row.SerialNo = serialNo;
        row.ResultCode = resultCode;
        if (row.ProcessingStatus < CollectionEventProcessingStatus.Evaluated)
        {
            row.ProcessingStatus = CollectionEventProcessingStatus.Evaluated;
        }
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkPersistedAsync(
        string monthKey,
        string eventIdentity,
        long? collectRecordId,
        long? palletSessionId,
        string serialNo,
        short resultCode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(monthKey) || string.IsNullOrWhiteSpace(eventIdentity) || !_factory.Exists(monthKey))
            return;

        await using var db = _factory.Open(monthKey);
        var row = await db.CollectionEventReceipts
            .FirstOrDefaultAsync(x => x.EventIdentity == eventIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return;

        if (collectRecordId is > 0) row.CollectRecordId = collectRecordId;
        if (palletSessionId is > 0) row.PalletSessionId = palletSessionId;
        if (!string.IsNullOrWhiteSpace(serialNo)) row.SerialNo = serialNo;
        row.ResultCode = resultCode;
        if (row.ProcessingStatus < CollectionEventProcessingStatus.Persisted)
        {
            row.ProcessingStatus = CollectionEventProcessingStatus.Persisted;
        }
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkWriteBackAsync(
        string monthKey,
        string eventIdentity,
        CollectionEventConfirmationStatus confirmationStatus,
        string? error = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(monthKey) || string.IsNullOrWhiteSpace(eventIdentity) || !_factory.Exists(monthKey))
            return;

        await using var db = _factory.Open(monthKey);
        var row = await db.CollectionEventReceipts
            .FirstOrDefaultAsync(x => x.EventIdentity == eventIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return;

        if (row.ProcessingStatus < CollectionEventProcessingStatus.WriteBack)
        {
            row.ProcessingStatus = CollectionEventProcessingStatus.WriteBack;
        }
        row.ConfirmationStatus = confirmationStatus;
        if (!string.IsNullOrWhiteSpace(error))
        {
            row.LastError = error;
        }
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkConfirmedAsync(
        string monthKey,
        string eventIdentity,
        DateTime confirmedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(monthKey) || string.IsNullOrWhiteSpace(eventIdentity) || !_factory.Exists(monthKey))
            return;

        await using var db = _factory.Open(monthKey);
        var row = await db.CollectionEventReceipts
            .FirstOrDefaultAsync(x => x.EventIdentity == eventIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (row is null) return;

        row.ProcessingStatus = CollectionEventProcessingStatus.Confirmed;
        row.ConfirmationStatus = CollectionEventConfirmationStatus.Confirmed;
        row.ConfirmedAtUtc = confirmedAtUtc.Kind == DateTimeKind.Utc ? confirmedAtUtc : confirmedAtUtc.ToUniversalTime();
        row.LastError = null;
        row.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CollectionEventReceipt>> ListRecentAsync(
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(take, 1, 200);
        var items = new List<CollectionEventReceipt>();
        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderByDescending(x => x))
        {
            if (!_factory.Exists(monthKey)) continue;
            await using var db = _factory.Open(monthKey);
            var batch = await db.CollectionEventReceipts.AsNoTracking()
                .OrderByDescending(x => x.UpdatedAtUtc)
                .ThenByDescending(x => x.Id)
                .Take(limit)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            items.AddRange(batch);
            if (items.Count >= limit)
            {
                break;
            }
        }

        return items
            .OrderByDescending(x => x.UpdatedAtUtc)
            .ThenByDescending(x => x.Id)
            .Take(limit)
            .ToList();
    }

    public async Task<IReadOnlyList<CollectionEventReceipt>> ListRecoverableAsync(
        CancellationToken cancellationToken = default)
    {
        var items = new List<CollectionEventReceipt>();
        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderByDescending(x => x))
        {
            if (!_factory.Exists(monthKey)) continue;
            await using var db = _factory.Open(monthKey);
            var batch = await db.CollectionEventReceipts.AsNoTracking()
                .Where(x => x.ProcessingStatus != CollectionEventProcessingStatus.Confirmed)
                .OrderBy(x => x.CreatedAtUtc)
                .ThenBy(x => x.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            items.AddRange(batch);
        }

        return items
            .OrderBy(x => x.CreatedAtUtc)
            .ThenBy(x => x.Id)
            .ToList();
    }

    private async Task<CollectionEventReceipt?> FindMatchingCrossMonthAsync(
        CollectionEventReceipt target,
        CancellationToken cancellationToken)
    {
        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderByDescending(x => x))
        {
            if (!_factory.Exists(monthKey)) continue;
            await using var db = _factory.Open(monthKey);
            var match = await FindMatchingInDbAsync(db, target, cancellationToken).ConfigureAwait(false);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static async Task<CollectionEventReceipt?> FindMatchingInDbAsync(
        RuntimeDbContext db,
        CollectionEventReceipt target,
        CancellationToken cancellationToken)
    {
        var byIdentity = await db.CollectionEventReceipts.AsNoTracking()
            .FirstOrDefaultAsync(x => x.EventIdentity == target.EventIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (byIdentity is not null)
        {
            return byIdentity;
        }

        if (target.DeviceEventId is { } deviceEventId)
        {
            var query = db.CollectionEventReceipts.AsNoTracking()
                .Where(x => x.StationId == target.StationId && x.DeviceEventId == deviceEventId);
            query = target.DeviceBatch is not null
                ? query.Where(x =>
                    x.SiteId == target.SiteId
                    && x.DeviceId == target.DeviceId
                    && x.DeviceBatch == target.DeviceBatch)
                : query.Where(x => x.DeviceBatch == null);
            return await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task IncrementAttemptAsync(string monthKey, string eventIdentity, CancellationToken cancellationToken)
    {
        if (!_factory.Exists(monthKey)) return;
        await using var db = _factory.Open(monthKey);
        var row = await db.CollectionEventReceipts
            .FirstOrDefaultAsync(x => x.EventIdentity == eventIdentity, cancellationToken)
            .ConfigureAwait(false);
        if (row is not null)
        {
            row.Attempts++;
            row.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException ex)
        => ex.InnerException is SqliteException sqlite && sqlite.SqliteErrorCode == 19;
}
