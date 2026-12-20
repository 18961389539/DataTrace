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
        MesOutboxStatus.RetryWaiting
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
                "LastResponseStatusCode", "LastResponseSummary", "DeadLetteredAt", "ResolvedBy", "ResolvedAt", "ResolveReason")
            VALUES (
                {message.EventId}, {idempotencyKey}, {message.MonthKey}, {message.PalletSessionId}, {message.SerialNo},
                {message.PalletCode}, {message.StationCode}, {message.MessageType}, {message.CreatedAt},
                NULL, NULL, NULL, 0, {(int)MesOutboxStatus.Pending}, {(int)MesOutboxFailureKind.None},
                {message.PayloadJson}, NULL, NULL, NULL, NULL, NULL, NULL, NULL)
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
                LastAttemptAt = x.LastAttemptAt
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

            row.AttemptCount = attempt.AttemptCount;
            row.LastAttemptAt = attempt.AttemptedAt;
            row.NextAttemptAt = attempt.NextAttemptAt;
            row.LastResponseStatusCode = attempt.ResponseStatusCode;
            row.LastResponseSummary = Truncate(attempt.ResponseSummary);
            if (row.FirstAttemptAt is null)
            {
                row.FirstAttemptAt = attempt.AttemptedAt;
            }

            if (attempt.Succeeded)
            {
                var transition = TransitionFromCurrent(
                    row,
                    MesOutboxTransitions.TriggerDeliver,
                    "MES 推送成功",
                    attempt.AttemptedAt,
                    $"attempt:{attempt.AttemptCount}");
                row.Status = transition.To;
                AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                row.LastError = null;
                row.FailureKind = MesOutboxFailureKind.None;
                row.DeadLetteredAt = null;
            }
            else if (attempt.ShouldDeadLetter)
            {
                var transition = TransitionFromCurrent(
                    row,
                    MesOutboxTransitions.TriggerDeadLetter,
                    attempt.Error ?? "超过最大重试次数或最大存活时间",
                    attempt.AttemptedAt,
                    $"attempt:{attempt.AttemptCount}");
                row.Status = transition.To;
                AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                row.LastError = attempt.Error;
                row.FailureKind = attempt.FailureKind;
                row.DeadLetteredAt = attempt.AttemptedAt;
                failures.Add(new MesDeliveryFailedEvent
                {
                    OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(attempt.AttemptedAt, DateTimeKind.Local)).ToUniversalTime(),
                    Actor = "mes-outbox",
                    OutboxId = row.Id,
                    MesEventId = row.EventId,
                    SerialNo = row.SerialNo,
                    AttemptCount = attempt.AttemptCount,
                    FailureKind = attempt.FailureKind,
                    DeadLettered = true,
                    Error = attempt.Error
                });
            }
            else
            {
                var transition = TransitionFromCurrent(
                    row,
                    MesOutboxTransitions.TriggerFail,
                    attempt.Error ?? "MES 推送失败",
                    attempt.AttemptedAt,
                    $"attempt:{attempt.AttemptCount}");
                row.Status = transition.To;
                AppendTransitionAudit(db, transition, row, attempt.AttemptedAt);
                row.LastError = attempt.Error;
                row.FailureKind = attempt.FailureKind;
                failures.Add(new MesDeliveryFailedEvent
                {
                    OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(attempt.AttemptedAt, DateTimeKind.Local)).ToUniversalTime(),
                    Actor = "mes-outbox",
                    OutboxId = row.Id,
                    MesEventId = row.EventId,
                    SerialNo = row.SerialNo,
                    AttemptCount = attempt.AttemptCount,
                    FailureKind = attempt.FailureKind,
                    DeadLettered = false,
                    Error = attempt.Error
                });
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

        if (row.Status is not (MesOutboxStatus.DeadLetter or MesOutboxStatus.ManuallyResolved))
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

        if (row.Status is not (MesOutboxStatus.DeadLetter or MesOutboxStatus.RetryWaiting or MesOutboxStatus.Pending))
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
