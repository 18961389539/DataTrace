using System.Globalization;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Webhooks;
using DataTrace.Contracts.Api;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class AlarmIncidentStore : IAlarmIncidents
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly IAuditLogger _audit;
    private readonly IAlarmActorDirectory _directory;
    private readonly IDomainEventPublisher? _domainEvents;
    private readonly IWebhookEventPublisher? _webhooks;

    public AlarmIncidentStore(
        IDbContextFactory<ConfigDbContext> factory,
        IAuditLogger audit,
        IAlarmActorDirectory directory,
        IDomainEventPublisher? domainEvents = null,
        IWebhookEventPublisher? webhooks = null)
    {
        _factory = factory;
        _audit = audit;
        _directory = directory;
        _domainEvents = domainEvents;
        _webhooks = webhooks;
    }

    private static DateTimeOffset UtcOf(DateTime time)
        => new(DateTime.SpecifyKind(time, DateTimeKind.Local));

    /// <summary>去重策略；默认合并 5 分钟业务窗内相同指纹，保留每次原始证据并重新通知未接手报警。</summary>
    public AlarmDeduplicationPolicy Policy { get; set; } = AlarmDeduplicationPolicy.Default;

    public async Task<IReadOnlyList<AlarmIncidentDraft>> ListAttentionAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await AttentionAsync(db, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AlarmIncidentDraft>> ListRecentClosedAsync(int take, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.ClosedAt != null
                           || item.Status == AlarmIncidentState.Closed
                           || (item.Status == AlarmIncidentState.Raised && item.AcknowledgedAt != null && item.ClearedAt != null))
            .OrderByDescending(item => item.ClosedAt ?? item.ClearedAt)
            .ThenByDescending(item => item.Id)
            .Take(Math.Max(0, take))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ToDraftsAsync(db, rows, cancellationToken).ConfigureAwait(false);
    }

    public async Task RaiseAsync(LineAlarm alarm, DateTime now, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var signature = AlarmDeduplicationRules.ResolveSignature(alarm, now, Policy);
            var candidates = await OpenQuery(db.AlarmIncidents)
                .Where(item => item.Key == alarm.Key || item.DedupKey == signature.Key)
                .OrderByDescending(item => item.LastOccurredAt ?? item.RaisedAt)
                .ThenByDescending(item => item.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var existing = candidates.FirstOrDefault(item =>
                item.Key == alarm.Key && AlarmDeduplicationRules.IsWithinWindow(
                    ToDraft(item, 1, 0), signature, Policy))
                ?? candidates.FirstOrDefault(item => item.DedupKey == signature.Key);

            if (existing is not null)
            {
                var probe = ToDraft(existing, 1, 0);
                var probeMerge = AlarmDeduplicationRules.MergeDuplicate(probe, alarm, now, Policy);
                if (!probeMerge.Merged)
                {
                    existing = null;
                }
            }

            if (existing is null)
            {
                var draft = new AlarmIncidentDraft
                {
                    Key = alarm.Key,
                    Kind = alarm.Kind,
                    Message = alarm.Message,
                    RaisedAt = now,
                    LastOccurredAt = now,
                    Severity = AlarmDeduplicationRules.SeverityOf(alarm),
                    StationId = alarm.StationId ?? NullIfZero(LineAlarmStation.IdOf(alarm.Key, alarm.Kind)),
                    TagDefinitionId = alarm.TagDefinitionId,
                    RecipeCode = alarm.RecipeCode,
                    DeviceId = alarm.DeviceId,
                    DeviceState = alarm.DeviceState,
                    RawValue = alarm.RawValue,
                    CollectRecordMonthKey = alarm.CollectRecordMonthKey,
                    CollectRecordId = alarm.CollectRecordId,
                    DedupKey = signature.Key,
                    OccurrenceWindowStart = signature.WindowStart,
                    OccurrenceWindowEnd = signature.WindowEnd,
                    OccurrenceCount = 1,
                    ClusterKey = AlarmCorrelationRules.ResolveClusterKey(alarm, now),
                    IsRootCause = true,
                    ExplicitStatus = AlarmIncidentState.Raised
                };
                var entity = ToEntity(draft);
                db.AlarmIncidents.Add(entity);
                AddEvidence(db, entity, 1, alarm, now, signature);
                AddTransition(db, entity, AlarmIncidentState.Raised, AlarmIncidentState.Raised,
                    "Raise", "alarm-monitor", now, "记录报警发生", alarm, source: "AlarmIncidentStore");
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (await CorrelateClusterEntitiesAsync(db, cancellationToken).ConfigureAwait(false))
                {
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                _domainEvents.TryPublish(new AlarmRaisedEvent
                {
                    OccurredAtUtc = UtcOf(now).ToUniversalTime(),
                    Actor = "alarm-monitor",
                    IncidentId = entity.Id,
                    AlarmKey = alarm.Key,
                    Kind = (int)alarm.Kind,
                    Severity = entity.Severity,
                    StationId = entity.StationId,
                    Message = alarm.Message
                });
                return;
            }

            var current = ToDraft(existing, 1, 0);
            var merge = AlarmDeduplicationRules.MergeDuplicate(current, alarm, now, Policy);
            var fromState = existing.LifecycleState;
            var nextStatus = fromState == AlarmIncidentState.Recovered
                ? (existing.AcknowledgedAt is not null ? AlarmIncidentState.Acknowledged : AlarmIncidentState.Raised)
                : fromState;
            if (fromState == AlarmIncidentState.Recovered)
            {
                var trigger = existing.AcknowledgedAt is not null
                    ? AlarmIncidentTransitions.TriggerReactivateOwned
                    : AlarmIncidentTransitions.TriggerReactivate;
                var reactivate = AlarmIncidentTransitions.Transition(
                    fromState,
                    trigger,
                    Context("alarm-monitor", now, "报警再次发生"),
                    existing.Id.ToString(CultureInfo.InvariantCulture));
                nextStatus = reactivate.To;
                existing.ClearedAt = null;
            }

            existing.Status = nextStatus;
            existing.Kind = (int)merge.Incident.Kind;
            existing.Message = merge.Incident.Message;
            existing.OccurrenceCount = merge.Incident.OccurrenceCount;
            existing.LastOccurredAt = merge.Incident.LastOccurredAt;
            existing.Severity = merge.Incident.Severity;
            ApplyAlarmContext(existing, alarm, signature);

            var occurrenceIndex = await NextOccurrenceIndexAsync(db, existing.Id, cancellationToken).ConfigureAwait(false);
            if (merge.EvidenceKept)
            {
                AddEvidence(db, existing, occurrenceIndex, alarm, now, signature);
            }

            AddTransition(db, existing, fromState, nextStatus,
                fromState == AlarmIncidentState.Recovered ? AlarmIncidentTransitions.TriggerReactivate : "MergeDuplicate",
                "alarm-monitor", now,
                fromState == AlarmIncidentState.Recovered ? "同一报警在合并窗口内再次发生" : "重复报警合并",
                alarm, source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<IReadOnlyList<AlarmIncidentDraft>> ApplyAsync(
        IReadOnlyList<LineAlarm> active,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var rows = await OpenQuery(db.AlarmIncidents).ToListAsync(cancellationToken).ConfigureAwait(false);
            var drafts = await ToDraftsAsync(db, rows, cancellationToken).ConfigureAwait(false);
            var merged = AlarmIncidentRules.Merge(drafts.ToList(), active, now);
            var kept = merged.Select(item => item.Id).Where(id => id > 0).ToHashSet();
            var byId = rows.ToDictionary(item => item.Id);

            foreach (var row in rows)
            {
                if (!kept.Contains(row.Id))
                {
                    db.AlarmIncidents.Remove(row);
                }
            }

            var evidenceIndex = await MaxOccurrenceIndexesAsync(db, rows.Select(item => item.Id).ToList(), cancellationToken).ConfigureAwait(false);
            var domainEvents = new List<DomainEvent>();
            foreach (var draft in merged)
            {
                if (draft.Id == 0)
                {
                    var alarm = new LineAlarm(draft.Key, draft.Kind, draft.Message,
                        draft.StationId, draft.TagDefinitionId, draft.RecipeCode, draft.DeviceId,
                        draft.DeviceState, draft.Severity, draft.RawValue,
                        draft.CollectRecordMonthKey, draft.CollectRecordId);
                    var signature = AlarmDeduplicationRules.ResolveSignature(alarm, now, Policy);
                    var newDraft = draft with
                    {
                        DedupKey = draft.DedupKey ?? signature.Key,
                        OccurrenceWindowStart = draft.OccurrenceWindowStart ?? signature.WindowStart,
                        OccurrenceWindowEnd = draft.OccurrenceWindowEnd ?? signature.WindowEnd,
                        LastOccurredAt = draft.LastOccurredAt ?? draft.RaisedAt,
                        ClusterKey = draft.ClusterKey ?? AlarmCorrelationRules.ResolveClusterKey(alarm, draft.RaisedAt),
                        ExplicitStatus = draft.Status
                    };
                    var entity = ToEntity(newDraft);
                    db.AlarmIncidents.Add(entity);
                    AddEvidence(db, entity, 1, alarm, draft.RaisedAt, signature);
                    AddTransition(db, entity, AlarmIncidentState.Raised, newDraft.Status,
                        "Raise", "alarm-monitor", now, "记录报警发生", alarm, source: "AlarmIncidentStore");
                    domainEvents.Add(new AlarmRaisedEvent
                    {
                        OccurredAtUtc = UtcOf(draft.RaisedAt).ToUniversalTime(),
                        Actor = "alarm-monitor",
                        AlarmKey = draft.Key,
                        Kind = (int)draft.Kind,
                        Severity = draft.Severity,
                        StationId = draft.StationId,
                        Message = draft.Message
                    });
                    continue;
                }

                if (!byId.TryGetValue(draft.Id, out var row))
                {
                    continue;
                }

                var fromState = row.LifecycleState;
                var toState = draft.Status;
                var reactivated = fromState == AlarmIncidentState.Recovered
                    && toState is AlarmIncidentState.Raised or AlarmIncidentState.Acknowledged;

                if (fromState != toState)
                {
                    var trigger = toState switch
                    {
                        AlarmIncidentState.Recovered => AlarmIncidentTransitions.TriggerRecoverCondition,
                        AlarmIncidentState.Raised when fromState == AlarmIncidentState.Suppressed => AlarmIncidentTransitions.TriggerResume,
                        AlarmIncidentState.Acknowledged when fromState == AlarmIncidentState.Suppressed => AlarmIncidentTransitions.TriggerReactivateOwned,
                        AlarmIncidentState.Raised when fromState == AlarmIncidentState.Recovered => AlarmIncidentTransitions.TriggerReactivate,
                        AlarmIncidentState.Acknowledged when fromState == AlarmIncidentState.Recovered => AlarmIncidentTransitions.TriggerReactivateOwned,
                        _ => throw new StateTransitionException(
                            AlarmIncidentTransitions.EntityType, fromState.ToString(), "Apply",
                            $"报警事件不允许从 {fromState} 流转到 {toState}。")
                    };
                    var reason = fromState == AlarmIncidentState.Suppressed
                        ? "暂挂到期自动恢复"
                        : toState == AlarmIncidentState.Recovered
                            ? "报警条件已恢复"
                            : "报警条件再次出现";
                    var transition = AlarmIncidentTransitions.Transition(
                        fromState,
                        trigger,
                        Context("alarm-monitor", now, reason),
                        row.Id.ToString(CultureInfo.InvariantCulture));
                    row.Status = transition.To;
                    toState = transition.To;
                    if (fromState == AlarmIncidentState.Suppressed)
                    {
                        row.AutoResumedAt = draft.AutoResumedAt ?? now;
                    }
                    AddTransition(db, row, fromState, toState, trigger, "alarm-monitor", now,
                        reason,
                        new LineAlarm(draft.Key, draft.Kind, draft.Message, draft.StationId, draft.TagDefinitionId,
                            draft.RecipeCode, draft.DeviceId, draft.DeviceState, draft.Severity, draft.RawValue,
                            draft.CollectRecordMonthKey, draft.CollectRecordId),
                        source: "AlarmIncidentStore");
                    if (toState == AlarmIncidentState.Recovered)
                    {
                        domainEvents.Add(new AlarmRecoveredEvent
                        {
                            OccurredAtUtc = UtcOf(now).ToUniversalTime(),
                            Actor = "alarm-monitor",
                            IncidentId = row.Id,
                            AlarmKey = row.Key,
                            Kind = row.Kind,
                            StationId = row.StationId
                        });
                    }
                }

                row.Kind = (int)draft.Kind;
                row.Message = draft.Message;
                row.ClearedAt = draft.ClearedAt;
                row.Severity = draft.Severity;
                row.LastOccurredAt ??= draft.RaisedAt;
                row.OccurrenceCount = Math.Max(1, draft.OccurrenceCount);
                if (draft.DeviceState is not null) row.DeviceState = draft.DeviceState;
                if (draft.RecipeCode is not null) row.RecipeCode = draft.RecipeCode;
                if (draft.DeviceId is not null) row.DeviceId = draft.DeviceId;
                if (draft.StationId is > 0) row.StationId = draft.StationId;
                if (draft.TagDefinitionId is > 0) row.TagDefinitionId = draft.TagDefinitionId;
                if (toState == AlarmIncidentState.Recovered)
                {
                    row.ClearedAt ??= draft.ClearedAt ?? now;
                }

                if (reactivated)
                {
                    var alarm = new LineAlarm(draft.Key, draft.Kind, draft.Message,
                        draft.StationId, draft.TagDefinitionId, draft.RecipeCode, draft.DeviceId,
                        draft.DeviceState, draft.Severity, draft.RawValue,
                        draft.CollectRecordMonthKey, draft.CollectRecordId);
                    var signature = AlarmDeduplicationRules.ResolveSignature(alarm, now, Policy);
                    var nextIndex = evidenceIndex.GetValueOrDefault(row.Id, 1) + 1;
                    evidenceIndex[row.Id] = nextIndex;
                    AddEvidence(db, row, nextIndex, alarm, now, signature);
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (await CorrelateClusterEntitiesAsync(db, cancellationToken).ConfigureAwait(false))
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            foreach (var domainEvent in domainEvents)
            {
                _domainEvents.TryPublish(domainEvent);
                if (domainEvent is AlarmRaisedEvent raised)
                {
                    await TryPublishWebhookAsync(WebhookEventTypes.AlarmTriggered, new
                    {
                        raised.IncidentId,
                        raised.AlarmKey,
                        raised.Kind,
                        Severity = raised.Severity.ToString(),
                        raised.StationId,
                        raised.Message
                    }, cancellationToken).ConfigureAwait(false);
                }
                else if (domainEvent is AlarmRecoveredEvent recovered)
                {
                    await TryPublishWebhookAsync(WebhookEventTypes.AlarmResolved, new
                    {
                        recovered.IncidentId,
                        recovered.AlarmKey,
                        recovered.Kind,
                        recovered.StationId
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            return await AttentionAsync(db, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmAckResult> AcknowledgeAsync(long id, string userName, CancellationToken cancellationToken = default)
    {
        var who = RequireActor(userName);
        await EnsurePermissionAsync(AlarmOperation.Acknowledge, who,
            new AlarmPermissionFacts { Actor = who }, cancellationToken).ConfigureAwait(false);

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.AlarmIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return new AlarmAckResult { Found = false };
            }

            if (row.AcknowledgedAt is not null)
            {
                return new AlarmAckResult
                {
                    Found = true,
                    AlreadyTaken = true,
                    TakenBy = row.AcknowledgedBy,
                    Status = row.LifecycleState
                };
            }

            var now = DateTime.Now;
            var fromState = row.LifecycleState;
            var transition = AlarmIncidentTransitions.Transition(
                fromState,
                AlarmIncidentTransitions.TriggerAcknowledge,
                Context(who, now, "接手报警"),
                row.Id.ToString(CultureInfo.InvariantCulture));
            row.Status = transition.To;
            row.AcknowledgedAt = now;
            row.AcknowledgedBy = who;
            AddTransition(db, row, fromState, transition.To, AlarmIncidentTransitions.TriggerAcknowledge,
                who, now, "接手报警", null, source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var auditError = await TryAuditAsync(
                who,
                "Acknowledge",
                "Alarm",
                row.Key,
                fromState.ToString(),
                $"接手：{row.Message}（{fromState} → {transition.To}）",
                cancellationToken).ConfigureAwait(false);
            await TryPublishWebhookAsync(WebhookEventTypes.AlarmAcknowledged, new
            {
                IncidentId = row.Id,
                AlarmKey = row.Key,
                AcknowledgedBy = who,
                AcknowledgedAt = now,
                Status = transition.To.ToString()
            }, cancellationToken).ConfigureAwait(false);
            return new AlarmAckResult { Found = true, AuditError = auditError, Status = transition.To };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmBatchAckResult> AcknowledgeManyAsync(
        IReadOnlyList<long> ids,
        string userName,
        CancellationToken cancellationToken = default)
    {
        if (ids is null || ids.Count == 0)
        {
            return new AlarmBatchAckResult();
        }

        var who = RequireActor(userName);
        await EnsurePermissionAsync(AlarmOperation.Acknowledge, who,
            new AlarmPermissionFacts { Actor = who }, cancellationToken).ConfigureAwait(false);

        var unique = ids.Distinct().ToList();
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var rows = await db.AlarmIncidents
                .Where(item => unique.Contains(item.Id))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var found = rows.Select(item => item.Id).ToHashSet();
            var missing = unique.Count(id => !found.Contains(id));
            var already = 0;
            var taken = new List<AlarmIncident>();
            var now = DateTime.Now;

            foreach (var row in rows)
            {
                if (row.AcknowledgedAt is not null)
                {
                    already++;
                    continue;
                }

                var fromState = row.LifecycleState;
                var transition = AlarmIncidentTransitions.Transition(
                    fromState,
                    AlarmIncidentTransitions.TriggerAcknowledge,
                    Context(who, now, "批量接手报警"),
                    row.Id.ToString(CultureInfo.InvariantCulture));
                row.Status = transition.To;
                row.AcknowledgedAt = now;
                row.AcknowledgedBy = who;
                AddTransition(db, row, fromState, transition.To, AlarmIncidentTransitions.TriggerAcknowledge,
                    who, now, "批量接手报警", null, source: "AlarmIncidentStore");
                taken.Add(row);
            }

            if (taken.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            string? auditError = null;
            if (taken.Count > 0)
            {
                var sample = string.Join("；", taken.Take(5).Select(item => item.Key));
                var more = taken.Count > 5 ? $" 等共 {taken.Count} 条" : $"（{taken.Count} 条）";
                var idText = string.Join(",", taken.Take(20).Select(item => item.Id));
                var idMore = taken.Count > 20 ? $" 等 {taken.Count} 个 ID" : "";
                auditError = await TryAuditAsync(
                    who,
                    "AcknowledgeBatch",
                    "Alarm",
                    "batch",
                    null,
                    $"批量接手{more}：{sample}；范围 ID：{idText}{idMore}",
                    cancellationToken).ConfigureAwait(false);
                foreach (var item in taken)
                {
                    await TryPublishWebhookAsync(WebhookEventTypes.AlarmAcknowledged, new
                    {
                        IncidentId = item.Id,
                        AlarmKey = item.Key,
                        AcknowledgedBy = who,
                        AcknowledgedAt = now,
                        Status = item.LifecycleState.ToString()
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            return new AlarmBatchAckResult
            {
                Taken = taken.Count,
                AlreadyTaken = already,
                Missing = missing,
                AuditError = auditError
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmTransitionResult> InvestigateAsync(
        long id,
        string userName,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var who = RequireActor(userName);
        await EnsurePermissionAsync(AlarmOperation.Acknowledge, who,
            new AlarmPermissionFacts { Actor = who, HasReason = !string.IsNullOrWhiteSpace(reason) }, cancellationToken)
            .ConfigureAwait(false);

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.AlarmIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return new AlarmTransitionResult { Found = false };
            }

            var fromState = row.LifecycleState;
            if (fromState is not (AlarmIncidentState.Acknowledged or AlarmIncidentState.Investigating))
            {
                throw new StateTransitionException(
                    AlarmIncidentTransitions.EntityType,
                    fromState.ToString(),
                    AlarmIncidentTransitions.TriggerInvestigate,
                    $"报警必须先接手（当前 {fromState}）才能开始处理。");
            }

            if (fromState == AlarmIncidentState.Investigating)
            {
                return new AlarmTransitionResult
                {
                    Found = true,
                    Changed = false,
                    FromStatus = fromState,
                    ToStatus = fromState,
                    Message = "该报警已在处理中。"
                };
            }

            var now = DateTime.Now;
            var trimmedReason = string.IsNullOrWhiteSpace(reason) ? "开始处理报警" : reason.Trim();
            var transition = AlarmIncidentTransitions.Transition(
                fromState,
                AlarmIncidentTransitions.TriggerInvestigate,
                Context(who, now, trimmedReason),
                row.Id.ToString(CultureInfo.InvariantCulture));
            row.Status = transition.To;
            row.InvestigatingAt ??= now;
            row.InvestigatingBy = who;
            AddTransition(db, row, fromState, transition.To, AlarmIncidentTransitions.TriggerInvestigate,
                who, now, trimmedReason, null, source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var auditError = await TryAuditAsync(who, "InvestigateAlarm", "Alarm", row.Key,
                fromState.ToString(), $"开始处理：{row.Message}（{fromState} → {transition.To}）；{trimmedReason}",
                cancellationToken).ConfigureAwait(false);
            return new AlarmTransitionResult
            {
                Found = true,
                Changed = true,
                FromStatus = fromState,
                ToStatus = transition.To,
                AuditError = auditError
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmTransitionResult> CloseAsync(
        long id,
        string userName,
        string reason,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        CancellationToken cancellationToken = default)
    {
        var who = RequireActor(userName);
        var trimmedReason = reason?.Trim() ?? "";
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.AlarmIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return new AlarmTransitionResult { Found = false };
            }

            var fromState = row.LifecycleState;
            await EnsurePermissionAsync(AlarmOperation.Close, who, new AlarmPermissionFacts
            {
                Actor = who,
                AcknowledgedBy = row.AcknowledgedBy,
                Status = fromState,
                HasReason = trimmedReason.Length > 0
            }, cancellationToken).ConfigureAwait(false);

            if (fromState == AlarmIncidentState.Closed)
            {
                return new AlarmTransitionResult
                {
                    Found = true,
                    Changed = false,
                    FromStatus = fromState,
                    ToStatus = fromState,
                    Message = "该报警已关闭。"
                };
            }

            if (fromState is not (AlarmIncidentState.Recovered or AlarmIncidentState.Suppressed))
            {
                throw new StateTransitionException(
                    AlarmIncidentTransitions.EntityType,
                    fromState.ToString(),
                    AlarmIncidentTransitions.TriggerClose,
                    $"报警当前为 {fromState}，必须先恢复条件（或先抑制）后才能关闭；接手不等于关闭。");
            }

            var now = DateTime.Now;
            var transition = AlarmIncidentTransitions.Transition(
                fromState,
                AlarmIncidentTransitions.TriggerClose,
                Context(who, now, trimmedReason),
                row.Id.ToString(CultureInfo.InvariantCulture));
            row.Status = transition.To;
            row.ClosedAt = now;
            row.ClosedBy = who;
            row.CloseReason = trimmedReason;
            if (!string.IsNullOrWhiteSpace(deviceState)) row.DeviceState = deviceState.Trim();
            if (!string.IsNullOrWhiteSpace(collectRecordMonthKey)) row.CollectRecordMonthKey = collectRecordMonthKey.Trim();
            if (collectRecordId is > 0) row.CollectRecordId = collectRecordId;
            if (qualityIncidentId is > 0) row.QualityIncidentId = qualityIncidentId;
            AddTransition(db, row, fromState, transition.To, AlarmIncidentTransitions.TriggerClose,
                who, now, trimmedReason,
                deviceState: deviceState, collectRecordMonthKey: collectRecordMonthKey,
                collectRecordId: collectRecordId, qualityIncidentId: qualityIncidentId,
                source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var auditError = await TryAuditAsync(who, "CloseAlarm", "Alarm", row.Key,
                fromState.ToString(), $"关闭报警：{row.Message}（{fromState} → {transition.To}）；原因：{trimmedReason}",
                cancellationToken).ConfigureAwait(false);
            await TryPublishWebhookAsync(WebhookEventTypes.AlarmResolved, new
            {
                IncidentId = row.Id,
                AlarmKey = row.Key,
                ClosedBy = who,
                ClosedAt = now,
                Reason = trimmedReason
            }, cancellationToken).ConfigureAwait(false);
            return new AlarmTransitionResult
            {
                Found = true,
                Changed = true,
                FromStatus = fromState,
                ToStatus = transition.To,
                AuditError = auditError
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmTransitionResult> SuppressAsync(
        long id,
        string userName,
        string reason,
        TimeSpan? suppressFor = null,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        CancellationToken cancellationToken = default)
    {
        var who = RequireActor(userName);
        var trimmedReason = reason?.Trim() ?? "";
        var duration = suppressFor is { } requested
            ? requested
            : TimeSpan.FromHours(1);
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.AlarmIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return new AlarmTransitionResult { Found = false };
            }

            var fromState = row.LifecycleState;
            await EnsurePermissionAsync(AlarmOperation.Suppress, who, new AlarmPermissionFacts
            {
                Actor = who,
                AcknowledgedBy = row.AcknowledgedBy,
                Status = fromState,
                HasReason = trimmedReason.Length > 0,
                SuppressFor = duration
            }, cancellationToken).ConfigureAwait(false);

            var now = DateTime.Now;
            var transition = AlarmIncidentTransitions.Transition(
                fromState,
                AlarmIncidentTransitions.TriggerSuppress,
                Context(who, now, trimmedReason),
                row.Id.ToString(CultureInfo.InvariantCulture));
            row.Status = transition.To;
            row.SuppressedAt = now;
            row.SuppressedBy = who;
            row.SuppressReason = trimmedReason;
            row.SuppressedUntil = now.Add(duration);
            row.AutoResumedAt = null;
            if (!string.IsNullOrWhiteSpace(deviceState)) row.DeviceState = deviceState.Trim();
            if (!string.IsNullOrWhiteSpace(collectRecordMonthKey)) row.CollectRecordMonthKey = collectRecordMonthKey.Trim();
            if (collectRecordId is > 0) row.CollectRecordId = collectRecordId;
            if (qualityIncidentId is > 0) row.QualityIncidentId = qualityIncidentId;
            AddTransition(db, row, fromState, transition.To, AlarmIncidentTransitions.TriggerSuppress,
                who, now, trimmedReason,
                deviceState: deviceState, collectRecordMonthKey: collectRecordMonthKey,
                collectRecordId: collectRecordId, qualityIncidentId: qualityIncidentId,
                source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var auditError = await TryAuditAsync(who, "SuppressAlarm", "Alarm", row.Key,
                fromState.ToString(),
                $"抑制报警：{row.Message}（{fromState} → {transition.To}），至 {row.SuppressedUntil:yyyy-MM-dd HH:mm:ss}；原因：{trimmedReason}",
                cancellationToken).ConfigureAwait(false);
            return new AlarmTransitionResult
            {
                Found = true,
                Changed = true,
                FromStatus = fromState,
                ToStatus = transition.To,
                AuditError = auditError
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmTransitionResult> EscalateAsync(
        long id,
        string userName,
        string reason,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        CancellationToken cancellationToken = default)
    {
        var who = RequireActor(userName);
        var trimmedReason = reason?.Trim() ?? "";
        await EnsurePermissionAsync(AlarmOperation.Acknowledge, who,
            new AlarmPermissionFacts { Actor = who, HasReason = trimmedReason.Length > 0 }, cancellationToken)
            .ConfigureAwait(false);

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.AlarmIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return new AlarmTransitionResult { Found = false };
            }

            var now = DateTime.Now;
            var fromState = row.LifecycleState;
            var transition = AlarmIncidentTransitions.Transition(
                fromState,
                AlarmIncidentTransitions.TriggerEscalate,
                Context(who, now, trimmedReason),
                row.Id.ToString(CultureInfo.InvariantCulture));
            row.Status = transition.To;
            row.EscalatedAt = now;
            row.EscalatedBy = who;
            row.EscalationReason = trimmedReason;
            row.EscalationLevel = Math.Max(0, row.EscalationLevel) + 1;
            if (!string.IsNullOrWhiteSpace(deviceState)) row.DeviceState = deviceState.Trim();
            if (!string.IsNullOrWhiteSpace(collectRecordMonthKey)) row.CollectRecordMonthKey = collectRecordMonthKey.Trim();
            if (collectRecordId is > 0) row.CollectRecordId = collectRecordId;
            if (qualityIncidentId is > 0) row.QualityIncidentId = qualityIncidentId;
            AddTransition(db, row, fromState, transition.To, AlarmIncidentTransitions.TriggerEscalate,
                who, now, trimmedReason,
                deviceState: deviceState, collectRecordMonthKey: collectRecordMonthKey,
                collectRecordId: collectRecordId, qualityIncidentId: qualityIncidentId,
                source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var auditError = await TryAuditAsync(who, "EscalateAlarm", "Alarm", row.Key,
                fromState.ToString(), $"升级报警：{row.Message}（{fromState} → {transition.To}）；原因：{trimmedReason}",
                cancellationToken).ConfigureAwait(false);
            return new AlarmTransitionResult
            {
                Found = true,
                Changed = true,
                FromStatus = fromState,
                ToStatus = transition.To,
                AuditError = auditError
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<AlarmTransitionResult> ResumeAsync(
        long id,
        string userName,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var who = RequireActor(userName);
        await EnsurePermissionAsync(AlarmOperation.Acknowledge, who,
            new AlarmPermissionFacts { Actor = who, HasReason = !string.IsNullOrWhiteSpace(reason) }, cancellationToken)
            .ConfigureAwait(false);

        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.AlarmIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
            {
                return new AlarmTransitionResult { Found = false };
            }

            var fromState = row.LifecycleState;
            if (fromState != AlarmIncidentState.Suppressed)
            {
                return new AlarmTransitionResult
                {
                    Found = true,
                    Changed = false,
                    FromStatus = fromState,
                    ToStatus = fromState,
                    Message = "该报警当前未处于暂挂状态。"
                };
            }

            var now = DateTime.Now;
            var trimmedReason = string.IsNullOrWhiteSpace(reason) ? "手动提前恢复暂挂报警" : reason.Trim();
            var trigger = row.AcknowledgedAt is not null
                ? AlarmIncidentTransitions.TriggerReactivateOwned
                : AlarmIncidentTransitions.TriggerResume;
            var transition = AlarmIncidentTransitions.Transition(
                fromState,
                trigger,
                Context(who, now, trimmedReason),
                row.Id.ToString(CultureInfo.InvariantCulture));
            row.Status = transition.To;
            row.AutoResumedAt = now;
            AddTransition(db, row, fromState, transition.To, trigger, who, now, trimmedReason, source: "AlarmIncidentStore");
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var auditError = await TryAuditAsync(who, "ResumeAlarm", "Alarm", row.Key,
                fromState.ToString(), $"恢复暂挂报警：{row.Message}（{fromState} → {transition.To}）；{trimmedReason}",
                cancellationToken).ConfigureAwait(false);
            return new AlarmTransitionResult
            {
                Found = true,
                Changed = true,
                FromStatus = fromState,
                ToStatus = transition.To,
                AuditError = auditError
            };
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<IReadOnlyList<AlarmIncidentTransition>> ListTransitionsAsync(long incidentId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.AlarmIncidentTransitions.AsNoTracking()
            .Where(item => item.IncidentId == incidentId)
            .OrderBy(item => item.OccurredAt)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AlarmOccurrenceEvidence>> ListEvidencesAsync(long incidentId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.AlarmOccurrenceEvidences.AsNoTracking()
            .Where(item => item.IncidentId == incidentId)
            .OrderBy(item => item.OccurredAt)
            .ThenBy(item => item.OccurrenceIndex)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AlarmAnalyticsReport> GetAnalyticsAsync(int recentClosedTake = 200, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var openRows = await OpenQuery(db.AlarmIncidents.AsNoTracking())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var closedRows = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.ClosedAt != null || item.Status == AlarmIncidentState.Closed)
            .OrderByDescending(item => item.ClosedAt ?? item.ClearedAt)
            .ThenByDescending(item => item.Id)
            .Take(Math.Max(0, recentClosedTake))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var stationMeta = await db.Stations.AsNoTracking()
            .Select(s => new
            {
                s.Id,
                s.Code,
                LineName = s.PlcConnection != null ? s.PlcConnection.Name : null
            })
            .ToDictionaryAsync(s => s.Id, cancellationToken)
            .ConfigureAwait(false);

        var allRows = openRows.Concat(closedRows).DistinctBy(x => x.Id).ToList();
        var records = allRows.Select(row =>
        {
            var meta = row.StationId is > 0 && stationMeta.TryGetValue(row.StationId.Value, out var s) ? s : null;
            return new AlarmAnalyticsRecord(
                row.Id,
                ((LineAlarmKind)row.Kind).ToString(),
                row.StationId,
                meta?.Code,
                row.Message,
                row.RaisedAt,
                row.AcknowledgedAt,
                row.ClearedAt,
                row.ClosedAt,
                row.LifecycleState,
                Math.Max(1, row.OccurrenceCount),
                CausedLineStop: false,
                CloseReason: row.CloseReason,
                LineName: meta?.LineName,
                IsRootCause: row.IsRootCause,
                RootIncidentId: row.RootIncidentId);
        });
        return AlarmAnalyticsCalculator.Analyze(records, top: 10);
    }

    public async Task<IReadOnlyList<AlarmStormTimelineEntry>> ListStormTimelineAsync(int take = 20, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.StormId != null || item.RootIncidentId != null || item.IsRootCause || item.ClusterKey != null)
            .OrderByDescending(item => item.RaisedAt)
            .ThenByDescending(item => item.Id)
            .Take(Math.Max(20, take * 25))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return [];
        }

        var stationCodes = await db.Stations.AsNoTracking()
            .ToDictionaryAsync(s => s.Id, s => s.Code, cancellationToken)
            .ConfigureAwait(false);

        var grouped = rows
            .GroupBy(row => row.StormId?.ToString(CultureInfo.InvariantCulture)
                            ?? row.ClusterKey
                            ?? (row.RootIncidentId ?? row.Id).ToString(CultureInfo.InvariantCulture),
                StringComparer.Ordinal)
            .Select(g =>
            {
                var members = g.OrderBy(x => x.RaisedAt).ThenBy(x => x.Id).ToList();
                var root = members.FirstOrDefault(x => x.IsRootCause)
                           ?? members.OrderBy(x => AlarmStormPolicy.RootCausePriority((LineAlarmKind)x.Kind))
                               .ThenByDescending(x => x.Severity)
                               .ThenBy(x => x.RaisedAt)
                               .First();
                var stormId = root.StormId ?? root.Id;
                var clusterKey = root.ClusterKey ?? $"cluster:{root.Id}";
                var stationId = root.StationId;
                var stationCode = stationId is > 0 && stationCodes.TryGetValue(stationId.Value, out var code) ? code : null;
                var nodes = members.Select(m => new AlarmStormTimelineNode(
                    m.Id,
                    m.Key,
                    (LineAlarmKind)m.Kind,
                    m.Message,
                    m.LastOccurredAt ?? m.RaisedAt,
                    m.LifecycleState,
                    m.Id == root.Id,
                    m.Id == root.Id ? null : root.Id,
                    Math.Max(1, m.OccurrenceCount))).ToList();
                var endedAt = members.Max(m => m.LastOccurredAt ?? m.ClearedAt ?? m.RaisedAt);
                var stillActive = members.Any(m => m.LifecycleState is AlarmIncidentState.Raised
                    or AlarmIncidentState.Acknowledged
                    or AlarmIncidentState.Investigating
                    or AlarmIncidentState.Escalated);
                return new AlarmStormTimelineEntry(
                    stormId,
                    clusterKey,
                    stationId,
                    stationCode,
                    root.Key,
                    (LineAlarmKind)root.Kind,
                    root.Message,
                    members.Min(m => m.RaisedAt),
                    endedAt,
                    members.Count,
                    members.Sum(m => Math.Max(1, m.OccurrenceCount)),
                    Math.Max(0, members.Count - 1),
                    stillActive,
                    nodes);
            })
            .Where(entry => entry.TotalIncidents > 1 || entry.TotalOccurrences >= AlarmStormPolicy.Default.ThresholdCount)
            .OrderByDescending(entry => entry.StartedAt)
            .Take(Math.Max(1, take))
            .ToList();

        return grouped;
    }

    private async Task EnsurePermissionAsync(
        AlarmOperation operation,
        string actor,
        AlarmPermissionFacts facts,
        CancellationToken cancellationToken)
    {
        var roles = string.IsNullOrWhiteSpace(actor)
            ? []
            : await _directory.GetRolesAsync(actor, cancellationToken).ConfigureAwait(false);
        var decision = AlarmPermissions.Evaluate(operation, roles, facts);
        if (!decision.Allowed)
        {
            throw new AlarmPermissionDeniedException(decision.DenialReason ?? "当前账号没有执行该报警操作的权限。");
        }
    }

    private static string RequireActor(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            throw new ArgumentException("操作人不能为空。", nameof(userName));
        }

        return userName.Trim();
    }

    private static async Task<bool> CorrelateClusterEntitiesAsync(
        ConfigDbContext db,
        CancellationToken cancellationToken)
    {
        var activeRows = await db.AlarmIncidents
            .Where(item => item.Status != AlarmIncidentState.Closed
                           && item.Status != AlarmIncidentState.Recovered
                           && item.Status != AlarmIncidentState.Suppressed
                           && item.ClearedAt == null
                           && item.ClosedAt == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (activeRows.Count == 0)
        {
            return false;
        }

        var stationSequences = await db.Stations.AsNoTracking()
            .ToDictionaryAsync(s => s.Id, s => s.Sequence, cancellationToken)
            .ConfigureAwait(false);

        var changed = false;
        var drafts = activeRows.Select(r => ToDraft(r)).ToList();
        var correlated = AlarmCorrelationRules.Correlate(drafts, stationSequences: stationSequences);
        var byId = activeRows.ToDictionary(r => r.Id);

        foreach (var group in correlated.Where(d => !string.IsNullOrWhiteSpace(d.ClusterKey))
                     .GroupBy(d => d.ClusterKey!, StringComparer.Ordinal))
        {
            var members = group.ToList();
            var root = members.FirstOrDefault(m => m.IsRootCause) ?? members[0];
            var stormId = members.Count >= AlarmStormPolicy.Default.ThresholdCount ? root.Id : (long?)null;

            foreach (var member in members)
            {
                if (!byId.TryGetValue(member.Id, out var row))
                {
                    continue;
                }

                if (row.ClusterKey != member.ClusterKey)
                {
                    row.ClusterKey = member.ClusterKey;
                    changed = true;
                }

                if (row.IsRootCause != member.IsRootCause)
                {
                    row.IsRootCause = member.IsRootCause;
                    changed = true;
                }

                if (row.ParentIncidentId != member.ParentIncidentId)
                {
                    row.ParentIncidentId = member.ParentIncidentId;
                    changed = true;
                }

                if (row.RootIncidentId != member.RootIncidentId)
                {
                    row.RootIncidentId = member.RootIncidentId;
                    changed = true;
                }

                if (stormId is not null && row.StormId != stormId)
                {
                    row.StormId = stormId;
                    changed = true;
                }
            }
        }

        return changed;
    }

    private async Task TryPublishWebhookAsync<T>(string eventType, T payload, CancellationToken cancellationToken)
    {
        if (_webhooks is null)
        {
            return;
        }
        try
        {
            await _webhooks.PublishAsync(eventType, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Webhook 入队失败不阻断报警主流程
        }
    }

    private async Task<string?> TryAuditAsync(
        string actor,
        string action,
        string entityType,
        string? entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken)
    {
        try
        {
            await _audit.WriteAsync(actor, action, entityType, entityKey, oldValue, newValue, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    private static IQueryable<AlarmIncident> OpenQuery(IQueryable<AlarmIncident> source)
        => source.Where(item => item.Status != AlarmIncidentState.Closed
                                && !(item.Status == AlarmIncidentState.Raised
                                     && item.AcknowledgedAt != null
                                     && item.ClearedAt != null));

    private static StateTransitionContext Context(string actor, DateTime now, string? reason)
        => new()
        {
            Actor = actor,
            OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Local)).ToUniversalTime(),
            Reason = reason,
            Source = "AlarmIncidentStore",
            Trace = TraceId.New()
        };

    private static void AddTransition(
        ConfigDbContext db,
        AlarmIncident row,
        AlarmIncidentState from,
        AlarmIncidentState to,
        string trigger,
        string actor,
        DateTime now,
        string? reason,
        LineAlarm? alarm = null,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        string source = "AlarmIncidentStore")
    {
        db.AlarmIncidentTransitions.Add(new AlarmIncidentTransition
        {
            Incident = row,
            IncidentId = row.Id,
            FromStatus = from,
            ToStatus = to,
            Trigger = trigger,
            Actor = actor,
            OccurredAt = now,
            Reason = reason,
            DeviceState = deviceState ?? alarm?.DeviceState ?? row.DeviceState,
            CollectRecordMonthKey = collectRecordMonthKey ?? alarm?.CollectRecordMonthKey ?? row.CollectRecordMonthKey,
            CollectRecordId = collectRecordId ?? alarm?.CollectRecordId ?? row.CollectRecordId,
            QualityIncidentId = qualityIncidentId ?? row.QualityIncidentId,
            Source = source
        });
    }

    private static void AddEvidence(
        ConfigDbContext db,
        AlarmIncident row,
        int occurrenceIndex,
        LineAlarm alarm,
        DateTime occurredAt,
        AlarmDedupSignature signature)
    {
        db.AlarmOccurrenceEvidences.Add(new AlarmOccurrenceEvidence
        {
            Incident = row,
            IncidentId = row.Id,
            OccurrenceIndex = occurrenceIndex,
            OccurredAt = occurredAt,
            Kind = (int)alarm.Kind,
            Message = alarm.Message,
            DedupKey = signature.Key,
            WindowStart = signature.WindowStart,
            WindowEnd = signature.WindowEnd,
            StationId = alarm.StationId ?? NullIfZero(signature.StationId),
            TagDefinitionId = alarm.TagDefinitionId ?? signature.TagDefinitionId,
            RecipeCode = alarm.RecipeCode,
            DeviceId = alarm.DeviceId,
            DeviceState = alarm.DeviceState,
            RawValue = alarm.RawValue,
            CollectRecordMonthKey = alarm.CollectRecordMonthKey,
            CollectRecordId = alarm.CollectRecordId
        });
    }

    private static void ApplyAlarmContext(AlarmIncident row, LineAlarm alarm, AlarmDedupSignature signature)
    {
        row.DedupKey = signature.Key;
        row.OccurrenceWindowStart = signature.WindowStart;
        row.OccurrenceWindowEnd = signature.WindowEnd;
        row.Severity = alarm.Severity ?? row.Severity;
        if (alarm.StationId is > 0) row.StationId = alarm.StationId;
        if (alarm.TagDefinitionId is > 0) row.TagDefinitionId = alarm.TagDefinitionId;
        if (!string.IsNullOrWhiteSpace(alarm.RecipeCode)) row.RecipeCode = alarm.RecipeCode;
        if (!string.IsNullOrWhiteSpace(alarm.DeviceId)) row.DeviceId = alarm.DeviceId;
        if (!string.IsNullOrWhiteSpace(alarm.DeviceState)) row.DeviceState = alarm.DeviceState;
        if (!string.IsNullOrWhiteSpace(alarm.CollectRecordMonthKey)) row.CollectRecordMonthKey = alarm.CollectRecordMonthKey;
        if (alarm.CollectRecordId is > 0) row.CollectRecordId = alarm.CollectRecordId;
    }

    private static int? NullIfZero(int value) => value > 0 ? value : null;

    private static async Task<IReadOnlyList<AlarmIncidentDraft>> AttentionAsync(ConfigDbContext db, CancellationToken cancellationToken)
    {
        var rows = await OpenQuery(db.AlarmIncidents.AsNoTracking())
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var drafts = await ToDraftsAsync(db, rows, cancellationToken).ConfigureAwait(false);
        return drafts
            .OrderBy(item => item.NeedsOwner ? 0 : 1)
            .ThenBy(item => item.RaisedAt)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<IReadOnlyList<AlarmIncidentDraft>> ToDraftsAsync(
        ConfigDbContext db,
        IReadOnlyList<AlarmIncident> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var keys = rows.Select(row => row.Key).Distinct().ToList();
        var counts = await db.AlarmIncidents.AsNoTracking()
            .Where(item => keys.Contains(item.Key))
            .GroupBy(item => item.Key)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken)
            .ConfigureAwait(false);

        var ids = rows.Select(row => row.Id).ToList();
        var evidenceCounts = await db.AlarmOccurrenceEvidences.AsNoTracking()
            .Where(item => ids.Contains(item.IncidentId))
            .GroupBy(item => item.IncidentId)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(row => ToDraft(row, counts.GetValueOrDefault(row.Key, 1), evidenceCounts.GetValueOrDefault(row.Id, 0)))
            .ToList();
    }

    private static AlarmIncidentDraft ToDraft(AlarmIncident row, int occurrenceCount = 1, int evidenceCount = 0)
        => new()
        {
            Id = row.Id,
            Key = row.Key,
            Kind = (LineAlarmKind)row.Kind,
            Message = row.Message,
            RaisedAt = row.RaisedAt,
            LastOccurredAt = row.LastOccurredAt,
            AcknowledgedAt = row.AcknowledgedAt,
            AcknowledgedBy = row.AcknowledgedBy,
            InvestigatingAt = row.InvestigatingAt,
            InvestigatingBy = row.InvestigatingBy,
            ClearedAt = row.ClearedAt,
            SuppressedAt = row.SuppressedAt,
            SuppressedBy = row.SuppressedBy,
            SuppressReason = row.SuppressReason,
            SuppressedUntil = row.SuppressedUntil,
            EscalatedAt = row.EscalatedAt,
            EscalatedBy = row.EscalatedBy,
            EscalationReason = row.EscalationReason,
            EscalationLevel = row.EscalationLevel,
            ClosedAt = row.ClosedAt,
            ClosedBy = row.ClosedBy,
            CloseReason = row.CloseReason,
            OccurrenceCount = Math.Max(1, Math.Max(row.OccurrenceCount, occurrenceCount)),
            DedupKey = row.DedupKey,
            OccurrenceWindowStart = row.OccurrenceWindowStart,
            OccurrenceWindowEnd = row.OccurrenceWindowEnd,
            StationId = row.StationId,
            TagDefinitionId = row.TagDefinitionId,
            RecipeCode = row.RecipeCode,
            DeviceId = row.DeviceId,
            DeviceState = row.DeviceState,
            Severity = row.Severity,
            CollectRecordMonthKey = row.CollectRecordMonthKey,
            CollectRecordId = row.CollectRecordId,
            QualityIncidentId = row.QualityIncidentId,
            ParentIncidentId = row.ParentIncidentId,
            RootIncidentId = row.RootIncidentId,
            IsRootCause = row.IsRootCause,
            ClusterKey = row.ClusterKey,
            StormId = row.StormId,
            AutoResumedAt = row.AutoResumedAt,
            EvidenceCount = evidenceCount,
            ExplicitStatus = row.LifecycleState
        };

    private static AlarmIncident ToEntity(AlarmIncidentDraft draft)
        => new()
        {
            Key = draft.Key,
            Kind = (int)draft.Kind,
            Message = draft.Message,
            RaisedAt = draft.RaisedAt,
            LastOccurredAt = draft.LastOccurredAt ?? draft.RaisedAt,
            OccurrenceCount = Math.Max(1, draft.OccurrenceCount),
            Status = draft.Status,
            Severity = draft.Severity,
            DedupKey = draft.DedupKey,
            OccurrenceWindowStart = draft.OccurrenceWindowStart,
            OccurrenceWindowEnd = draft.OccurrenceWindowEnd,
            StationId = draft.StationId,
            TagDefinitionId = draft.TagDefinitionId,
            RecipeCode = draft.RecipeCode,
            DeviceId = draft.DeviceId,
            DeviceState = draft.DeviceState,
            AcknowledgedAt = draft.AcknowledgedAt,
            AcknowledgedBy = draft.AcknowledgedBy,
            InvestigatingAt = draft.InvestigatingAt,
            InvestigatingBy = draft.InvestigatingBy,
            ClearedAt = draft.ClearedAt,
            SuppressedAt = draft.SuppressedAt,
            SuppressedBy = draft.SuppressedBy,
            SuppressReason = draft.SuppressReason,
            SuppressedUntil = draft.SuppressedUntil,
            AutoResumedAt = draft.AutoResumedAt,
            EscalatedAt = draft.EscalatedAt,
            EscalatedBy = draft.EscalatedBy,
            EscalationReason = draft.EscalationReason,
            EscalationLevel = draft.EscalationLevel,
            ClosedAt = draft.ClosedAt,
            ClosedBy = draft.ClosedBy,
            CloseReason = draft.CloseReason,
            CollectRecordMonthKey = draft.CollectRecordMonthKey,
            CollectRecordId = draft.CollectRecordId,
            QualityIncidentId = draft.QualityIncidentId,
            ParentIncidentId = draft.ParentIncidentId,
            RootIncidentId = draft.RootIncidentId,
            IsRootCause = draft.IsRootCause,
            ClusterKey = draft.ClusterKey,
            StormId = draft.StormId
        };

    private static async Task<int> NextOccurrenceIndexAsync(ConfigDbContext db, long incidentId, CancellationToken cancellationToken)
    {
        var max = await db.AlarmOccurrenceEvidences.AsNoTracking()
            .Where(item => item.IncidentId == incidentId)
            .MaxAsync(item => (int?)item.OccurrenceIndex, cancellationToken)
            .ConfigureAwait(false);
        return (max ?? 0) + 1;
    }

    private static async Task<Dictionary<long, int>> MaxOccurrenceIndexesAsync(
        ConfigDbContext db,
        IReadOnlyList<long> incidentIds,
        CancellationToken cancellationToken)
    {
        if (incidentIds.Count == 0)
        {
            return [];
        }

        return await db.AlarmOccurrenceEvidences.AsNoTracking()
            .Where(item => incidentIds.Contains(item.IncidentId))
            .GroupBy(item => item.IncidentId)
            .Select(group => new { group.Key, Max = group.Max(item => item.OccurrenceIndex) })
            .ToDictionaryAsync(item => item.Key, item => item.Max, cancellationToken)
            .ConfigureAwait(false);
    }
}
