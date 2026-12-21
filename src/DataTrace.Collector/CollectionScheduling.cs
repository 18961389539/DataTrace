namespace DataTrace.Collector;

/// <summary>采集调度策略：PLC 公平调度、工站优先级、周期漂移修正、读取批量提示、长任务隔离、慢工站降级与积压保护。</summary>
public sealed record CollectionSchedulePolicy(
    bool PlcFairScheduling = true,
    int DriftCoalesceFactor = 3,
    int MaxPlcBacklog = 32,
    long SlowStationThresholdMs = 2000,
    int SlowStationDegradeFactor = 2,
    int SlowStationSampleWindow = 5,
    bool BatchReadByPlc = true,
    long LongTaskThresholdMs = 1000,
    bool DegradeSlowStations = true)
{
    public static CollectionSchedulePolicy Default { get; } = new();
}

public sealed record ScheduledStationTurn(
    int StationId,
    int PlcConnectionId,
    string? StationCode,
    int Priority,
    DateTime PlannedAt,
    DateTime NextDueAt,
    long DriftMs,
    bool IsLongTaskLane,
    bool IsDegraded,
    bool BatchWithPlc);

public sealed record CollectionSchedulePlan(
    DateTime PlannedAtUtc,
    IReadOnlyList<ScheduledStationTurn> Turns,
    int SkippedByBacklog,
    int SkippedByDrift,
    int SkippedByDegrade);

public sealed record CollectionScheduleMetrics(
    long PlannedCount,
    long ActualCount,
    long SkippedCount,
    long TimeoutCount,
    double AverageLatencyMs,
    double P95LatencyMs,
    double P99LatencyMs,
    IReadOnlyDictionary<int, double> PlcOccupancyMs,
    IReadOnlyList<int> DegradedStations,
    long LongTaskExecutions,
    IReadOnlyDictionary<int, PlcScanLatencyMetrics>? PlcScanMetrics = null,
    CollectionScheduleShadowComparison? Shadow = null,
    bool PolicyAppliedToExecution = false);

/// <summary>同步给调度器的工站登记项。</summary>
public sealed record StationScheduleRegistration(
    int StationId,
    int PlcConnectionId,
    int IntervalMs,
    int Priority = 0,
    string? StationCode = null);

/// <summary>实际开始执行的工站轮次（按开始时间排序后与计划比较）。</summary>
public sealed record CollectionActualTurn(int StationId, int PlcConnectionId, DateTime StartedAtUtc);

/// <summary>影子调度对比：新调度器只计算计划并记录与现有执行顺序/跳过/队列年龄/尾部延迟的差值，不切换线上执行。</summary>
public sealed record CollectionScheduleShadowComparison(
    DateTime AtUtc,
    IReadOnlyList<int> PlannedOrder,
    IReadOnlyList<int> ActualOrder,
    int PlannedSkipped,
    int ActualSkipped,
    IReadOnlyDictionary<string, long> PlannedSkipReasons,
    IReadOnlyDictionary<string, long> ActualSkipReasons,
    double QueueAgeMs,
    double TailLatencyMs,
    bool PolicyAppliedToExecution,
    long ComparedRounds = 0,
    long CumulativeOrderMismatchCount = 0);

/// <summary>单台 PLC 的扫描延迟分位、漏采数与跳过原因（与同 PLC 其他工站隔离比较）。</summary>
public sealed record PlcScanLatencyMetrics(
    int PlcConnectionId,
    string? PlcName,
    int SampleCount,
    double AverageMs,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    long MissedCount,
    IReadOnlyDictionary<string, long> SkipReasons);

/// <summary>
/// 采集调度器：在 PLC 之间轮转保证公平、同 PLC 内按优先级与到期时间排序，
/// 按计划周期推进减少累积漂移，并对积压/慢工站自动跳过或降级。
/// </summary>
public sealed class CollectionScheduler
{
    private sealed class StationEntry
    {
        public int StationId { get; init; }
        public int PlcId { get; set; }
        public int IntervalMs { get; set; }
        public int Priority { get; set; }
        public string? Code { get; set; }
        public DateTime NextDueAt;
        public int DegradedLevel;
        public bool SlowDetected;
        public readonly Queue<double> RecentLatencies = new();
    }

