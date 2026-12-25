using DataTrace.Domain.Enums;

namespace DataTrace.Application.Alarms;

/// <summary>报警风暴控制策略：同一工站短时间大量报警时聚合、识别根因、抑制派生重复。</summary>
public sealed record AlarmStormPolicy(
    int ThresholdCount = 4,
    TimeSpan? Window = null,
    TimeSpan? RecoveryQuietPeriod = null,
    bool SuppressDerivedDuringStorm = true,
    bool ReduceNoiseInMaintenance = true,
    int MaintenanceNoiseThreshold = 2)
{
    public static AlarmStormPolicy Default { get; } = new();

    public TimeSpan EffectiveWindow => Window is { } w && w > TimeSpan.Zero ? w : TimeSpan.FromSeconds(30);

    public TimeSpan EffectiveQuietPeriod => RecoveryQuietPeriod is { } q && q > TimeSpan.Zero ? q : TimeSpan.FromMinutes(1);

    /// <summary>根因报警优先级：越小越可能是根因。</summary>
    public static int RootCausePriority(LineAlarmKind kind) => kind switch
    {
        LineAlarmKind.HeartbeatStale => 0,
        LineAlarmKind.StationFault => 1,
        LineAlarmKind.CollectionOverdue => 2,
        LineAlarmKind.QueueBacklog => 3,
        LineAlarmKind.CustomDevice => 4,
        _ => 100
    };
}

public enum AlarmStormAction
{
    /// <summary>正常记录，不聚合也不抑制。</summary>
    Record = 0,

    /// <summary>并入已打开的报警风暴，作为根因或派生证据。</summary>
    MergeIntoStorm = 1,

    /// <summary>与风暴内已有报警重复，仅累积次数。</summary>
    SuppressDuplicate = 2,

    /// <summary>维护模式下自动降噪：保留原始记录，但不响铃/不重新通知。</summary>
    ReduceNoiseMaintenance = 3
}

/// <summary>单条报警经风暴控制后的处置决策。</summary>
public sealed record AlarmStormDecision(
    AlarmStormAction Action,
    long? StormId,
    bool IsRootCause,
    bool KeepRawRecord,
    bool NotifyOperator,
    string? RootCauseKey,
    string Reason);

/// <summary>风暴聚合期间保留的一条原始报警证据。</summary>
public sealed record AlarmStormMember(
    string Key,
    LineAlarmKind Kind,
    string Message,
    DateTime OccurredAt,
    bool IsRootCause,
    bool Suppressed);

/// <summary>报警风暴结束后的汇总记录。</summary>
public sealed record AlarmStormSummary(
    long StormId,
    int? StationId,
    string RootCauseKey,
    LineAlarmKind RootCauseKind,
    string RootCauseMessage,
    DateTime StartedAt,
    DateTime EndedAt,
    int TotalCount,
    int DistinctKinds,
    int SuppressedDuplicateCount,
    bool UnderMaintenance,
    string Summary)
{
    public string Describe()
        => $"工站 {(StationId?.ToString() ?? "-")} 报警风暴：根因 {RootCauseMessage}（{RootCauseKind}），" +
           $"共 {TotalCount} 条/去重抑制 {SuppressedDuplicateCount} 条" +
           $"{(UnderMaintenance ? "（维护模式降噪）" : "")}";
}

/// <summary>
/// 报警风暴协调器（进程内）：按工站维护滑动窗口，自动识别根因与派生报警，
/// 风暴结束静默期后产出汇总记录。线程安全。
/// </summary>
public sealed class AlarmStormCoordinator
{
    private sealed class StormState
    {
        public long Id;
        public int StationId;
        public DateTime StartedAt;
        public DateTime LastOccurredAt;
        public readonly List<AlarmStormMember> Members = [];
        public readonly HashSet<string> MemberKeys = new(StringComparer.Ordinal);
        public int TotalCount;
        public int SuppressedCount;
        public bool UnderMaintenance;
        public LineAlarmKind RootCauseKind;
        public string RootCauseKey = "";
        public string RootCauseMessage = "";
    }

