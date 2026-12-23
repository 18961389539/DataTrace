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
        if (openCount >= SystemDefaults.MesOutboxQueueCapacity || !Capacity.TryAdmit())
        {
            Capacity.ReportRejected(message.CreatedAt, message.SerialNo);
            Capacity.SetBacklogReason(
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

        Capacity.OnEnqueued(message.CreatedAt, message.SerialNo);
        Capacity.ReportDepth(openCount + 1);
    }

    /// <summary>刷新深度与最老任务信息（投递循环 / 诊断页按节拍调用）。</summary>
    public async Task RefreshCapacityAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var open = await db.MesOutbox
            .Where(x => OpenStatuses.Contains(x.Status))
            .Select(x => new { x.CreatedAt, x.SerialNo })
            .OrderBy(x => x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var count = await db.MesOutbox
            .CountAsync(x => OpenStatuses.Contains(x.Status), cancellationToken)
            .ConfigureAwait(false);
        Capacity.ReportDepth(count);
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
        return await db.MesOutbox.AsNoTracking()
            .Where(x => (x.Status == MesOutboxStatus.Pending || x.Status == MesOutboxStatus.RetryWaiting)
                && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
            .OrderBy(x => x.CreatedAt)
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