    private readonly object _gate = new();
    private readonly CollectionSchedulePolicy _policy;
    private readonly Dictionary<int, StationEntry> _stations = [];
    private readonly List<int> _plcRotation = [];
    private readonly List<double> _latencies = [];
    private readonly Dictionary<int, double> _plcOccupancy = [];
    private long _planned;
    private long _actual;
    private long _skipped;
    private long _timeouts;
    private long _longTasks;
    private readonly Dictionary<int, Queue<double>> _plcScanSamples = [];
    private readonly Dictionary<int, string?> _plcNames = [];
    private readonly Dictionary<int, long> _plcMissed = [];
    private readonly Dictionary<int, Dictionary<string, long>> _plcSkipReasons = [];
    private long _shadowRounds;
    private long _orderMismatchCount;
    private CollectionScheduleShadowComparison? _lastShadow;
    private readonly Dictionary<string, long> _shadowPlannedSkipReasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _shadowActualSkipReasons = new(StringComparer.Ordinal);

    public CollectionScheduler(CollectionSchedulePolicy? policy = null)
    {
        _policy = policy ?? CollectionSchedulePolicy.Default;
    }

    public void Register(int stationId, int plcConnectionId, int intervalMs, int priority = 0, string? stationCode = null, DateTime? now = null)
    {
        lock (_gate)
        {
            var entry = new StationEntry
            {
                StationId = stationId,
                PlcId = plcConnectionId,
                IntervalMs = Math.Max(1, intervalMs),
                Priority = priority,
                Code = stationCode,
                NextDueAt = now ?? DateTime.UtcNow
            };
            _stations[stationId] = entry;
            if (!_plcRotation.Contains(plcConnectionId))
            {
                _plcRotation.Add(plcConnectionId);
            }
        }
    }

    public void Unregister(int stationId)
    {
        lock (_gate)
        {
            _stations.Remove(stationId);
        }
    }

    /// <summary>按当前配置同步工站集合：保留既有工站的下次到期与慢工站状态，移除已停用工站。</summary>
    public void SynchronizeStations(IReadOnlyList<StationScheduleRegistration> registrations, DateTime? nowUtc = null)
    {
        lock (_gate)
        {
            var now = nowUtc ?? DateTime.UtcNow;
            var desired = registrations.Select(item => item.StationId).ToHashSet();
            foreach (var removed in _stations.Keys.Where(key => !desired.Contains(key)).ToList())
            {
                _stations.Remove(removed);
            }

            foreach (var registration in registrations)
            {
                if (_stations.TryGetValue(registration.StationId, out var existing))
                {
                    existing.PlcId = registration.PlcConnectionId;
                    existing.IntervalMs = Math.Max(1, registration.IntervalMs);
                    existing.Priority = registration.Priority;
                    existing.Code = registration.StationCode;
                }
                else
                {
                    _stations[registration.StationId] = new StationEntry
                    {
                        StationId = registration.StationId,
                        PlcId = registration.PlcConnectionId,
                        IntervalMs = Math.Max(1, registration.IntervalMs),
                        Priority = registration.Priority,
                        Code = registration.StationCode,
                        NextDueAt = now
                    };
                }

                if (!_plcRotation.Contains(registration.PlcConnectionId))
                {
                    _plcRotation.Add(registration.PlcConnectionId);
                }
            }

            _plcRotation.RemoveAll(plcId => !registrations.Any(item => item.PlcConnectionId == plcId));
        }
    }

    /// <summary>记录一台 PLC 完成的一轮扫描：分 PLC 保存扫描延迟样本、漏采数与跳过原因。</summary>
    public void RecordPlcScan(
        int plcConnectionId,
        string? plcName,
        double scanLatencyMs,
        int missedCount,
        IReadOnlyDictionary<string, int>? skipReasons = null)
    {
        lock (_gate)
        {
            if (!double.IsFinite(scanLatencyMs) || scanLatencyMs < 0)
            {
                scanLatencyMs = 0;
            }

            _plcNames[plcConnectionId] = plcName;
            if (!_plcScanSamples.TryGetValue(plcConnectionId, out var samples))
            {
                samples = new Queue<double>();
                _plcScanSamples[plcConnectionId] = samples;
            }

            samples.Enqueue(scanLatencyMs);
            while (samples.Count > 512)
            {
                samples.Dequeue();
            }

            _plcMissed[plcConnectionId] = _plcMissed.GetValueOrDefault(plcConnectionId) + Math.Max(0, missedCount);
            if (skipReasons is not null)
            {
                if (!_plcSkipReasons.TryGetValue(plcConnectionId, out var reasons))
                {
                    reasons = new Dictionary<string, long>(StringComparer.Ordinal);
                    _plcSkipReasons[plcConnectionId] = reasons;
                }

                foreach (var (reason, count) in skipReasons)
                {
                    reasons[reason] = reasons.GetValueOrDefault(reason) + Math.Max(0, count);
                }
            }
        }
    }