    private sealed class StationWindow
    {
        public readonly Queue<(string Key, LineAlarmKind Kind, DateTime At)> Recent = [];
    }

    private readonly object _gate = new();
    private readonly AlarmStormPolicy _policy;
    private readonly Dictionary<int, StormState> _active = [];
    private readonly Dictionary<int, StationWindow> _windows = [];
    private long _nextStormId = 1;

    public AlarmStormCoordinator(AlarmStormPolicy? policy = null)
    {
        _policy = policy ?? AlarmStormPolicy.Default;
    }

    public AlarmStormDecision Observe(LineAlarm alarm, DateTime now, bool maintenanceMode = false)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        lock (_gate)
        {
            var stationId = alarm.StationId ?? LineAlarmStation.IdOf(alarm.Key, alarm.Kind);
            if (stationId <= 0)
            {
                stationId = 0;
            }

            var window = GetWindow(stationId, now);
            var recentKeys = window.Recent.Where(x => x.Key == alarm.Key).ToList();

            if (_active.TryGetValue(stationId, out var storm))
            {
                if (now - storm.LastOccurredAt > _policy.EffectiveWindow + _policy.EffectiveQuietPeriod)
                {
                    // 上一次风暴早已静默，这里直接结算并开启新风暴。
                    storm = null;
                }
            }

            if (storm is null)
            {
                window.Recent.Enqueue((alarm.Key, alarm.Kind, now));
                Prune(window, now);
                var threshold = maintenanceMode && _policy.ReduceNoiseInMaintenance
                    ? Math.Max(1, _policy.MaintenanceNoiseThreshold)
                    : Math.Max(2, _policy.ThresholdCount);
                if (window.Recent.Count < threshold)
                {
                    if (maintenanceMode && _policy.ReduceNoiseInMaintenance)
                    {
                        return new AlarmStormDecision(
                            AlarmStormAction.ReduceNoiseMaintenance,
                            null,
                            AlarmStormPolicy.RootCausePriority(alarm.Kind) < 100,
                            KeepRawRecord: true,
                            NotifyOperator: false,
                            null,
                            "维护模式下保持原始记录但不通知");
                    }

                    return new AlarmStormDecision(AlarmStormAction.Record, null,
                        AlarmStormPolicy.RootCausePriority(alarm.Kind) < 100,
                        KeepRawRecord: true, NotifyOperator: true, null, "常规报警");
                }

                storm = OpenStorm(stationId, alarm, now, maintenanceMode);
                return new AlarmStormDecision(
                    AlarmStormAction.MergeIntoStorm,
                    storm.Id,
                    storm.RootCauseKey == alarm.Key,
                    KeepRawRecord: true,
                    NotifyOperator: !maintenanceMode || !_policy.ReduceNoiseInMaintenance,
                    storm.RootCauseKey,
                    $"同一工站 {_policy.EffectiveWindow.TotalSeconds:0} 秒内达到 {threshold} 条报警，聚合为风暴");
            }

            storm.LastOccurredAt = now;
            storm.TotalCount++;
            storm.UnderMaintenance |= maintenanceMode;

            if (storm.MemberKeys.Contains(alarm.Key) || recentKeys.Count > 0)
            {
                storm.SuppressedCount++;
                return new AlarmStormDecision(
                    AlarmStormAction.SuppressDuplicate,
                    storm.Id,
                    false,
                    KeepRawRecord: true,
                    NotifyOperator: false,
                    storm.RootCauseKey,
                    "重复派生报警已被风暴聚合抑制");
            }

            if (_policy.SuppressDerivedDuringStorm && AlarmStormPolicy.RootCausePriority(alarm.Kind) >= 100)
            {
                storm.Members.Add(new AlarmStormMember(alarm.Key, alarm.Kind, alarm.Message, now, false, true));
                storm.MemberKeys.Add(alarm.Key);
                storm.SuppressedCount++;
                window.Recent.Enqueue((alarm.Key, alarm.Kind, now));
                return new AlarmStormDecision(
                    AlarmStormAction.SuppressDuplicate,
                    storm.Id,
                    false,
                    KeepRawRecord: true,
                    NotifyOperator: false,
                    storm.RootCauseKey,
                    "风暴期间派生报警抑制");
            }

            storm.Members.Add(new AlarmStormMember(alarm.Key, alarm.Kind, alarm.Message, now, false, false));
            storm.MemberKeys.Add(alarm.Key);
            window.Recent.Enqueue((alarm.Key, alarm.Kind, now));
            if (AlarmStormPolicy.RootCausePriority(alarm.Kind) < AlarmStormPolicy.RootCausePriority(storm.RootCauseKind))
            {
                storm.RootCauseKind = alarm.Kind;
                storm.RootCauseKey = alarm.Key;
                storm.RootCauseMessage = alarm.Message;
            }

            return new AlarmStormDecision(
                AlarmStormAction.MergeIntoStorm,
                storm.Id,
                false,
                KeepRawRecord: true,
                NotifyOperator: !maintenanceMode && !storm.UnderMaintenance,
                storm.RootCauseKey,
                "并入已有报警风暴");
        }
    }

    /// <summary>检查超时静默的风暴并生成汇总记录；调用方按节拍调用。</summary>
    public IReadOnlyList<AlarmStormSummary> CollectEndedStorms(DateTime now)
    {
        lock (_gate)
        {
            var ended = new List<AlarmStormSummary>();
            foreach (var pair in _active.ToList())
            {
                if (now - pair.Value.LastOccurredAt < _policy.EffectiveQuietPeriod)
                {
                    continue;
                }

                ended.Add(ToSummary(pair.Value, now));
                _active.Remove(pair.Key);
            }

            return ended;
        }
    }

    public IReadOnlyList<AlarmStormSummary> ActiveStorms()
    {
        lock (_gate)
        {
            return _active.Values.Select(x => ToSummary(x, x.LastOccurredAt)).ToList();
        }
    }

    private StormState OpenStorm(int stationId, LineAlarm alarm, DateTime now, bool maintenanceMode)
    {
        var window = _windows[stationId];
        var members = window.Recent.Select(x => new AlarmStormMember(x.Key, x.Kind, "", x.At, false, false)).ToList();
        var root = members.OrderBy(m => AlarmStormPolicy.RootCausePriority(m.Kind)).First();
        var storm = new StormState
        {
            Id = _nextStormId++,
            StationId = stationId,
            StartedAt = members.Min(m => m.OccurredAt),
            LastOccurredAt = now,
            TotalCount = members.Count,
            UnderMaintenance = maintenanceMode,
            RootCauseKind = alarm.Kind,
            RootCauseKey = alarm.Key,
            RootCauseMessage = alarm.Message
        };
        foreach (var member in members)
        {
            storm.Members.Add(member with { IsRootCause = member.Key == root.Key });
            storm.MemberKeys.Add(member.Key);
        }

        if (AlarmStormPolicy.RootCausePriority(alarm.Kind) < AlarmStormPolicy.RootCausePriority(storm.RootCauseKind)
            || root.Kind == storm.RootCauseKind)
        {
            storm.RootCauseKind = alarm.Kind;
            storm.RootCauseKey = alarm.Key;
            storm.RootCauseMessage = alarm.Message;
        }
        else
        {
            storm.RootCauseKind = root.Kind;
            storm.RootCauseKey = root.Key;
            storm.RootCauseMessage = members.First(m => m.Key == root.Key).Message;
        }

        _active[stationId] = storm;
        return storm;
    }

    private StationWindow GetWindow(int stationId, DateTime now)
    {
        if (!_windows.TryGetValue(stationId, out var window))
        {
            window = new StationWindow();
            _windows[stationId] = window;
        }

        Prune(window, now);
        return window;
    }

    private void Prune(StationWindow window, DateTime now)
    {
        while (window.Recent.Count > 0 && now - window.Recent.Peek().At > _policy.EffectiveWindow)
        {
            window.Recent.Dequeue();
        }
    }

    private static AlarmStormSummary ToSummary(StormState storm, DateTime endedAt)
    {
        var distinctKinds = storm.Members.Select(m => m.Kind).Distinct().Count();
        var summary = new AlarmStormSummary(
            storm.Id,
            storm.StationId == 0 ? null : storm.StationId,
            storm.RootCauseKey,
            storm.RootCauseKind,
            storm.RootCauseMessage,
            storm.StartedAt,
            endedAt,
            storm.TotalCount,
            distinctKinds,
            storm.SuppressedCount,
            storm.UnderMaintenance,
            "");
        return summary with { Summary = summary.Describe() };
    }
}

