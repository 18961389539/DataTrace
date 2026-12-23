using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Alarms;

/// <summary>
/// 报警去重策略。相同报警重复产生时按这份显式规则决定合并行为，
/// 避免“同一异常每轮轮询都新建一条”或“合并后丢失每次原始证据”。
/// </summary>
public sealed record AlarmDeduplicationPolicy(
    bool MergeDuplicates = true,
    TimeSpan? MergeWindow = null,
    bool IncrementOccurrenceCount = true,
    bool UpdateLastOccurredAt = true,
    bool KeepRawEvidence = true,
    bool RenotifyOnMerge = true,
    TimeSpan? RenotifyInterval = null)
{
    public static AlarmDeduplicationPolicy Default { get; } = new();

    /// <summary>业务时间窗长度，默认 5 分钟；相同指纹落在同一窗口内合并。</summary>
    public TimeSpan EffectiveMergeWindow
        => MergeWindow is { } window && window > TimeSpan.Zero ? window : TimeSpan.FromMinutes(5);

    public TimeSpan EffectiveRenotifyInterval
        => RenotifyInterval is { } interval && interval > TimeSpan.Zero ? interval : TimeSpan.FromMinutes(1);
}

/// <summary>业务时间窗：按窗口长度对齐的 [Start, End) 区间。</summary>
public readonly record struct AlarmDedupWindow(DateTime Start, DateTime End)
{
    public static AlarmDedupWindow For(DateTime now, TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "去重时间窗必须大于零。");
        }

        var startTicks = now.Ticks - (now.Ticks % window.Ticks);
        var start = new DateTime(startTicks, now.Kind);
        return new AlarmDedupWindow(start, start.Add(window));
    }
}

/// <summary>
/// 去重指纹：报警类型 + 工站 + 点位 + 配方 + 设备 + 业务时间窗。
/// 六个维度共同决定“是不是同一件重复报警”，缺省维度统一归一为空占位，避免 null 与空串分裂。
/// </summary>
public readonly record struct AlarmDedupSignature(
    LineAlarmKind Kind,
    int StationId,
    int? TagDefinitionId,
    string RecipeCode,
    string DeviceId,
    DateTime WindowStart,
    DateTime WindowEnd)
{
    public string Key => string.Join('|',
        Kind.ToString(),
        StationId.ToString(CultureInfo.InvariantCulture),
        TagDefinitionId?.ToString(CultureInfo.InvariantCulture) ?? "-",
        Normalize(RecipeCode),
        Normalize(DeviceId),
        WindowStart.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));

    private static string Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();
}

/// <summary>去重合并的结果说明，供存储层落库与测试断言。</summary>
public sealed record AlarmDedupMergeResult(
    AlarmIncidentDraft Incident,
    bool Merged,
    bool OccurrenceCountIncremented,
    bool LastOccurredAtUpdated,
    bool EvidenceKept,
    bool RenotifyOperator,
    string DedupKey);

