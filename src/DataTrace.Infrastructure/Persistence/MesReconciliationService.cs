using DataTrace.Application.Configuration;
using DataTrace.Application.Mes;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// MES 按工单与班次对账：把月库已完工托盘（本地产出）与配置库出站记录逐件核对，
/// 输出六项汇总与差异明细；差异明细带月库记录 ID，可直接打开产品明细。
/// </summary>
public sealed class MesReconciliationService : IMesReconciliationService
{
    private readonly RuntimeDbFactory _runtimeFactory;
    private readonly IDbContextFactory<ConfigDbContext> _configFactory;
    private readonly IConfigRepository _config;

    public MesReconciliationService(
        RuntimeDbFactory runtimeFactory,
        IDbContextFactory<ConfigDbContext> configFactory,
        IConfigRepository config)
    {
        _runtimeFactory = runtimeFactory;
        _configFactory = configFactory;
        _config = config;
    }

    public async Task<MesReconciliationReport> BuildAsync(MesReconciliationFilter? filter = null, CancellationToken cancellationToken = default)
    {
        filter ??= new MesReconciliationFilter();
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var settings = snapshot.Settings;
        var zone = BusinessTimeZone.Resolve(settings.BusinessTimeZoneId);

        List<MesOutboxItem> outboxRows;
        await using (var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            outboxRows = await configDb.MesOutbox.AsNoTracking()
                .OrderByDescending(x => x.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var outboxBySession = new Dictionary<(string MonthKey, long SessionId), MesOutboxItem>();
        foreach (var row in outboxRows)
        {
            var key = (row.MonthKey, row.PalletSessionId);
            outboxBySession.TryAdd(key, row);
        }

        var buckets = new Dictionary<(string WorkOrder, string Shift), Bucket>();
        var differences = new List<MesReconciliationDifference>();

        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            await using var db = _runtimeFactory.Open(monthKey);
            var sessions = await db.PalletSessions.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            if (sessions.Count == 0)
            {
                continue;
            }

            var sessionIds = sessions.Select(x => x.Id).ToList();
            var records = await db.CollectRecords.AsNoTracking()
                .Where(x => sessionIds.Contains(x.PalletSessionId))
                .Select(x => new { x.Id, x.PalletSessionId, x.TriggerTime })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var recordBySession = records
                .GroupBy(x => x.PalletSessionId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.TriggerTime).ThenByDescending(x => x.Id).First().Id);

            foreach (var session in sessions)
            {
                if (session.Status != SessionStatus.Closed)
                {
                    continue;
                }

                var occurredAt = session.EndTime ?? session.StartTime;
                if (filter.From is { } from && occurredAt < from)
                {
                    continue;
                }

                if (filter.To is { } to && occurredAt > to)
                {
                    continue;
                }

                var workOrder = string.IsNullOrWhiteSpace(session.WorkOrderCodeSnapshot)
                    ? "未绑定工单"
                    : session.WorkOrderCodeSnapshot!.Trim();
                if (!string.IsNullOrWhiteSpace(filter.WorkOrderCode)
                    && !string.Equals(workOrder, filter.WorkOrderCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var shift = ResolveShift(zone, settings.ShiftStartHour, settings.ShiftLengthHours, session);
                if (!string.IsNullOrWhiteSpace(filter.ShiftCode)
                    && !string.Equals(shift, filter.ShiftCode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var bucketKey = (workOrder, shift);
                if (!buckets.TryGetValue(bucketKey, out var bucket))
                {
                    bucket = new Bucket();
                    buckets[bucketKey] = bucket;
                }

                bucket.LocalOutput++;
                bucket.ShouldUpload++;
                outboxBySession.TryGetValue((monthKey, session.Id), out var outbox);
                var recordId = recordBySession.TryGetValue(session.Id, out var rid) ? rid : (long?)null;

                if (outbox is null)
                {
                    bucket.PendingConfirm++;
                    differences.Add(new MesReconciliationDifference(
                        MesReconciliationDifferenceKind.LocalWithoutOutbox,
                        workOrder,
                        shift,
                        monthKey,
                        session.Id,
                        recordId,
                        session.SerialNo,
                        session.PalletCode,
                        null,
                        "本地产出但尚未生成 MES 出站记录",
                        occurredAt));
                    continue;
                }

                switch (outbox.Status)
                {
                    case MesOutboxStatus.Sent:
                    case MesOutboxStatus.Booked:
                        bucket.Booked++;
                        break;
                    case MesOutboxStatus.BusinessRejected:
                        bucket.Rejected++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.BusinessRejected, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.LastError ?? "MES 业务拒收", occurredAt));
                        break;
                    case MesOutboxStatus.DeadLetter:
                        bucket.DeadLetter++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.DeadLetter, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.LastError ?? "超过重试上限进入死信", occurredAt));
                        break;
                    case MesOutboxStatus.Accepted:
                        bucket.PendingConfirm++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.AcceptedPending, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.LastError ?? "客户已受理，等待回查或回调", occurredAt));
                        break;
                    case MesOutboxStatus.ManualReview:
                        bucket.PendingConfirm++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.ManualReview, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.LastError ?? "待人工核对", occurredAt));
                        break;
                    case MesOutboxStatus.ManuallyResolved:
                        bucket.PendingConfirm++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.ManuallyResolved, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.ResolveReason ?? "人工已处理/作废", occurredAt));
                        break;
                    case MesOutboxStatus.RetryWaiting:
                        bucket.PendingConfirm++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.RetryWaiting, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.LastError ?? "等待重试", occurredAt));
                        break;
                    default:
                        bucket.PendingConfirm++;
                        differences.Add(ToDifference(
                            MesReconciliationDifferenceKind.PendingUpload, outbox, workOrder, shift, monthKey, session, recordId,
                            outbox.LastError ?? "待上传", occurredAt));
                        break;
                }
            }
        }

        var summary = buckets
            .Select(pair => new MesReconciliationSummaryRow(
                pair.Key.WorkOrder,
                pair.Key.Shift,
                pair.Value.LocalOutput,
                pair.Value.ShouldUpload,
                pair.Value.Booked,
                pair.Value.PendingConfirm,
                pair.Value.Rejected,
                pair.Value.DeadLetter))
            .OrderBy(x => x.WorkOrderCode, StringComparer.Ordinal)
            .ThenBy(x => x.ShiftCode, StringComparer.Ordinal)
            .ToList();

        return new MesReconciliationReport
        {
            GeneratedAt = DateTime.Now,
            Summary = summary,
            Differences = differences.OrderBy(x => x.OccurredAt).ThenBy(x => x.SerialNo).ToList()
        };
    }

    private static string ResolveShift(BusinessTimeZone zone, int startHour, int lengthHours, PalletSession session)
    {
        try
        {
            DateTimeOffset instant;
            if (session.EndTimeUtc is { } endUtc)
            {
                instant = new DateTimeOffset(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc));
            }
            else if (session.EndTime is { } end)
            {
                instant = zone.ToInstant(end);
            }
            else if (session.StartTime != default)
            {
                instant = zone.ToInstant(session.StartTime);
            }
            else
            {
                return string.IsNullOrWhiteSpace(session.ShiftCode) ? "未知班次" : session.ShiftCode;
            }

            var shift = zone.CompletionShiftFor(instant, startHour, lengthHours);
            return string.IsNullOrWhiteSpace(shift)
                ? (string.IsNullOrWhiteSpace(session.ShiftCode) ? "未知班次" : session.ShiftCode)
                : shift;
        }
        catch
        {
            return string.IsNullOrWhiteSpace(session.ShiftCode) ? "未知班次" : session.ShiftCode;
        }
    }

    private static MesReconciliationDifference ToDifference(
        MesReconciliationDifferenceKind kind,
        MesOutboxItem outbox,
        string workOrder,
        string shift,
        string monthKey,
        PalletSession session,
        long? recordId,
        string reason,
        DateTime occurredAt)
        => new(
            kind,
            workOrder,
            shift,
            monthKey,
            session.Id,
            recordId,
            session.SerialNo,
            session.PalletCode,
            outbox.Status,
            reason,
            occurredAt,
            outbox.Id,
            outbox.CustomerReceiptNo,
            outbox.BusinessCode,
            outbox.LastError,
            outbox.ResolvedBy,
            outbox.ResolveReason,
            outbox.NextAttemptAt,
            outbox.LastResponseStatusCode,
            outbox.LastResponseSummary,
            outbox.InterfaceVersion,
            outbox.TargetEndpoint,
            outbox.AttemptCount);

    private sealed class Bucket
    {
        public int LocalOutput;
        public int ShouldUpload;
        public int Booked;
        public int PendingConfirm;
        public int Rejected;
        public int DeadLetter;
    }
}
