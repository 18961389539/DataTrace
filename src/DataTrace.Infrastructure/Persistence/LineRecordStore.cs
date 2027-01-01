using DataTrace.Application.Runtime;
using DataTrace.Domain;
using DataTrace.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class LineRecordStore(IDbContextFactory<ConfigDbContext> factory) : ILineRecordStore
{
    public async Task ObserveParameterAsync(
        int stationId,
        string stationCode,
        int tagId,
        string tagName,
        string address,
        string value,
        DateTime observedAt,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var current = await db.PlcParameterCurrents
            .FirstOrDefaultAsync(x => x.TagId == tagId, cancellationToken)
            .ConfigureAwait(false);

        if (current is null)
        {
            db.PlcParameterCurrents.Add(new PlcParameterCurrent
            {
                TagId = tagId,
                StationId = stationId,
                Value = value,
                ObservedAt = observedAt
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (PlcParameterWatch.ValuesEqual(current.Value, value))
        {
            current.ObservedAt = observedAt;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var oldValue = current.Value;
        current.Value = value;
        current.ObservedAt = observedAt;
        current.StationId = stationId;
        db.PlcParameterChanges.Add(new PlcParameterChange
        {
            StationId = stationId,
            StationCode = stationCode,
            TagId = tagId,
            TagName = tagName,
            Address = address,
            ChangedAt = observedAt,
            OldValue = oldValue,
            NewValue = value,
            Summary = $"{tagName} {oldValue}->{value}"
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PlcParameterChange>> ListParameterChangesAsync(
        int take = 200,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.PlcParameterChanges.AsNoTracking()
            .OrderByDescending(x => x.ChangedAt)
            .ThenByDescending(x => x.Id)
            .Take(Math.Clamp(take, 1, 1000))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ObserveDeviceStateAsync(
        int stationId,
        string stationCode,
        bool alarming,
        string reason,
        DateTime observedAt,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var open = await db.StationAlarmEpisodes
            .Where(x => x.StationId == stationId && x.RecoveredAt == null)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (alarming)
        {
            if (open is null)
            {
                db.StationAlarmEpisodes.Add(new StationAlarmEpisode
                {
                    StationId = stationId,
                    StationCode = stationCode,
                    AlarmAt = observedAt,
                    Reason = string.IsNullOrWhiteSpace(reason) ? "设备报警" : reason.Trim()
                });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (open is null)
        {
            return;
        }

        open.RecoveredAt = observedAt;
        open.DurationMs = (int)Math.Max(0, (observedAt - open.AlarmAt).TotalMilliseconds);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StationAlarmEpisode>> ListAlarmEpisodesAsync(
        int take = 200,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.StationAlarmEpisodes.AsNoTracking()
            .OrderByDescending(x => x.AlarmAt)
            .ThenByDescending(x => x.Id)
            .Take(Math.Clamp(take, 1, 1000))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RecordNgHitsAsync(
        int stationId,
        string stationCode,
        IReadOnlyList<StationNgStatistics.NgHit> hits,
        DateTime occurredAt,
        string? palletCode,
        string? serialNo,
        CancellationToken cancellationToken = default)
    {
        if (hits.Count == 0)
        {
            return;
        }

        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var photo = false;
        foreach (var hit in hits)
        {
            db.StationNgEvents.Add(new StationNgEvent
            {
                StationId = stationId,
                StationCode = stationCode,
                Category = hit.Category,
                OccurredAt = occurredAt,
                Detail = hit.Detail,
                PalletCode = palletCode,
                SerialNo = serialNo
            });

            var counter = await db.StationNgCounters
                .FirstOrDefaultAsync(
                    x => x.StationId == stationId && x.Category == hit.Category,
                    cancellationToken)
                .ConfigureAwait(false);
            if (counter is null)
            {
                db.StationNgCounters.Add(new StationNgCounter
                {
                    StationId = stationId,
                    StationCode = stationCode,
                    Category = hit.Category,
                    Count = 1,
                    LastOccurredAt = occurredAt
                });
            }
            else
            {
                counter.Count++;
                counter.LastOccurredAt = occurredAt;
                counter.StationCode = stationCode;
            }

            photo = true;
        }

        if (photo)
        {
            db.StationNgEvents.Add(new StationNgEvent
            {
                StationId = stationId,
                StationCode = stationCode,
                Category = StationNgStatistics.PhotoNgTimeCategory,
                OccurredAt = occurredAt,
                Detail = occurredAt.ToString("yyyy-MM-dd HH:mm:ss"),
                PalletCode = palletCode,
                SerialNo = serialNo
            });
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StationNgCounter>> ListNgCountersAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.StationNgCounters.AsNoTracking()
            .OrderBy(x => x.StationCode)
            .ThenBy(x => x.Category)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StationNgEvent>> ListNgEventsAsync(
        int take = 200,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.StationNgEvents.AsNoTracking()
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .Take(Math.Clamp(take, 1, 1000))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