public enum AlarmEscalationActionKind
{
    RemindOperator = 0,
    NotifyEngineer = 1,
    NotifyAdministrator = 2,
    CreateQualityIncident = 3
}

public sealed record AlarmEscalationStep(TimeSpan After, AlarmEscalationActionKind Action, string NotifyRole);

/// <summary>报警升级策略：按严重度和持续时间自动升级，重复超阈值创建质量异常。</summary>
public sealed record AlarmEscalationPolicy(
    IReadOnlyList<AlarmEscalationStep>? Steps = null,
    int RepeatThresholdForQualityIncident = 3,
    bool CreateQualityIncidentOnRepeat = true)
{
    public static AlarmEscalationPolicy Default { get; } = new();

    public IReadOnlyList<AlarmEscalationStep> EffectiveSteps => Steps is { Count: > 0 }
        ? Steps
        : [
            new AlarmEscalationStep(TimeSpan.FromMinutes(1), AlarmEscalationActionKind.RemindOperator, "Operator"),
            new AlarmEscalationStep(TimeSpan.FromMinutes(5), AlarmEscalationActionKind.NotifyEngineer, "Engineer"),
            new AlarmEscalationStep(TimeSpan.FromMinutes(15), AlarmEscalationActionKind.NotifyAdministrator, "Administrator")
        ];
}

