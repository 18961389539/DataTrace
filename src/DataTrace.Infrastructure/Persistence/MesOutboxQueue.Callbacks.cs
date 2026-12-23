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
