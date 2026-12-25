using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Alarms;

/// <summary>一条尚未关闭的报警（或历史记录读取视图）。</summary>
public sealed record AlarmIncidentDraft
{
    public long Id { get; init; }

    public required string Key { get; init; }

    public LineAlarmKind Kind { get; init; }

    public string Message { get; init; } = "";

    public DateTime RaisedAt { get; init; }

    public DateTime? LastOccurredAt { get; init; }

    public DateTime? AcknowledgedAt { get; init; }

    public string? AcknowledgedBy { get; init; }

    public DateTime? InvestigatingAt { get; init; }

    public string? InvestigatingBy { get; init; }

    /// <summary>条件恢复时间（沿用旧属性名，语义为 RecoveredAt）。</summary>
    public DateTime? ClearedAt { get; init; }

    public DateTime? SuppressedAt { get; init; }

    public string? SuppressedBy { get; init; }

    public string? SuppressReason { get; init; }

    public DateTime? SuppressedUntil { get; init; }

    public DateTime? EscalatedAt { get; init; }

    public string? EscalatedBy { get; init; }

    public string? EscalationReason { get; init; }

    public int EscalationLevel { get; init; }

    public DateTime? ClosedAt { get; init; }

    public string? ClosedBy { get; init; }

    public string? CloseReason { get; init; }

    /// <summary>同一报警去重记录累计发生次数；旧数据默认按 1 次显示。</summary>
    public int OccurrenceCount { get; init; } = 1;

    public string? DedupKey { get; init; }

    public DateTime? OccurrenceWindowStart { get; init; }

    public DateTime? OccurrenceWindowEnd { get; init; }

    public int? StationId { get; init; }

    public int? TagDefinitionId { get; init; }

    public string? RecipeCode { get; init; }

    public string? DeviceId { get; init; }

    public string? DeviceState { get; init; }

    public string? RawValue { get; init; }

    public AlarmSeverity Severity { get; init; } = AlarmSeverity.Info;

    public string? CollectRecordMonthKey { get; init; }

    public long? CollectRecordId { get; init; }

    public long? QualityIncidentId { get; init; }

    public long? ParentIncidentId { get; init; }

    public long? RootIncidentId { get; init; }

    public bool IsRootCause { get; init; }

    public string? ClusterKey { get; init; }

    public long? StormId { get; init; }

    public DateTime? AutoResumedAt { get; init; }

    public int EvidenceCount { get; init; }

    /// <summary>响应时长（首次接手减去首次发生）。</summary>
    public TimeSpan? ResponseDuration => AcknowledgedAt is { } ack && ack >= RaisedAt ? ack - RaisedAt : null;

    /// <summary>恢复时长（条件恢复或关闭减去首次发生）。</summary>
    public TimeSpan? RecoveryDuration => (ClearedAt ?? (IsClosed ? ClosedAt : null)) is { } end && end >= RaisedAt
        ? end - RaisedAt
        : null;

    /// <summary>
    /// 显式落库的生命周期状态；旧测试/旧数据未提供时按时间戳兼容推导，
    /// 保证非新代码构造的草稿仍然得到合理状态。
    /// </summary>
    public AlarmIncidentState? ExplicitStatus { get; init; }

    public AlarmIncidentState Status => ExplicitStatus ?? DeriveLegacyStatus();

    /// <summary>仍需要有人接手：已发生/已升级，或条件已恢复但尚未有人接手。</summary>
    public bool NeedsOwner => Status switch
    {
        AlarmIncidentState.Raised or AlarmIncidentState.Escalated => true,
        AlarmIncidentState.Recovered => AcknowledgedAt is null,
        _ => false
    };

    /// <summary>报警条件仍在持续（恢复、关闭、抑制后为 false）。</summary>
    public bool StillActive => Status is AlarmIncidentState.Raised
        or AlarmIncidentState.Acknowledged
        or AlarmIncidentState.Investigating
        or AlarmIncidentState.Escalated;

    public bool IsClosed => Status == AlarmIncidentState.Closed;

    public bool IsSuppressed => Status == AlarmIncidentState.Suppressed;

    private AlarmIncidentState DeriveLegacyStatus()
    {
        if (ClosedAt is not null) return AlarmIncidentState.Closed;
        if (SuppressedAt is not null) return AlarmIncidentState.Suppressed;
        if (EscalatedAt is not null && AcknowledgedAt is null && ClearedAt is null) return AlarmIncidentState.Escalated;
        if (ClearedAt is not null) return AlarmIncidentState.Recovered;
        if (AcknowledgedAt is not null) return AlarmIncidentState.Acknowledged;
        return AlarmIncidentState.Raised;
    }
}

/// <summary>接手结果。记录已经写下之后，审计失败单独带回。</summary>
public sealed class AlarmAckResult
{
    public bool Found { get; init; }

    public bool AlreadyTaken { get; init; }

    public string? TakenBy { get; init; }

    public string? AuditError { get; init; }

    public AlarmIncidentState? Status { get; init; }
}

/// <summary>批量接手结果：已接手条数、跳过条数与审计失败分开带回。</summary>
public sealed class AlarmBatchAckResult
{
    public int Taken { get; init; }

    public int AlreadyTaken { get; init; }

    public int Missing { get; init; }

    public string? AuditError { get; init; }
}

/// <summary>生命周期动作（处理、关闭、抑制、升级）结果。</summary>
public sealed class AlarmTransitionResult
{
    public bool Found { get; init; }