public sealed record AlarmEscalationInput(
    long IncidentId,
    AlarmSeverity Severity,
    AlarmIncidentState Status,
    DateTime RaisedAt,
    DateTime? AcknowledgedAt,
    DateTime? RecoveredAt,
    DateTime? ClosedAt,
    int OccurrenceCount,
    int LastEscalationLevel,
    DateTime Now);

public sealed record AlarmEscalationDecision(
    bool ShouldEscalate,
    int TargetLevel,
    AlarmEscalationActionKind? Action,
    string? NotifyRole,
    bool CreateQualityIncident,
    string Reason);

/// <summary>报警升级判定纯函数。</summary>
public static class AlarmEscalationRules
{
    public static AlarmEscalationDecision Evaluate(
        AlarmEscalationInput input,
        AlarmEscalationPolicy? policy = null)
    {
        policy ??= AlarmEscalationPolicy.Default;
        if (input.Status is AlarmIncidentState.Closed or AlarmIncidentState.Recovered)
        {
            return new AlarmEscalationDecision(false, input.LastEscalationLevel, null, null, false, "报警已恢复或关闭，不再升级");
        }

        if (policy.CreateQualityIncidentOnRepeat
            && input.OccurrenceCount >= policy.RepeatThresholdForQualityIncident
            && input.LastEscalationLevel < 90)
        {
            return new AlarmEscalationDecision(
                true,
                90,
                AlarmEscalationActionKind.CreateQualityIncident,
                "Quality",
                true,
                $"报警重复出现 {input.OccurrenceCount} 次，达到阈值 {policy.RepeatThresholdForQualityIncident}，创建质量异常");
        }

        if (input.Status == AlarmIncidentState.Suppressed)
        {
            return new AlarmEscalationDecision(false, input.LastEscalationLevel, null, null, false, "报警已抑制");
        }

        var elapsed = input.Now - input.RaisedAt;
        // 已接手后从接手下一次处理计时：接手不等于处理完成。
        var reference = input.AcknowledgedAt ?? input.RaisedAt;
        var pending = input.Now - reference;

        var crossed = policy.EffectiveSteps
            .Select((step, index) => (step, level: index + 1))
            .Where(x => (x.step.Action == AlarmEscalationActionKind.RemindOperator ? elapsed : pending) >= x.step.After)
            .OrderByDescending(x => x.level)
            .FirstOrDefault();

        if (crossed.step is null || crossed.level <= input.LastEscalationLevel)
        {
            // 未接手满 5 分钟通知工程师，即使已经提醒过操作员。
            if (input.AcknowledgedAt is null && pending >= TimeSpan.FromMinutes(5) && input.LastEscalationLevel < 2)
            {
                return new AlarmEscalationDecision(
                    true, 2, AlarmEscalationActionKind.NotifyEngineer, "Engineer", false,
                    "报警 5 分钟未接手，通知工程师");
            }

            if (input.AcknowledgedAt is null && pending >= TimeSpan.FromMinutes(15) && input.LastEscalationLevel < 3)
            {
                return new AlarmEscalationDecision(
                    true, 3, AlarmEscalationActionKind.NotifyAdministrator, "Administrator", false,
                    "报警 15 分钟未接手，通知管理员");
            }

            return new AlarmEscalationDecision(false, input.LastEscalationLevel, null, null, false, "未达到下一升级条件");
        }

        return new AlarmEscalationDecision(
            true,
            crossed.level,
            crossed.step.Action,
            crossed.step.NotifyRole,
            false,
            $"报警持续 {elapsed.TotalMinutes:0.#} 分钟，升级为 {crossed.step.Action}");
    }
}

