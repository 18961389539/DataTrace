using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;
using DataTrace.Domain.Operations;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed partial class MesOutboxQueue : IMesOutboxQueue
{
    public async Task EnqueueIfMissingAsync(MesOutboxMessage message, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        // 背压闸门：超过上限后暂停接收新的出站意图，避免库表无界增长。
        // 已存在的 EventId 仍然幂等跳过，不会因为暂停而重复插入。
        var openCount = await db.MesOutbox
            .CountAsync(x => OpenStatuses.Contains(x.Status), cancellationToken)
            .ConfigureAwait(false);
        Capacity.ReportDepth(openCount);
        var stationKey = string.IsNullOrWhiteSpace(message.StationCode) ? "unknown" : message.StationCode;
        if (openCount >= SystemDefaults.MesOutboxQueueCapacity || !Capacity.TryAdmit())
        {
            Capacity.ReportStationRejected(stationKey, stationKey, message.CreatedAt, message.SerialNo,
                $"MES Outbox 未完成已达 {openCount} 条（上限 {SystemDefaults.MesOutboxQueueCapacity}），暂停接收新的出站意图");
            throw new InvalidOperationException(
                $"MES Outbox 已满（{openCount}/{SystemDefaults.MesOutboxQueueCapacity}），暂停接收新的出站意图：{message.SerialNo}");
        }

        var idempotencyKey = string.IsNullOrWhiteSpace(message.IdempotencyKey)
            ? message.EventId
            : message.IdempotencyKey;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "MesOutbox" (
                "EventId", "IdempotencyKey", "MonthKey", "PalletSessionId", "SerialNo", "PalletCode",
                "StationCode", "MessageType", "CreatedAt", "FirstAttemptAt", "LastAttemptAt", "NextAttemptAt",
                "AttemptCount", "Status", "FailureKind", "PayloadJson", "LastError",
                "LastResponseStatusCode", "LastResponseSummary", "DeadLetteredAt", "ResolvedBy", "ResolvedAt", "ResolveReason",
                "TargetConfigVersion", "MessageSchemaVersion", "InterfaceVersion", "TargetEndpoint",
                "InterfaceConfigSnapshotJson",
                "CustomerReceiptNo", "BusinessCode", "AcceptedAt", "FinalizedAt")
            VALUES (
                {message.EventId}, {idempotencyKey}, {message.MonthKey}, {message.PalletSessionId}, {message.SerialNo},
                {message.PalletCode}, {message.StationCode}, {message.MessageType}, {message.CreatedAt},
                NULL, NULL, NULL, 0, {(int)MesOutboxStatus.Pending}, {(int)MesOutboxFailureKind.None},
                {message.PayloadJson}, NULL, NULL, NULL, NULL, NULL, NULL, NULL,
                {message.TargetConfigVersion},
                {message.MessageSchemaVersion ?? MesContractVersions.DataSchemaVersion},
                {message.InterfaceVersion ?? MesContractVersions.InterfaceVersion},
                {message.TargetEndpoint},
                {message.InterfaceConfigSnapshotJson},
                NULL, NULL, NULL, NULL)
            ON CONFLICT DO NOTHING
            """, cancellationToken).ConfigureAwait(false);

        Capacity.OnStationEnqueued(stationKey, stationKey, message.CreatedAt, message.SerialNo, 1);
        Capacity.ReportDepth(openCount + 1);
    }

    /// <summary>刷新深度、按工站积压分布与最老任务信息（投递循环 / 诊断页按节拍调用）。</summary>
    public async Task RefreshCapacityAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var open = await db.MesOutbox
            .Where(x => OpenStatuses.Contains(x.Status))
            .Select(x => new { x.CreatedAt, x.SerialNo, x.StationCode })
            .OrderBy(x => x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var byStation = await db.MesOutbox
            .Where(x => OpenStatuses.Contains(x.Status))
            .GroupBy(x => x.StationCode)
            .Select(g => new
            {
                StationCode = g.Key,
                Count = g.Count(),
                OldestAt = g.Min(x => x.CreatedAt)
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var count = byStation.Sum(x => x.Count);
        Capacity.ReportDepth(count);
        foreach (var st in byStation)
        {
            var stKey = string.IsNullOrWhiteSpace(st.StationCode) ? "unknown" : st.StationCode;
            Capacity.ReportStationDepth(stKey, stKey, st.Count, st.OldestAt);
        }
        if (open is not null)
        {
            Capacity.OnEnqueued(open.CreatedAt, open.SerialNo);
            if (count >= SystemDefaults.MesOutboxQueueCapacity)
            {
                Capacity.SetBacklogReason(
                    $"MES Outbox 未完成已达 {count} 条（上限 {SystemDefaults.MesOutboxQueueCapacity}），MES 不可达或持续失败");
            }
        }
        else
        {
            Capacity.ResetOldestIfIdle();
        }
    }

    public async Task<IReadOnlyList<MesOutboxPending>> TakePendingAsync(int take, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.Now;
        var candidates = await db.MesOutbox.AsNoTracking()
            .Where(x => (x.Status == MesOutboxStatus.Pending || x.Status == MesOutboxStatus.RetryWaiting)
                && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .Take(Math.Max(take * 3, take))
            .Select(x => new MesOutboxPending
            {
                Id = x.Id,
                EventId = x.EventId,
                IdempotencyKey = x.IdempotencyKey,
                SerialNo = x.SerialNo,
                MonthKey = x.MonthKey,
                PalletCode = x.PalletCode,
                PalletSessionId = x.PalletSessionId,
                PayloadJson = x.PayloadJson,
                AttemptCount = x.AttemptCount,
                CreatedAt = x.CreatedAt,
                FirstAttemptAt = x.FirstAttemptAt,
                LastAttemptAt = x.LastAttemptAt,
                TargetConfigVersion = x.TargetConfigVersion,
                MessageSchemaVersion = x.MessageSchemaVersion,
                InterfaceVersion = x.InterfaceVersion,
                TargetEndpoint = x.TargetEndpoint,
                InterfaceConfigSnapshotJson = x.InterfaceConfigSnapshotJson,
                CustomerReceiptNo = x.CustomerReceiptNo,
                BusinessCode = x.BusinessCode,
                AcceptedAt = x.AcceptedAt
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return candidates;
        }

        // 业务顺序保证：同一产品（SerialNo）发往同一目标接口的未完成消息，必须按入队先后顺序投递。
        var serials = candidates.Select(c => c.SerialNo).Distinct(StringComparer.Ordinal).ToList();
        var blockers = await db.MesOutbox.AsNoTracking()
            .Where(x => serials.Contains(x.SerialNo)
                        && (x.Status == MesOutboxStatus.Pending
                            || x.Status == MesOutboxStatus.Sending
                            || x.Status == MesOutboxStatus.RetryWaiting))
            .Select(x => new { x.Id, x.SerialNo, x.TargetEndpoint, x.CreatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var eligible = new List<MesOutboxPending>(Math.Min(take, candidates.Count));
        foreach (var item in candidates)
        {
            var snap = MesInterfaceConfigSnapshot.TryParse(item.InterfaceConfigSnapshotJson);
            var enforceOrder = snap?.EnforceBusinessOrder ?? true;
            if (enforceOrder)
            {
                var blocked = blockers.Any(b =>
                    b.Id != item.Id
                    && string.Equals(b.SerialNo, item.SerialNo, StringComparison.Ordinal)
                    && string.Equals(b.TargetEndpoint ?? "", item.TargetEndpoint ?? "", StringComparison.OrdinalIgnoreCase)
                    && (b.CreatedAt < item.CreatedAt || (b.CreatedAt == item.CreatedAt && b.Id < item.Id)));
                if (blocked)
                {
                    continue;
                }
            }

            eligible.Add(item);
            if (eligible.Count >= take)
            {
                break;
            }
        }

        return eligible;
    }

    public async Task<IReadOnlyList<MesOutboxOpsRecord>> GetDeadLettersAsync(
        int skip = 0,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MesOutbox.AsNoTracking()
            .Where(x => x.Status == MesOutboxStatus.DeadLetter)
            .OrderByDescending(x => x.DeadLetteredAt ?? x.LastAttemptAt ?? x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Skip(Math.Max(0, skip))
            .Take(Math.Clamp(take, 1, 200))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(x => MesOutboxOperations.Normalize(new MesOutboxOpsRecord(
            x.Id,
            x.EventId,
            x.IdempotencyKey,
            x.MessageType,
            x.StationCode,
            x.SerialNo,
            x.PalletCode,
            x.MonthKey,
            x.Status,
            x.FailureKind,
            x.AttemptCount,
            x.CreatedAt,
            x.LastAttemptAt,
            x.NextAttemptAt,
            x.PayloadJson,
            x.LastResponseStatusCode,
            x.LastResponseSummary,
            x.LastError))).ToList();
    }

    public async Task<MesReplayPreview?> GetReplayPreviewAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.MesOutbox.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var snapshot = MesInterfaceConfigSnapshot.TryParse(row.InterfaceConfigSnapshotJson);
        var endpoint = snapshot?.Endpoint ?? row.TargetEndpoint;
        var version = snapshot?.InterfaceVersion ?? row.InterfaceVersion ?? MesContractVersions.InterfaceVersion;
        var idempotencyKey = string.IsNullOrWhiteSpace(row.IdempotencyKey) ? row.EventId : row.IdempotencyKey;
        var hasHmac = !string.IsNullOrWhiteSpace(snapshot?.HmacSecret);
        var payloadPreview = row.PayloadJson.Length <= 240 ? row.PayloadJson : $"{row.PayloadJson[..240]}…";
        var requestSummary =
            $"POST {endpoint ?? "（未配置地址）"} | Version={version} | Idempotency-Key={idempotencyKey ?? "—"} | " +
            $"HMAC={(hasHmac ? "已启用" : "未启用")} | Payload={payloadPreview}";

        return new MesReplayPreview(
            row.Id,
            row.EventId,
            idempotencyKey,
            row.SerialNo,
            row.PalletCode,
            row.MessageType,
            version,
            endpoint,
            row.Status,
            row.AttemptCount,
            row.CreatedAt,
            row.LastAttemptAt,
            row.NextAttemptAt,
            row.LastError,
            row.LastResponseStatusCode,
            row.LastResponseSummary,
            requestSummary,
            row.PayloadJson,
            hasHmac);
    }

    public async Task<IReadOnlyList<MesInterfaceMetrics>> GetInterfaceMetricsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MesOutbox.AsNoTracking()
            .Select(x => new
            {
                Endpoint = x.TargetEndpoint ?? "default",
                InterfaceVersion = x.InterfaceVersion ?? MesContractVersions.InterfaceVersion,
                x.Status
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .GroupBy(x => (Endpoint: string.IsNullOrWhiteSpace(x.Endpoint) ? "default" : x.Endpoint.Trim(),
                          Version: string.IsNullOrWhiteSpace(x.InterfaceVersion) ? MesContractVersions.InterfaceVersion : x.InterfaceVersion.Trim()))
            .Select(g =>
            {
                var total = g.Count();
                var succeeded = g.Count(x => x.Status is MesOutboxStatus.Sent or MesOutboxStatus.Booked);
                var deadLetter = g.Count(x => x.Status == MesOutboxStatus.DeadLetter);
                var failed = g.Count(x => x.Status is MesOutboxStatus.RetryWaiting or MesOutboxStatus.DeadLetter or MesOutboxStatus.BusinessRejected);
                var rate = total == 0 ? 1.0 : (double)succeeded / total;
                var (avgMs, p95Ms) = _metrics?.GetLatency(g.Key.Endpoint, g.Key.Version) ?? (0, 0);
                return new MesInterfaceMetrics(
                    $"{g.Key.Endpoint} ({g.Key.Version})",
                    g.Key.Endpoint,
                    g.Key.Version,
                    total,
                    succeeded,
                    failed,
                    deadLetter,
                    rate,
                    avgMs,
                    p95Ms);
            })
            .OrderByDescending(x => x.TotalCount)
            .ToList();
    }

    public async Task<IReadOnlyList<MesOutboxPending>> TakeAcceptedAsync(int take, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.MesOutbox.AsNoTracking()
            .Where(x => x.Status == MesOutboxStatus.Accepted)
            .OrderBy(x => x.AcceptedAt ?? x.CreatedAt)
            .Take(take)
            .Select(x => new MesOutboxPending
            {
                Id = x.Id,
                EventId = x.EventId,
                IdempotencyKey = x.IdempotencyKey,
                SerialNo = x.SerialNo,
                MonthKey = x.MonthKey,
                PalletCode = x.PalletCode,
                PalletSessionId = x.PalletSessionId,
                PayloadJson = x.PayloadJson,
                AttemptCount = x.AttemptCount,
                CreatedAt = x.CreatedAt,
                FirstAttemptAt = x.FirstAttemptAt,
                LastAttemptAt = x.LastAttemptAt,
                TargetConfigVersion = x.TargetConfigVersion,
                MessageSchemaVersion = x.MessageSchemaVersion,
                InterfaceVersion = x.InterfaceVersion,
                TargetEndpoint = x.TargetEndpoint,
                InterfaceConfigSnapshotJson = x.InterfaceConfigSnapshotJson,
                CustomerReceiptNo = x.CustomerReceiptNo,
                BusinessCode = x.BusinessCode,
                AcceptedAt = x.AcceptedAt
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