    /// <summary>
    /// 记录一次影子调度对比。新调度器仅观察：不改变现有执行顺序、不跳过任何真实触发，
    /// 只把计划顺序、实际顺序、跳过原因、队列年龄与尾部延迟的差值留作验证依据。
    /// </summary>
    public CollectionScheduleShadowComparison RecordShadowRound(
        CollectionSchedulePlan plan,
        IReadOnlyList<CollectionActualTurn> actualTurns,
        IReadOnlyDictionary<string, int>? actualSkipReasons = null,
        double queueAgeMs = 0,
        double tailLatencyMs = 0,
        DateTime? nowUtc = null)
    {
        lock (_gate)
        {
            var plannedOrder = plan.Turns.Select(turn => turn.StationId).ToList();
            var actualOrder = actualTurns
                .OrderBy(turn => turn.StartedAtUtc)
                .Select(turn => turn.StationId)
                .ToList();
            var orderMismatch = plannedOrder.Count != actualOrder.Count
                                 || plannedOrder.Where((stationId, index) => actualOrder[index] != stationId).Any();
            if (orderMismatch)
            {
                _orderMismatchCount++;
            }

            var plannedSkippedReasons = new Dictionary<string, long>(StringComparer.Ordinal);
            AddReason(plannedSkippedReasons, "backlog", plan.SkippedByBacklog);
            AddReason(plannedSkippedReasons, "drift", plan.SkippedByDrift);
            AddReason(plannedSkippedReasons, "degrade", plan.SkippedByDegrade);
            foreach (var (reason, count) in plannedSkippedReasons)
            {
                _shadowPlannedSkipReasons[reason] = _shadowPlannedSkipReasons.GetValueOrDefault(reason) + count;
            }

            var actualSkippedReasons = new Dictionary<string, long>(StringComparer.Ordinal);
            if (actualSkipReasons is not null)
            {
                foreach (var (reason, count) in actualSkipReasons)
                {
                    AddReason(actualSkippedReasons, reason, count);
                }
            }

            foreach (var (reason, count) in actualSkippedReasons)
            {
                _shadowActualSkipReasons[reason] = _shadowActualSkipReasons.GetValueOrDefault(reason) + count;
            }

            var plannedSkipped = plan.SkippedByBacklog + plan.SkippedByDrift + plan.SkippedByDegrade;
            var actualSkipped = actualSkippedReasons.Values.Sum(value => (int)Math.Min(int.MaxValue, value));
            var plannedByStation = plan.Turns.ToDictionary(turn => turn.StationId, turn => turn);
            foreach (var actual in actualTurns)
            {
                if (!plannedByStation.TryGetValue(actual.StationId, out var turn))
                {
                    continue;
                }

                var lateness = Math.Max(0, (actual.StartedAtUtc - turn.PlannedAt).TotalMilliseconds);
                CollectMetrics.RecordStage(
                    CollectMetrics.StageScheduleLateness,
                    lateness,
                    turn.StationCode ?? turn.StationId.ToString(),
                    turn.PlcConnectionId.ToString());
            }

            _shadowRounds++;
            _lastShadow = new CollectionScheduleShadowComparison(
                nowUtc ?? DateTime.UtcNow,
                plannedOrder,
                actualOrder,
                plannedSkipped,
                actualSkipped,
                new Dictionary<string, long>(plannedSkippedReasons),
                new Dictionary<string, long>(actualSkippedReasons),
                Math.Max(0, queueAgeMs),
                Math.Max(0, tailLatencyMs),
                PolicyAppliedToExecution: false,
                ComparedRounds: _shadowRounds,
                CumulativeOrderMismatchCount: _orderMismatchCount);
            return _lastShadow;
        }
    }

    /// <summary>判断某工站当前是否登记在指定 PLC 下（隔离状态按 PLC 归并时使用）。</summary>
    public bool IsStationOnPlc(int stationId, int plcConnectionId)
    {
        lock (_gate)
        {
            return _stations.TryGetValue(stationId, out var station) && station.PlcId == plcConnectionId;
        }
    }