/// <summary>计划维护窗口：窗口内报警保留原始记录但自动降噪。</summary>
public sealed record AlarmMaintenanceWindow(
    long Id,
    int? StationId,
    DateTime StartsAt,
    DateTime EndsAt,
    string Reason,
    string ApprovedBy,
    bool Enabled = true)
{
    public bool IsActive(DateTime now)
        => Enabled && now >= StartsAt && now <= EndsAt;

    public bool Covers(LineAlarm alarm)
        => StationId is null || alarm.StationId == StationId;
}

/// <summary>临时屏蔽：带原因、审批人与自动过期时间；屏蔽期间原始报警记录必须保留。</summary>
public sealed record AlarmTemporarySuppression(
    long Id,
    string AlarmKey,
    int? StationId,
    DateTime StartsAt,
    DateTime ExpiresAt,
    string Reason,
    string ApprovedBy,
    bool AutoExpire = true,
    bool KeepRawRecord = true)
{
    public bool IsActive(DateTime now)
        => now >= StartsAt && (!AutoExpire || now < ExpiresAt);

    public bool Matches(LineAlarm alarm)
        => string.Equals(alarm.Key, AlarmKey, StringComparison.Ordinal)
           && (StationId is null || alarm.StationId == StationId);
}

/// <summary>报警降噪/屏蔽评估结果；原始记录始终保留，任何情况下都不删除证据。</summary>
public sealed record AlarmNoiseSuppressionDecision(
    bool SuppressNotification,
    bool KeepRawRecord,
    string Reason,
    string? ApprovedBy,
    DateTime? ExpiresAt);

/// <summary>维护窗口与临时屏蔽登记表：自动过期、保留审批链，绝不静默删除原始报警。</summary>
public sealed class AlarmSuppressionRegistry
{
    private readonly List<AlarmMaintenanceWindow> _windows = [];
    private readonly List<AlarmTemporarySuppression> _suppressions = [];
    private long _nextId = 1;