    public bool Changed { get; init; }

    public AlarmIncidentState? FromStatus { get; init; }

    public AlarmIncidentState? ToStatus { get; init; }

    public string? Message { get; init; }

    public string? AuditError { get; init; }
}

/// <summary>
/// 把这一轮仍在发生的异常并进尚未关闭的记录。
/// 同一条 Key 只留一条：条件还在就更新说法；条件消失就记下恢复时间（Recovered），但仍保留记录直到有人关闭。
/// 已经恢复并且已接手的记录不在待处理名单里，下一轮重新发生会新开一条或按去重策略合并。
/// </summary>
public static class AlarmIncidentRules
{
    public static IReadOnlyList<AlarmIncidentDraft> Merge(
        IReadOnlyList<AlarmIncidentDraft> open,
        IReadOnlyList<LineAlarm> active,
        DateTime now)
    {
        var byKey = open
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(item => item.RaisedAt).ThenByDescending(item => item.Id).First(),
                StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<AlarmIncidentDraft>();

        foreach (var alarm in active)
        {
            seen.Add(alarm.Key);
            if (byKey.TryGetValue(alarm.Key, out var existing))
            {
                if (existing.Status == AlarmIncidentState.Suppressed)
                {
                    if (existing.SuppressedUntil is { } until && until <= now)
                    {
                        var resumedStatus = existing.AcknowledgedAt is not null
                            ? AlarmIncidentState.Acknowledged
                            : AlarmIncidentState.Raised;
                        result.Add(existing with
                        {
                            Kind = alarm.Kind,
                            Message = alarm.Message,
                            ClearedAt = null,
                            AutoResumedAt = now,
                            ExplicitStatus = resumedStatus,
                            OccurrenceCount = Math.Max(1, existing.OccurrenceCount) + 1,
                            LastOccurredAt = now,
                            DeviceState = alarm.DeviceState ?? existing.DeviceState,
                            RawValue = alarm.RawValue ?? existing.RawValue
                        });
                    }
                    else
                    {
                        result.Add(existing with
                        {
                            Kind = alarm.Kind,
                            Message = alarm.Message,
                            OccurrenceCount = Math.Max(1, existing.OccurrenceCount) + 1,
                            LastOccurredAt = now,
                            DeviceState = alarm.DeviceState ?? existing.DeviceState,
                            RawValue = alarm.RawValue ?? existing.RawValue
                        });
                    }

                    continue;
                }

                var wasRecovered = existing.Status == AlarmIncidentState.Recovered;
                var reactivated = wasRecovered
                    ? existing with
                    {
                        Kind = alarm.Kind,
                        Message = alarm.Message,
                        ClearedAt = null,
                        ExplicitStatus = existing.AcknowledgedAt is not null
                            ? AlarmIncidentState.Acknowledged
                            : AlarmIncidentState.Raised,
                        OccurrenceCount = Math.Max(1, existing.OccurrenceCount) + 1,
                        LastOccurredAt = now,
                        DeviceState = alarm.DeviceState ?? existing.DeviceState,
                        RawValue = alarm.RawValue ?? existing.RawValue
                    }
                    : existing with
                    {
                        Kind = alarm.Kind,
                        Message = alarm.Message,
                        ClearedAt = null
                    };
                result.Add(reactivated);
            }
            else
            {
                result.Add(new AlarmIncidentDraft
                {
                    Key = alarm.Key,
                    Kind = alarm.Kind,
                    Message = alarm.Message,
                    RaisedAt = now,
                    LastOccurredAt = now,
                    Severity = AlarmDeduplicationRules.SeverityOf(alarm),
                    StationId = alarm.StationId,
                    TagDefinitionId = alarm.TagDefinitionId,
                    RecipeCode = alarm.RecipeCode,
                    DeviceId = alarm.DeviceId,
                    DeviceState = alarm.DeviceState,
                    RawValue = alarm.RawValue,
                    CollectRecordMonthKey = alarm.CollectRecordMonthKey,
                    CollectRecordId = alarm.CollectRecordId,
                    ExplicitStatus = AlarmIncidentState.Raised
                });
            }
        }

        foreach (var existing in byKey.Values)
        {
            if (seen.Contains(existing.Key))
            {
                continue;
            }

            if (LineAlarmKeys.StaysUntilAcknowledged(existing.Key) && existing.NeedsOwner)
            {
                result.Add(existing with { ClearedAt = null });
                continue;
            }

            if (existing.Status is AlarmIncidentState.Recovered or AlarmIncidentState.Closed)
            {
                result.Add(existing);
                continue;
            }

            if (existing.Status == AlarmIncidentState.Suppressed)
            {
                if (existing.SuppressedUntil is { } until && until <= now)
                {
                    result.Add(existing with
                    {
                        ClearedAt = existing.ClearedAt ?? now,
                        AutoResumedAt = now,
                        ExplicitStatus = AlarmIncidentState.Recovered
                    });
                }
                else
                {
                    result.Add(existing);
                }

                continue;
            }

            // 条件消失：记录恢复时间并进入 Recovered；关闭需要后续人工确认，不自动关闭。
            result.Add(existing with
            {
                ClearedAt = existing.ClearedAt ?? now,
                ExplicitStatus = AlarmIncidentState.Recovered
            });
        }

        return result
            .OrderBy(item => item.NeedsOwner ? 0 : 1)
            .ThenBy(item => item.RaisedAt)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .ToList();
    }
}