    /// <summary>是否存在慢工站或持续高扫描延迟：用于优先削减非生产试读/图表刷新。</summary>
    public bool IsPlcDegraded(int plcConnectionId, out string? reason)
    {
        lock (_gate)
        {
            var slowStations = _stations.Values
                .Where(station => station.PlcId == plcConnectionId && (station.SlowDetected || station.DegradedLevel >= 2))
                .Select(station => station.Code ?? station.StationId.ToString())
                .ToList();
            if (slowStations.Count > 0)
            {
                reason = $"PLC {plcConnectionId} 存在慢工站（{string.Join(",", slowStations)}），暂停非生产试读与图表刷新";
                return true;
            }

            if (_plcScanSamples.TryGetValue(plcConnectionId, out var samples) && samples.Count >= 3)
            {
                var sorted = samples.OrderBy(value => value).ToList();
                var p95 = Percentile(sorted, 0.95);
                if (p95 >= _policy.SlowStationThresholdMs)
                {
                    reason = $"PLC {plcConnectionId} 扫描 P95 {p95:0}ms 超过慢工站阈值，暂停非生产试读与图表刷新";
                    return true;
                }
            }

            reason = null;
            return false;
        }
    }

    private static void AddReason(Dictionary<string, long> target, string reason, long count)
    {
        if (count <= 0)
        {
            return;
        }

        target[reason] = target.GetValueOrDefault(reason) + count;
    }