    public AlarmMaintenanceWindow AddMaintenanceWindow(
        int? stationId,
        DateTime startsAt,
        DateTime endsAt,
        string reason,
        string approvedBy)
    {
        if (endsAt <= startsAt)
        {
            throw new ArgumentException("维护窗口结束时间必须晚于开始时间。", nameof(endsAt));
        }

        if (string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(approvedBy))
        {
            throw new ArgumentException("维护窗口必须填写原因与审批人。");
        }

        var window = new AlarmMaintenanceWindow(_nextId++, stationId, startsAt, endsAt, reason.Trim(), approvedBy.Trim());
        _windows.Add(window);
        return window;
    }

    public AlarmTemporarySuppression AddSuppression(
        string alarmKey,
        int? stationId,
        DateTime startsAt,
        DateTime expiresAt,
        string reason,
        string approvedBy)
    {
        if (string.IsNullOrWhiteSpace(alarmKey))
        {
            throw new ArgumentException("临时屏蔽必须指定报警 Key。", nameof(alarmKey));
        }

        if (expiresAt <= startsAt)
        {
            throw new ArgumentException("临时屏蔽过期时间必须晚于开始时间。", nameof(expiresAt));
        }

        if (string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(approvedBy))
        {
            throw new ArgumentException("临时屏蔽必须填写原因与审批人。");
        }

        var suppression = new AlarmTemporarySuppression(
            _nextId++, alarmKey.Trim(), stationId, startsAt, expiresAt, reason.Trim(), approvedBy.Trim());
        _suppressions.Add(suppression);
        return suppression;
    }

    public bool IsInMaintenance(LineAlarm alarm, DateTime now)
        => _windows.Any(w => w.IsActive(now) && w.Covers(alarm));

    public IReadOnlyList<AlarmMaintenanceWindow> ActiveWindows(DateTime now)
        => _windows.Where(w => w.IsActive(now)).ToList();

    public IReadOnlyList<AlarmTemporarySuppression> ActiveSuppressions(DateTime now)
        => _suppressions.Where(s => s.IsActive(now)).ToList();

    /// <summary>过期屏蔽项仍保留在审计列表里，只是不再生效。</summary>
    public IReadOnlyList<AlarmTemporarySuppression> AllSuppressions() => _suppressions.ToList();

    public AlarmNoiseSuppressionDecision Evaluate(LineAlarm alarm, DateTime now)
    {
        var suppression = _suppressions.FirstOrDefault(s => s.IsActive(now) && s.Matches(alarm));
        if (suppression is not null)
        {
            return new AlarmNoiseSuppressionDecision(
                true, true, $"临时屏蔽：{suppression.Reason}", suppression.ApprovedBy,
                suppression.AutoExpire ? suppression.ExpiresAt : null);
        }

        var window = _windows.FirstOrDefault(w => w.IsActive(now) && w.Covers(alarm));
        if (window is not null)
        {
            return new AlarmNoiseSuppressionDecision(
                true, true, $"计划维护窗口：{window.Reason}", window.ApprovedBy, window.EndsAt);
        }

        return new AlarmNoiseSuppressionDecision(false, true, "", null, null);
    }
}

/// <summary>报警分析报表的输入行。</summary>
public sealed record AlarmAnalyticsRecord(
    long Id,
    string Kind,
    int? StationId,
    string? StationCode,
    string Message,
    DateTime RaisedAt,
    DateTime? AcknowledgedAt,
    DateTime? RecoveredAt,
    DateTime? ClosedAt,
    AlarmIncidentState Status,
    int OccurrenceCount = 1,
    bool CausedLineStop = false,
    string? CloseReason = null,
    string? LineName = null,
    bool IsRootCause = false,
    long? RootIncidentId = null);

public sealed record AlarmStationParetoItem(
    string Station,
    int Count,
    double Share,
    double CumulativeShare);

public sealed record AlarmCloseReasonStat(
    string Reason,
    int Count,
    double Share);

public sealed record AlarmStationRankingItem(
    int? StationId,
    string Station,
    int TotalCount,
    int ActiveCount,
    int RepeatedCount,
    double Share,
    double CumulativeShare);

