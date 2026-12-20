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
    long LongTaskExecutions);

/// <summary>
/// 采集调度器：在 PLC 之间轮转保证公平、同 PLC 内按优先级与到期时间排序，
/// 按计划周期推进减少累积漂移，并对积压/慢工站自动跳过或降级。
/// </summary>
public sealed class CollectionScheduler
{
    private sealed class StationEntry
    {
        public required int StationId { get; init; }
        public required int PlcId { get; init; }
        public required int IntervalMs { get; init; }
        public required int Priority { get; init; }
        public string? Code { get; init; }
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
                _longTasks);
        }
    }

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