    /// <summary>生成一轮调度：只在到期工站中选择，返回按公平顺序排列的工站列表。</summary>
    public CollectionSchedulePlan PlanRound(DateTime nowUtc, IReadOnlyDictionary<int, int>? plcBacklog = null)
    {
        lock (_gate)
        {
            var due = new List<StationEntry>();
            var skippedBacklog = 0;
            var skippedDrift = 0;
            var skippedDegrade = 0;

            foreach (var station in _stations.Values)
            {
                if (station.NextDueAt > nowUtc)
                {
                    continue;
                }

                var interval = EffectiveIntervalMs(station);
                var overdue = (nowUtc - station.NextDueAt).TotalMilliseconds;
                if (overdue > interval * Math.Max(2, _policy.DriftCoalesceFactor))
                {
                    // 长时间跟不上节拍：合并过期周期，跳到下一次未来节拍，避免补跑风暴。
                    while (station.NextDueAt <= nowUtc)
                    {
                        station.NextDueAt = station.NextDueAt.AddMilliseconds(interval);
                    }

                    skippedDrift++;
                    _skipped++;
                    continue;
                }

                if (plcBacklog is not null
                    && plcBacklog.TryGetValue(station.PlcId, out var backlog)
                    && backlog > _policy.MaxPlcBacklog)
                {
                    skippedBacklog++;
                    _skipped++;
                    continue;
                }

                if (station.DegradedLevel >= 2)
                {
                    // 连续慢工站：本轮让出调度机会，避免拖累同 PLC 其他工站。
                    station.DegradedLevel = Math.Max(0, station.DegradedLevel - 1);
                    skippedDegrade++;
                    _skipped++;
                    continue;
                }

                due.Add(station);
            }

            var turns = new List<ScheduledStationTurn>();
            if (_policy.PlcFairScheduling)
            {
                // PLC 级轮转公平：每轮从不同 PLC 开始取一个到期工站，避免首台 PLC 长期占满。
                var groups = due.GroupBy(s => s.PlcId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.Priority).ThenBy(s => s.NextDueAt).ToList());
                var order = _plcRotation.Where(groups.ContainsKey).ToList();
                foreach (var extra in groups.Keys.Where(k => !order.Contains(k)))
                {
                    order.Add(extra);
                }

                var progress = true;
                while (progress && groups.Values.Any(g => g.Count > 0))
                {
                    progress = false;
                    foreach (var plc in order)
                    {
                        if (!groups.TryGetValue(plc, out var queue) || queue.Count == 0)
                        {
                            continue;
                        }

                        progress = true;
                        var station = queue[0];
                        queue.RemoveAt(0);
                        turns.Add(BuildTurn(station, nowUtc));
                    }
                }

                if (_plcRotation.Count > 1)
                {
                    var first = _plcRotation[0];
                    _plcRotation.RemoveAt(0);
                    _plcRotation.Add(first);
                }
            }
            else
            {
                foreach (var station in due.OrderByDescending(s => s.Priority).ThenBy(s => s.NextDueAt))
                {
                    turns.Add(BuildTurn(station, nowUtc));
                }
            }

            _planned += turns.Count;
            return new CollectionSchedulePlan(nowUtc, turns, skippedBacklog, skippedDrift, skippedDegrade);
        }
    }

    public void RecordCompletion(int stationId, double latencyMs, bool timedOut = false, DateTime? nowUtc = null)
    {
        lock (_gate)
        {
            _actual++;
            if (!double.IsFinite(latencyMs) || latencyMs < 0)
            {
                latencyMs = 0;
            }

            _latencies.Add(latencyMs);
            if (_latencies.Count > 4096)
            {
                _latencies.RemoveRange(0, _latencies.Count - 4096);
            }

            if (timedOut)
            {
                _timeouts++;
            }

            if (!_stations.TryGetValue(stationId, out var station))
            {
                return;
            }

            _plcOccupancy[station.PlcId] = _plcOccupancy.GetValueOrDefault(station.PlcId) + latencyMs;
            if (latencyMs >= _policy.LongTaskThresholdMs)
            {
                _longTasks++;
            }

            station.RecentLatencies.Enqueue(latencyMs);
            while (station.RecentLatencies.Count > Math.Max(1, _policy.SlowStationSampleWindow))
            {
                station.RecentLatencies.Dequeue();
            }

            var average = station.RecentLatencies.Average();
            if (_policy.DegradeSlowStations && average >= _policy.SlowStationThresholdMs)
            {
                station.SlowDetected = true;
                station.DegradedLevel = Math.Min(2, station.DegradedLevel + 1);
            }
            else if (average < _policy.SlowStationThresholdMs / 2.0)
            {
                station.SlowDetected = false;
            }
        }
    }

    public CollectionScheduleMetrics Snapshot()
    {
        lock (_gate)
        {
            var sorted = _latencies.OrderBy(x => x).ToList();
            var average = sorted.Count == 0 ? 0 : sorted.Average();
            var plcMetrics = new Dictionary<int, PlcScanLatencyMetrics>();
            foreach (var (plcId, samples) in _plcScanSamples)
            {
                var sortedSamples = samples.OrderBy(x => x).ToList();
                plcMetrics[plcId] = new PlcScanLatencyMetrics(
                    plcId,
                    _plcNames.GetValueOrDefault(plcId),
                    sortedSamples.Count,
                    sortedSamples.Count == 0 ? 0 : sortedSamples.Average(),
                    Percentile(sortedSamples, 0.95),
                    Percentile(sortedSamples, 0.99),
                    sortedSamples.Count == 0 ? 0 : sortedSamples[^1],
                    _plcMissed.GetValueOrDefault(plcId),
                    _plcSkipReasons.TryGetValue(plcId, out var reasons)
                        ? new Dictionary<string, long>(reasons)
                        : new Dictionary<string, long>());
            }

            return new CollectionScheduleMetrics(
                _planned,
                _actual,
                _skipped,
                _timeouts,
                average,
                Percentile(sorted, 0.95),
                Percentile(sorted, 0.99),
                new Dictionary<int, double>(_plcOccupancy),
                _stations.Values.Where(s => s.SlowDetected).Select(s => s.StationId).OrderBy(x => x).ToList(),
                _longTasks,
                plcMetrics,
                _lastShadow,
                PolicyAppliedToExecution: false);
        }
    }

    /// <summary>影子调度累计对比摘要（诊断/验收用）。</summary>
    public CollectionScheduleShadowComparison? ShadowSnapshot => Snapshot().Shadow;

    private int EffectiveIntervalMs(StationEntry station)
    {
        if (station.SlowDetected && _policy.DegradeSlowStations)
        {
            return station.IntervalMs * Math.Max(1, _policy.SlowStationDegradeFactor);
        }

        return station.IntervalMs;
    }

    private ScheduledStationTurn BuildTurn(StationEntry station, DateTime nowUtc)
    {
        var interval = EffectiveIntervalMs(station);
        var drift = (long)Math.Max(0, (nowUtc - station.NextDueAt).TotalMilliseconds);
        station.NextDueAt = station.NextDueAt.AddMilliseconds(interval);
        if (station.NextDueAt <= nowUtc)
        {
            // 本周期已消费：下一周期从当前时间重新起算，保持周期不叠加。
            station.NextDueAt = nowUtc.AddMilliseconds(interval);
        }

        return new ScheduledStationTurn(
            station.StationId,
            station.PlcId,
            station.Code,
            station.Priority,
            nowUtc,
            station.NextDueAt,
            drift,
            _policy.LongTaskThresholdMs > 0 && station.SlowDetected,
            station.SlowDetected,
            _policy.BatchReadByPlc);
    }

    private static double Percentile(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 0)
        {
            return 0;
        }

        var index = Math.Clamp((int)Math.Ceiling(percentile * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[index];
    }
}