public sealed record AlarmLineRankingItem(
    string LineName,
    int TotalCount,
    int ActiveCount,
    int RepeatedCount,
    double Share);

public sealed record AlarmStormTimelineNode(
    long IncidentId,
    string Key,
    LineAlarmKind Kind,
    string Message,
    DateTime OccurredAt,
    AlarmIncidentState Status,
    bool IsRootCause,
    long? RootIncidentId,
    int OccurrenceCount);

public sealed record AlarmStormTimelineEntry(
    long StormId,
    string ClusterKey,
    int? StationId,
    string? StationCode,
    string RootCauseKey,
    LineAlarmKind RootCauseKind,
    string RootCauseMessage,
    DateTime StartedAt,
    DateTime EndedAt,
    int TotalIncidents,
    int TotalOccurrences,
    int DependentCount,
    bool StillActive,
    IReadOnlyList<AlarmStormTimelineNode> Nodes);

public sealed record AlarmAnalyticsReport(
    int TotalAlarms,
    int OpenAlarms,
    int UnacknowledgedAlarms,
    double AverageAcknowledgeMinutes,
    double AverageRecoveryMinutes,
    IReadOnlyList<(string Alarm, int Count)> TopRepeated,
    IReadOnlyList<AlarmStationParetoItem> StationPareto,
    double TotalLineStopHours,
    IReadOnlyDictionary<string, int> CountBySeverity,
    int RecoveredAlarms = 0,
    int RepeatedAlarmCount = 0,
    int AckSampleCount = 0,
    int RecoverySampleCount = 0,
    IReadOnlyList<AlarmCloseReasonStat>? CloseReasons = null,
    IReadOnlyList<AlarmStationRankingItem>? StationRankings = null,
    IReadOnlyList<AlarmLineRankingItem>? LineRankings = null);

