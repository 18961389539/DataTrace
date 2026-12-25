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
    public async Task<int> RecoverInFlightOnStartupAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var stuck = await db.MesOutbox
            .Where(x => x.Status == MesOutboxStatus.Sending)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (stuck.Count > 0)
        {
            var nowUtc = DateTime.UtcNow;
            foreach (var row in stuck)
            {
                row.Status = MesOutboxStatus.RetryWaiting;
                row.NextAttemptAt = nowUtc;
                row.LastError = string.IsNullOrWhiteSpace(row.LastError)
                    ? "进程重启后从发送中状态自动恢复待重试"
                    : row.LastError;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await RefreshCapacityAsync(cancellationToken).ConfigureAwait(false);
        return stuck.Count;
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

        if (_webhooks is not null)
        {
            foreach (var attempt in attempts)
            {
                if (!byId.TryGetValue(attempt.Id, out var row))
                {
                    continue;
                }
                var webhookEvent = row.Status switch
                {
                    MesOutboxStatus.Sent => Contracts.Api.WebhookEventTypes.MesOutboxSent,
                    MesOutboxStatus.Booked => Contracts.Api.WebhookEventTypes.MesOutboxBooked,
                    MesOutboxStatus.Accepted => Contracts.Api.WebhookEventTypes.MesOutboxAccepted,
                    MesOutboxStatus.BusinessRejected => Contracts.Api.WebhookEventTypes.MesOutboxRejected,
                    MesOutboxStatus.DeadLetter => Contracts.Api.WebhookEventTypes.MesOutboxDeadLetter,
                    _ => null
                };
                if (webhookEvent is null)
                {
                    continue;
                }
                try
                {
                    await _webhooks.PublishAsync(webhookEvent, new
                    {
                        OutboxId = row.Id,
                        row.EventId,
                        row.SerialNo,
                        row.PalletCode,
                        Status = row.Status.ToString(),
                        row.AttemptCount,
                        row.LastError
                    }, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Webhook 入队失败不阻断 MES 状态记录
                }
            }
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
        var candidates = await db.MesOutbox
            .Where(x => x.Status == MesOutboxStatus.Accepted && x.AcceptedAt != null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var now = DateTime.Now;
        // 已受理超时按每条消息入队时锁定的超时判断；旧消息没有快照时才用当前配置推导的 cutoff。
        var rows = candidates
            .Where(row => IsAcceptedOverdue(row.AcceptedAt, row.InterfaceConfigSnapshotJson, cutoff, now))
            .ToList();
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

    private static bool IsAcceptedOverdue(DateTime? acceptedAt, string? snapshotJson, DateTime fallbackCutoff, DateTime now)
    {
        if (acceptedAt is null)
        {
            return false;
        }

        if (MesInterfaceConfigSnapshot.TryParse(snapshotJson) is { AcceptedTimeoutMinutes: > 0 } snapshot)
        {
            return acceptedAt < now.AddMinutes(-Math.Max(1, snapshot.AcceptedTimeoutMinutes));
        }

        return acceptedAt < fallbackCutoff;
    }
}