/// <summary>
/// 报警去重纯函数：解析指纹、判断窗口、合并重复发生并给出重新通知决策。
/// 不执行 IO，由存储层（RaiseAsync/ApplyAsync）调用。
/// </summary>
public static class AlarmDeduplicationRules
{
    public static AlarmDedupSignature ResolveSignature(
        LineAlarm alarm,
        DateTime now,
        AlarmDeduplicationPolicy? policy = null,
        string? recipeCode = null,
        string? deviceId = null)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        policy ??= AlarmDeduplicationPolicy.Default;
        var window = AlarmDedupWindow.For(now, policy.EffectiveMergeWindow);
        var stationId = alarm.StationId ?? LineAlarmStation.IdOf(alarm.Key, alarm.Kind);
        var tagId = alarm.TagDefinitionId ?? ParseTagId(alarm.Key);
        return new AlarmDedupSignature(
            alarm.Kind,
            stationId > 0 ? stationId : 0,
            tagId,
            alarm.RecipeCode ?? recipeCode ?? "",
            alarm.DeviceId ?? deviceId ?? "",
            window.Start,
            window.End);
    }

    /// <summary>补齐报警的现场上下文，供去重指纹与生命周期审计使用。</summary>
    public static LineAlarm Enrich(
        LineAlarm alarm,
        int? stationId = null,
        int? tagDefinitionId = null,
        string? recipeCode = null,
        string? deviceId = null,
        string? deviceState = null,
        AlarmSeverity? severity = null)
        => alarm with
        {
            StationId = alarm.StationId ?? (stationId is > 0 ? stationId : null),
            TagDefinitionId = alarm.TagDefinitionId ?? (tagDefinitionId is > 0 ? tagDefinitionId : null),
            RecipeCode = alarm.RecipeCode ?? recipeCode,
            DeviceId = alarm.DeviceId ?? deviceId,
            DeviceState = alarm.DeviceState ?? deviceState,
            Severity = alarm.Severity ?? severity ?? AlarmSeverityRules.ForKind(alarm.Kind)
        };

    public static AlarmSeverity SeverityOf(LineAlarm alarm)
        => alarm.Severity ?? AlarmSeverityRules.ForKind(alarm.Kind);

    /// <summary>
    /// 把一次重复发生合并进已有草稿。指纹仍在同一窗口且策略允许合并时：
    /// 按策略增加发生次数、更新最后发生时间、保留原始证据标记，并决定是否重新通知操作员。
    /// </summary>
    public static AlarmDedupMergeResult MergeDuplicate(
        AlarmIncidentDraft existing,
        LineAlarm alarm,
        DateTime now,
        AlarmDeduplicationPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(alarm);
        policy ??= AlarmDeduplicationPolicy.Default;
        var signature = ResolveSignature(alarm, now, policy);
        var merge = policy.MergeDuplicates
                    && SameIdentity(existing, signature)
                    && IsWithinWindow(existing, signature, policy);
        if (!merge)
        {
            return new AlarmDedupMergeResult(existing, false, false, false, false, false, signature.Key);
        }

        var count = policy.IncrementOccurrenceCount
            ? Math.Max(1, existing.OccurrenceCount) + 1
            : Math.Max(1, existing.OccurrenceCount);
        var updated = existing with
        {
            Kind = alarm.Kind,
            Message = alarm.Message,
            OccurrenceCount = count,
            LastOccurredAt = policy.UpdateLastOccurredAt ? now : existing.LastOccurredAt,
            Severity = alarm.Severity ?? existing.Severity,
            DedupKey = signature.Key,
            OccurrenceWindowStart = signature.WindowStart,
            OccurrenceWindowEnd = signature.WindowEnd,
            DeviceState = alarm.DeviceState ?? existing.DeviceState,
            RawValue = alarm.RawValue ?? existing.RawValue,
            CollectRecordMonthKey = alarm.CollectRecordMonthKey ?? existing.CollectRecordMonthKey,
            CollectRecordId = alarm.CollectRecordId ?? existing.CollectRecordId
        };
        return new AlarmDedupMergeResult(
            updated,
            Merged: true,
            OccurrenceCountIncremented: policy.IncrementOccurrenceCount,
            LastOccurredAtUpdated: policy.UpdateLastOccurredAt,
            EvidenceKept: policy.KeepRawEvidence,
            RenotifyOperator: policy.RenotifyOnMerge && ShouldRenotify(existing),
            DedupKey: signature.Key);
    }

    /// <summary>已有记录是否仍处在同一业务时间窗（未跨窗）。</summary>
    public static bool IsWithinWindow(
        AlarmIncidentDraft existing,
        AlarmDedupSignature incoming,
        AlarmDeduplicationPolicy? policy = null)
    {
        policy ??= AlarmDeduplicationPolicy.Default;
        if (existing.OccurrenceWindowStart is { } start
            && existing.OccurrenceWindowEnd is { } end
            && start == incoming.WindowStart
            && end == incoming.WindowEnd)
        {
            return true;
        }

        if (existing.OccurrenceWindowStart is null)
        {
            // 旧数据没有窗口：以最后发生（或首次发生）时间按同一规则对齐窗口比较。
            var anchor = existing.LastOccurredAt ?? existing.RaisedAt;
            return AlarmDedupWindow.For(anchor, policy.EffectiveMergeWindow).Start == incoming.WindowStart;
        }

        return false;
    }

    /// <summary>
    /// 六维指纹必须一致：报警类型 + 工站 + 点位 + 配方 + 设备 + 时间窗。
    /// 新数据直接比较落库的 DedupKey；旧数据没有指纹时，仅比较已留存的维度，缺省维度按同 Key 兼容。
    /// </summary>
    private static bool SameIdentity(AlarmIncidentDraft existing, AlarmDedupSignature incoming)
    {
        if (!string.IsNullOrWhiteSpace(existing.DedupKey))
        {
            return string.Equals(existing.DedupKey, incoming.Key, StringComparison.Ordinal);
        }

        if (existing.Kind != incoming.Kind)
        {
            return false;
        }

        if (existing.StationId is > 0 && existing.StationId.Value != incoming.StationId)
        {
            return false;
        }

        if (existing.TagDefinitionId is > 0 && existing.TagDefinitionId != incoming.TagDefinitionId)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(existing.RecipeCode)
            && !string.Equals(existing.RecipeCode.Trim(), Normalize(incoming.RecipeCode), StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(existing.DeviceId)
            && !string.Equals(existing.DeviceId.Trim(), Normalize(incoming.DeviceId), StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

    private static bool ShouldRenotify(AlarmIncidentDraft existing)
        => existing.AcknowledgedAt is null || existing.Status is AlarmIncidentState.Recovered;

    private static int? ParseTagId(string key)
    {
        var parts = (key ?? "").Split(':');
        if (parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tagId) && tagId > 0)
        {
            return tagId;
        }

        return null;
    }
}

/// <summary>报警类型 → 默认严重度。显式设置的严重度优先。</summary>
public static class AlarmSeverityRules
{
    public static AlarmSeverity ForKind(LineAlarmKind kind) => kind switch
    {
        LineAlarmKind.HeartbeatStale or LineAlarmKind.StationFault or LineAlarmKind.DiskLow
            or LineAlarmKind.CustomDevice or LineAlarmKind.CollectionOverdue
            or LineAlarmKind.MemoryHold or LineAlarmKind.DualStorageFailure => AlarmSeverity.Critical,
        LineAlarmKind.ConsecutiveNg or LineAlarmKind.ConsecutiveProcess or LineAlarmKind.MesBacklog
            or LineAlarmKind.SpoolBacklog or LineAlarmKind.OpenSession or LineAlarmKind.SessionSuperseded
            or LineAlarmKind.ProcessDrift or LineAlarmKind.ConsecutiveWarning
            or LineAlarmKind.QueueBacklog => AlarmSeverity.High,
        _ => AlarmSeverity.Info
    };
}