/// <summary>报警分析报表计算：次数、持续时间、接手/恢复平均时间、未处理数、重复 Top、关闭原因、工站/产线排行榜与停线时长。</summary>
public static class AlarmAnalyticsCalculator
{
    public static AlarmAnalyticsReport Analyze(IEnumerable<AlarmAnalyticsRecord> records, int top = 5)
    {
        var list = records?.Where(x => x is not null).ToList() ?? [];
        var ackMinutes = list
            .Where(x => x.AcknowledgedAt is not null && x.AcknowledgedAt >= x.RaisedAt)
            .Select(x => (x.AcknowledgedAt!.Value - x.RaisedAt).TotalMinutes)
            .ToList();
        var recovery = list
            .Select(x => (end: x.RecoveredAt ?? (x.Status == AlarmIncidentState.Closed ? x.ClosedAt : null), raised: x.RaisedAt))
            .Where(x => x.end is not null && x.end >= x.raised)
            .Select(x => (x.end!.Value - x.raised).TotalMinutes)
            .ToList();

        // 已恢复（Recovered）与已关闭（Closed）均不计入当前未解除故障。
        var open = list.Count(x => x.Status is not (AlarmIncidentState.Closed or AlarmIncidentState.Recovered));
        var recoveredCount = list.Count(x => x.Status == AlarmIncidentState.Recovered);
        var unacked = list.Count(x => x.AcknowledgedAt is null && x.Status is not (AlarmIncidentState.Closed or AlarmIncidentState.Recovered));

        var repeated = list
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Message) ? x.Kind : x.Message, StringComparer.Ordinal)
            .Select(g => (Alarm: g.Key, Count: g.Sum(x => Math.Max(1, x.OccurrenceCount))))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Alarm, StringComparer.Ordinal)
            .Take(Math.Max(1, top))
            .ToList();

        var total = list.Sum(x => Math.Max(1, x.OccurrenceCount));
        var repeatedAlarmCount = list.Sum(x => Math.Max(0, Math.Max(1, x.OccurrenceCount) - 1));

        var byStation = list
            .GroupBy(x => (
                StationId: x.StationId is > 0 ? x.StationId : null,
                Station: string.IsNullOrWhiteSpace(x.StationCode)
                    ? (x.StationId is > 0 ? $"工站 #{x.StationId}" : "全线／系统")
                    : x.StationCode!))
            .Select(g => (
                g.Key.StationId,
                g.Key.Station,
                TotalCount: g.Sum(x => Math.Max(1, x.OccurrenceCount)),
                ActiveCount: g.Count(x => x.Status is not (AlarmIncidentState.Closed or AlarmIncidentState.Recovered or AlarmIncidentState.Suppressed)),
                RepeatedCount: g.Sum(x => Math.Max(0, Math.Max(1, x.OccurrenceCount) - 1))))
            .OrderByDescending(x => x.TotalCount)
            .ThenBy(x => x.Station, StringComparer.Ordinal)
            .ToList();
        var pareto = new List<AlarmStationParetoItem>();
        var stationRankings = new List<AlarmStationRankingItem>();
        var running = 0;
        foreach (var item in byStation)
        {
            running += item.TotalCount;
            var share = total == 0 ? 0 : (double)item.TotalCount / total;
            var cumShare = total == 0 ? 0 : (double)running / total;
            pareto.Add(new AlarmStationParetoItem(item.Station, item.TotalCount, share, cumShare));
            stationRankings.Add(new AlarmStationRankingItem(
                item.StationId,
                item.Station,
                item.TotalCount,
                item.ActiveCount,
                item.RepeatedCount,
                share,
                cumShare));
        }

        var lineRankings = list
            .GroupBy(x => string.IsNullOrWhiteSpace(x.LineName)
                ? (x.StationId is > 0 ? "产线工站区" : "整线公共系统")
                : x.LineName!, StringComparer.Ordinal)
            .Select(g =>
            {
                var count = g.Sum(x => Math.Max(1, x.OccurrenceCount));
                return new AlarmLineRankingItem(
                    g.Key,
                    count,
                    g.Count(x => x.Status is not (AlarmIncidentState.Closed or AlarmIncidentState.Recovered or AlarmIncidentState.Suppressed)),
                    g.Sum(x => Math.Max(0, Math.Max(1, x.OccurrenceCount) - 1)),
                    total == 0 ? 0 : (double)count / total);
            })
            .OrderByDescending(x => x.TotalCount)
            .ThenBy(x => x.LineName, StringComparer.Ordinal)
            .ToList();

        var closedItems = list.Where(x => x.Status == AlarmIncidentState.Closed).ToList();
        var closeReasonTotal = closedItems.Count;
        var closeReasons = closedItems
            .GroupBy(x => string.IsNullOrWhiteSpace(x.CloseReason) ? "未填写原因" : x.CloseReason.Trim(), StringComparer.Ordinal)
            .Select(g => new AlarmCloseReasonStat(
                g.Key,
                g.Count(),
                closeReasonTotal == 0 ? 0 : (double)g.Count() / closeReasonTotal))
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Reason, StringComparer.Ordinal)
            .ToList();

        var lineStopMinutes = list
            .Where(x => x.CausedLineStop || x.Status == AlarmIncidentState.Escalated || x.Kind is "HeartbeatStale" or "StationFault")
            .Select(x =>
            {
                var end = x.RecoveredAt ?? x.ClosedAt;
                return end is null || end < x.RaisedAt ? 0 : (end.Value - x.RaisedAt).TotalMinutes;
            })
            .Sum();

        var severity = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            var key = item.Kind;
            severity[key] = severity.GetValueOrDefault(key) + 1;
        }

        return new AlarmAnalyticsReport(
            total,
            open,
            unacked,
            ackMinutes.Count == 0 ? 0 : ackMinutes.Average(),
            recovery.Count == 0 ? 0 : recovery.Average(),
            repeated,
            pareto,
            lineStopMinutes / 60.0,
            severity,
            recoveredCount,
            repeatedAlarmCount,
            ackMinutes.Count,
            recovery.Count,
            closeReasons,
            stationRankings,
            lineRankings);
    }
}
