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

public sealed class MesOutboxQueue : IMesOutboxQueue
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly IDataMaintenanceBarrier? _maintenance;
    private readonly IDomainEventPublisher? _domainEvents;

    public MesOutboxQueue(
        IDbContextFactory<ConfigDbContext> factory,
        IDataMaintenanceBarrier? maintenance = null,
        IDomainEventPublisher? domainEvents = null)
    {
        _factory = factory;
        _maintenance = maintenance;
        _domainEvents = domainEvents;
        // 容量守卫（改进项 5）：Outbox 是库表队列，条数不设上限就等于把故障期的出站意图
        // 全部堆进配置库 —— MES 停一天、恢复前那一刻正是最需要保护库的时候。
        Capacity = new QueueCapacityGuard(
            QueueCapacityKeys.MesOutbox,
            "MES Outbox",
            SystemDefaults.MesOutboxQueueCapacity);
    }

    /// <summary>MES Outbox 容量守卫：深度按未完成条数（Pending + Sending + RetryWaiting）。</summary>
    public QueueCapacityGuard Capacity { get; }

    private static readonly MesOutboxStatus[] OpenStatuses =
    [
        MesOutboxStatus.Pending,
        MesOutboxStatus.Sending,
        MesOutboxStatus.RetryWaiting,
        MesOutboxStatus.Accepted,
        MesOutboxStatus.ManualReview
    ];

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
                CustomerReceiptNo = x.CustomerReceiptNo,
                BusinessCode = x.BusinessCode,
                AcceptedAt = x.AcceptedAt
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task MarkSendingAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return;
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MesOutbox
            .Where(x => ids.Contains(x.Id)
                && (x.Status == MesOutboxStatus.Pending || x.Status == MesOutboxStatus.RetryWaiting))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var row in rows)
        {
            var transition = MesOutboxTransitions.Transition(
                row.Status,
                MesOutboxTransitions.TriggerBeginSend,
                TransitionContext("mes-outbox", "开始发送"),
                row.EventId ?? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            row.Status = transition.To;
            AppendTransitionAudit(db, transition, row);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAttemptsAsync(IReadOnlyList<MesOutboxAttempt> attempts, CancellationToken cancellationToken = default)
    {
        if (attempts.Count == 0)
        {
            return;
        }

        await using var lease = _maintenance is null ? null : await _maintenance.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var ids = attempts.Select(x => x.Id).ToList();
        var rows = await db.MesOutbox
            .Where(x => ids.Contains(x.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var byId = rows.ToDictionary(x => x.Id);
        var failures = new List<MesDeliveryFailedEvent>();
        foreach (var attempt in attempts)
        {
            if (!byId.TryGetValue(attempt.Id, out var row))
            {
                continue;
            }

            if (!attempt.IsStatusCheck)
            {
                row.AttemptCount = attempt.AttemptCount;
                row.LastAttemptAt = attempt.AttemptedAt;
                if (row.FirstAttemptAt is null)
                {
                    row.FirstAttemptAt = attempt.AttemptedAt;
                }
            }

            row.NextAttemptAt = attempt.NextAttemptAt;
            row.LastResponseStatusCode = attempt.ResponseStatusCode;
            row.LastResponseSummary = Truncate(attempt.ResponseSummary);
            if (!string.IsNullOrWhiteSpace(attempt.CustomerReceiptNo))
            {
                row.CustomerReceiptNo = attempt.CustomerReceiptNo;
            }

            if (!string.IsNullOrWhiteSpace(attempt.BusinessCode))
            {
                row.BusinessCode = attempt.BusinessCode;
            }

            var outcome = attempt.Outcome == MesOutboxAttemptOutcome.Unspecified
                ? (attempt.Succeeded
                    ? MesOutboxAttemptOutcome.Delivered
                    : attempt.ShouldDeadLetter
                        ? MesOutboxAttemptOutcome.DeadLetter
                        : MesOutboxAttemptOutcome.Retryable)
                : attempt.Outcome;
            var evidence = $"attempt:{attempt.AttemptCount}";

            switch (outcome)
            {
                case MesOutboxAttemptOutcome.Delivered:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerDeliver, "MES 推送成功", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = null;
                    row.FailureKind = MesOutboxFailureKind.None;
                    row.DeadLetteredAt = null;
                    row.FinalizedAt = attempt.AttemptedAt;
                    break;
                }
                case MesOutboxAttemptOutcome.Booked:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerBook, "MES 业务入账成功", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = null;
                    row.FailureKind = MesOutboxFailureKind.None;
                    row.DeadLetteredAt = null;
                    row.FinalizedAt = attempt.AttemptedAt;
                    break;
                }
                case MesOutboxAttemptOutcome.Accepted:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerAccept, "MES 已受理，等待回查或回调", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = null;
                    row.FailureKind = MesOutboxFailureKind.None;
                    row.DeadLetteredAt = null;
                    row.AcceptedAt = attempt.AttemptedAt;
                    row.NextAttemptAt = null;
                    break;
                }
                case MesOutboxAttemptOutcome.BusinessRejected:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerReject, attempt.Error ?? "MES 业务拒收", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = attempt.Error ?? "MES 业务拒收";
                    row.FailureKind = attempt.FailureKind == MesOutboxFailureKind.None
                        ? MesOutboxFailureKind.Rejected
                        : attempt.FailureKind;
                    row.DeadLetteredAt = null;
                    row.FinalizedAt = attempt.AttemptedAt;
                    failures.Add(BuildFailureEvent(row, attempt, deadLettered: false));
                    break;
                }
                case MesOutboxAttemptOutcome.ManualReview:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerManualReview, attempt.Error ?? "MES 回执待人工核对", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = attempt.Error ?? "MES 回执待人工核对";
                    row.FailureKind = attempt.FailureKind == MesOutboxFailureKind.None
                        ? MesOutboxFailureKind.Unknown
                        : attempt.FailureKind;
                    row.DeadLetteredAt = null;
                    failures.Add(BuildFailureEvent(row, attempt, deadLettered: false));
                    break;
                }
                case MesOutboxAttemptOutcome.DeadLetter:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerDeadLetter, attempt.Error ?? "超过最大重试次数或最大存活时间", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = attempt.Error;
                    row.FailureKind = attempt.FailureKind;
                    row.DeadLetteredAt = attempt.AttemptedAt;
                    failures.Add(BuildFailureEvent(row, attempt, deadLettered: true));
                    break;
                }
                default:
                {
                    var transition = TransitionFromCurrent(
                        row, MesOutboxTransitions.TriggerFail, attempt.Error ?? "MES 推送失败", attempt.AttemptedAt, evidence);
                    row.Status = transition.To;
                    AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                    row.LastError = attempt.Error;
                    row.FailureKind = attempt.FailureKind;
                    failures.Add(BuildFailureEvent(row, attempt, deadLettered: false));
                    break;
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var failure in failures)
        {
            _domainEvents.TryPublish(failure);
        }
    }

    public async Task<bool> ResendAsync(long id, string actor, string reason, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            throw new InvalidOperationException("人工重发必须记录操作人。");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidOperationException("人工重发必须填写原因。");
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.MesOutbox.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        if (row.Status is not (MesOutboxStatus.DeadLetter
            or MesOutboxStatus.ManuallyResolved
            or MesOutboxStatus.BusinessRejected
            or MesOutboxStatus.ManualReview
            or MesOutboxStatus.RetryWaiting))
        {
            throw new InvalidOperationException($"当前状态 {row.Status} 不允许人工重发。");
        }

        var transition = MesOutboxTransitions.Transition(
            row.Status,
            MesOutboxTransitions.TriggerResend,
            TransitionContext(actor, reason),
            row.EventId ?? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        row.Status = transition.To;
        row.NextAttemptAt = null;
        row.DeadLetteredAt = null;
        row.AcceptedAt = null;
        row.FinalizedAt = null;
        row.ResolvedBy = actor;
        row.ResolvedAt = DateTime.Now;
        row.ResolveReason = reason;
        AppendTransitionAudit(db, transition, row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> VoidAsync(long id, string actor, string reason, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            throw new InvalidOperationException("人工作废必须记录操作人。");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidOperationException("人工作废必须填写原因。");
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.MesOutbox.FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        if (row.Status is not (MesOutboxStatus.DeadLetter
            or MesOutboxStatus.RetryWaiting
            or MesOutboxStatus.Pending
            or MesOutboxStatus.Accepted
            or MesOutboxStatus.BusinessRejected
            or MesOutboxStatus.ManualReview))
        {
            throw new InvalidOperationException($"当前状态 {row.Status} 不允许作废。");
        }

        var transition = MesOutboxTransitions.Transition(
            row.Status,
            MesOutboxTransitions.TriggerVoid,
            TransitionContext(actor, reason),
            row.EventId ?? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        row.Status = transition.To;
        row.ResolvedBy = actor;
        row.ResolvedAt = DateTime.Now;
        row.ResolveReason = reason;
        AppendTransitionAudit(db, transition, row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<int> EscalateOverdueAcceptedAsync(DateTime cutoff, CancellationToken cancellationToken = default)
    {
        await using var lease = _maintenance is null ? null : await _maintenance.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MesOutbox
            .Where(x => x.Status == MesOutboxStatus.Accepted && x.AcceptedAt != null && x.AcceptedAt < cutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var now = DateTime.Now;
        foreach (var row in rows)
        {
            var transition = TransitionFromCurrent(
                row,
                MesOutboxTransitions.TriggerManualReview,
                "MES 已受理超过回查/回调时限仍未回执，转人工核对",
                now,
                "accepted-overdue");
            row.Status = transition.To;
            AppendTransitionAudit(db, transition, row, now);
            row.LastError = "已受理逾期未回执/未回查";
            row.FailureKind = MesOutboxFailureKind.Timeout;
        }

        if (rows.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return rows.Count;
    }

    public async Task<bool> ApplyReceiptCallbackAsync(MesOutboxReceiptCallback callback, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (string.IsNullOrWhiteSpace(callback.IdempotencyKey) && string.IsNullOrWhiteSpace(callback.ReceiptNo))
        {
            return false;
        }

        MesOutboxItem? row;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var query = db.MesOutbox.AsNoTracking();
            row = await query
                .Where(x => (callback.IdempotencyKey != null && (x.IdempotencyKey == callback.IdempotencyKey || x.EventId == callback.IdempotencyKey))
                            || (callback.ReceiptNo != null && x.CustomerReceiptNo == callback.ReceiptNo))
                .OrderByDescending(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (row is null)
        {
            return false;
        }

        var now = DateTime.Now;
        // 客户回执匹配：原事件已有回执号时，回调回执号必须一致；不一致不能确认完成。
        if (!string.IsNullOrWhiteSpace(row.CustomerReceiptNo)
            && !string.IsNullOrWhiteSpace(callback.ReceiptNo)
            && !string.Equals(row.CustomerReceiptNo, callback.ReceiptNo, StringComparison.OrdinalIgnoreCase))
        {
            if (row.Status is MesOutboxStatus.Booked or MesOutboxStatus.Sent)
            {
                return false;
            }

            await SaveAttemptsAsync(
            [
                new MesOutboxAttempt
                {
                    Id = row.Id,
                    AttemptCount = row.AttemptCount,
                    AttemptedAt = now,
                    Succeeded = false,
                    Outcome = MesOutboxAttemptOutcome.ManualReview,
                    Error = $"回调回执号 {callback.ReceiptNo} 与原回执号 {row.CustomerReceiptNo} 不一致，待人工核对",
                    ResponseStatusCode = callback.StatusCode,
                    ResponseSummary = $"callback receipt mismatch: {callback.ReceiptNo}",
                    FailureKind = MesOutboxFailureKind.Unknown,
                    IsStatusCheck = true
                }
            ], cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (callback.Accepted)
        {
            if (row.Status == MesOutboxStatus.Accepted)
            {
                return true;
            }

            await SaveAttemptsAsync(
            [
                new MesOutboxAttempt
                {
                    Id = row.Id,
                    AttemptCount = row.AttemptCount,
                    AttemptedAt = now,
                    Succeeded = false,
                    Outcome = MesOutboxAttemptOutcome.Accepted,
                    CustomerReceiptNo = callback.ReceiptNo,
                    BusinessCode = callback.BusinessCode,
                    ResponseStatusCode = callback.StatusCode ?? 202,
                    ResponseSummary = callback.ErrorMessage ?? "callback accepted",
                    IsStatusCheck = true
                }
            ], cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (callback.Success == true)
        {
            if (row.Status is MesOutboxStatus.Booked or MesOutboxStatus.Sent)
            {
                return true;
            }

            await SaveAttemptsAsync(
            [
                new MesOutboxAttempt
                {
                    Id = row.Id,
                    AttemptCount = row.AttemptCount,
                    AttemptedAt = now,
                    Succeeded = true,
                    Outcome = MesOutboxAttemptOutcome.Booked,
                    CustomerReceiptNo = callback.ReceiptNo,
                    BusinessCode = callback.BusinessCode,
                    ResponseStatusCode = callback.StatusCode ?? 200,
                    ResponseSummary = callback.ErrorMessage ?? "callback booked",
                    IsStatusCheck = true
                }
            ], cancellationToken).ConfigureAwait(false);
            return true;
        }

        if (callback.Success == false)
        {
            if (callback.Retryable)
            {
                await SaveAttemptsAsync(
                [
                    new MesOutboxAttempt
                    {
                        Id = row.Id,
                        AttemptCount = row.AttemptCount,
                        AttemptedAt = now,
                        Succeeded = false,
                        Outcome = MesOutboxAttemptOutcome.Retryable,
                        Error = callback.ErrorMessage ?? "MES 回调可重试失败",
                        ResponseStatusCode = callback.StatusCode,
                        ResponseSummary = callback.ErrorMessage,
                        NextAttemptAt = now.AddSeconds(2),
                        FailureKind = MesOutboxFailureKind.Unknown,
                        IsStatusCheck = true
                    }
                ], cancellationToken).ConfigureAwait(false);
                return true;
            }

            await SaveAttemptsAsync(
            [
                new MesOutboxAttempt
                {
                    Id = row.Id,
                    AttemptCount = row.AttemptCount,
                    AttemptedAt = now,
                    Succeeded = false,
                    Outcome = MesOutboxAttemptOutcome.BusinessRejected,
                    CustomerReceiptNo = callback.ReceiptNo,
                    BusinessCode = callback.BusinessCode,
                    Error = callback.ErrorMessage ?? "MES 业务拒收",
                    ResponseStatusCode = callback.StatusCode,
                    ResponseSummary = callback.ErrorMessage,
                    FailureKind = MesOutboxFailureKind.Rejected,
                    IsStatusCheck = true
                }
            ], cancellationToken).ConfigureAwait(false);
            return true;
        }

        await SaveAttemptsAsync(
        [
            new MesOutboxAttempt
            {
                Id = row.Id,
                AttemptCount = row.AttemptCount,
                AttemptedAt = now,
                Succeeded = false,
                Outcome = MesOutboxAttemptOutcome.ManualReview,
                Error = callback.ErrorMessage ?? "MES 回调结构不明确，待人工核对",
                ResponseStatusCode = callback.StatusCode,
                ResponseSummary = callback.ErrorMessage,
                FailureKind = MesOutboxFailureKind.Unknown,
                IsStatusCheck = true
            }
        ], cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static MesDeliveryFailedEvent BuildFailureEvent(MesOutboxItem row, MesOutboxAttempt attempt, bool deadLettered)
        => new()
        {
            OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(attempt.AttemptedAt, DateTimeKind.Local)).ToUniversalTime(),
            Actor = "mes-outbox",
            OutboxId = row.Id,
            MesEventId = row.EventId,
            SerialNo = row.SerialNo,
            AttemptCount = attempt.AttemptCount,
            FailureKind = attempt.FailureKind,
            DeadLettered = deadLettered,
            Error = attempt.Error
        };

    private static StateTransitionRecord<MesOutboxStatus> TransitionFromCurrent(
        MesOutboxItem row,
        string trigger,
        string reason,
        DateTime occurredAt,
        string evidence)
    {
        // Sending 是在途中间态；从 Pending 直接记结果时先补一步 BeginSend，保证流转可审计。
        if (row.Status is MesOutboxStatus.Pending or MesOutboxStatus.RetryWaiting)
        {
            var begin = MesOutboxTransitions.Transition(
                row.Status,
                MesOutboxTransitions.TriggerBeginSend,
                TransitionContext("mes-outbox", "开始发送", occurredAt, evidence),
                row.EventId ?? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            row.Status = begin.To;
        }

        var transition = MesOutboxTransitions.Transition(
            row.Status,
            trigger,
            TransitionContext("mes-outbox", reason, occurredAt, evidence),
            row.EventId ?? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        row.Status = transition.To;
        return transition;
    }

    private static StateTransitionContext TransitionContext(
        string actor,
        string reason,
        DateTime? occurredAt = null,
        string? evidence = null)
    {
        var at = occurredAt ?? DateTime.Now;
        return new StateTransitionContext
        {
            Actor = actor,
            OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Local)).ToUniversalTime(),
            Reason = reason,
            Evidence = evidence,
            Source = "MesOutboxQueue",
            Trace = TraceId.New()
        };
    }

    private static void AppendTransitionAudit(
        ConfigDbContext db,
        StateTransitionRecord<MesOutboxStatus> transition,
        MesOutboxItem row,
        DateTime? at = null)
    {
        db.AuditLogs.Add(new AuditLog
        {
            Time = at ?? DateTime.Now,
            UserName = transition.Actor,
            Action = "StateTransition",
            EntityType = MesOutboxTransitions.EntityType,
            EntityKey = row.EventId ?? row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            OldValue = transition.From.ToString(),
            NewValue = transition.ToAuditJson(),
            Outcome = "Success",
            Source = "MesOutboxQueue",
            CorrelationId = transition.Trace?.ToString() ?? Guid.NewGuid().ToString("N")
        });
    }

    private static string? Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value.Length <= SystemDefaults.MesOutboxResponseSummaryLimit
            ? value
            : value[..SystemDefaults.MesOutboxResponseSummaryLimit];
    }
}
