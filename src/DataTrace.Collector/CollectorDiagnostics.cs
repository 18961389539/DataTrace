using DataTrace.Application.Realtime;
using DataTrace.Domain.Constants;
using DataTrace.Plc;
using System.Diagnostics.Metrics;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace DataTrace.Collector;

/// <summary>
/// 采集侧的运行时观测登记处。只活在内存里：诊断页读它，采集循环写它。
/// </summary>
/// <remarks>
/// 为什么不是 <c>IRuntimeStatusHub</c> 的一部分：hub 的语义是"状态变了就广播"，
/// 而这里是高频流水。混进去会让看板被 PLC 请求刷屏重画。
/// </remarks>
public sealed class CollectorDiagnostics : ICollectorDiagnostics, IDisposable
{
    /// <summary>保留最近多少轮采集循环。取值来自 <see cref="SystemDefaults"/>，因为诊断页的说明会复述它。</summary>
    public const int LoopCapacity = SystemDefaults.CollectorLoopHistory;

    private readonly object _gate = new();
    private readonly Queue<CollectorLoopTick> _ticks = new(LoopCapacity);
    private readonly Dictionary<int, PlcTrafficView> _traffic = new();
    private const int LatencyStationCapacity = 128;
    private const int LatencySampleCapacity = 512;
    private const int ActiveCollectionCapacity = 128;
    private static readonly TimeSpan LatencyRetention = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, Queue<(DateTime At, double Ms)>> _latencies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime StartedAt, long StartedTimestamp)> _activeCollections = new(StringComparer.Ordinal);
    private readonly int _collectionMaxAgeSeconds;
    private readonly MeterListener _meterListener;
    private IReadOnlyList<StationLatencyView> _latencySnapshot = [];
    private IReadOnlyList<ActiveCollectionView> _activeSnapshot = [];
    private IReadOnlyList<PlcTrafficView> _trafficSnapshot = [];
    private CollectorLoopView _loop = CollectorLoopView.Empty(LoopCapacity);

    // 运行指标（改进项 3）：PLC 读 / 库写 / MES 发送耗时、采集成败、报警恢复、补传积压。
    private const int MetricSampleCapacity = 256;
    private readonly Queue<double> _plcReadMs = new(MetricSampleCapacity);
    private readonly Queue<double> _dbWriteMs = new(MetricSampleCapacity);
    private readonly Queue<double> _mesSendMs = new(MetricSampleCapacity);
    private readonly Queue<TimeSpan> _alarmRecovery = new(64);

    /// <summary>
    /// 带时间戳的 PLC 读取耗时样本：按 PLC 分桶，用于"最近窗口 vs 基线窗口"的对比。
    /// </summary>
    /// <remarks>
    /// 只保留最近 <see cref="PlcReadSampleRetention"/>，且每桶最多
    /// <see cref="PlcReadSampleCapacity"/> 条 —— 诊断要的是"趋势"，不是全量历史，
    /// 留太多反而让每次对比都要扫很多条。
    /// </remarks>
    private const int PlcReadSampleCapacity = 512;
    private const int PlcReadSampleConnectionCapacity = 64;
    private static readonly TimeSpan PlcReadSampleRetention = TimeSpan.FromMinutes(30);
    private readonly Dictionary<int, Queue<(DateTime At, double Ms)>> _plcReadSamples = new();
    private long _collectOk;
    private long _collectFailed;
    private int _backfillBacklog;
    private RuntimeMetricSnapshot _metrics = RuntimeMetricSnapshot.Empty;
    private readonly Dictionary<(string Stage, string Station, int? Plc), Queue<double>> _stageSamples = new();
    private readonly Dictionary<(string Stage, string Station, int? Plc), DateTime> _stageLastAt = new();
    private IReadOnlyList<CollectStageTimingView> _stageSnapshot = [];
    private IReadOnlyList<PlcScanLatencyView> _plcScanSnapshot = [];
    private CollectionScheduleShadowView? _scheduleShadow;
    private IReadOnlyList<StationIsolationView> _isolationSnapshot = [];

    public CollectorDiagnostics(IConfiguration? configuration = null)
    {
        _collectionMaxAgeSeconds = Math.Max(0, configuration?.GetValue<int?>("DataTrace:Diagnostics:CollectionMaxAgeSeconds") ?? 0);
        _meterListener = new MeterListener();
        _meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == CollectMetrics.MeterName
                && (instrument.Name == "dt.collect.e2e_duration" || instrument.Name == "dt.collect.stage_duration"))
            {
                listener.EnableMeasurementEvents(instrument);
            }
            else if (instrument.Meter.Name == PlcMetrics.MeterName
                     && (instrument.Name == "dt.plc.queue_wait" || instrument.Name == "dt.plc.io_duration"))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (!double.IsFinite(value) || value < 0)
            {
                return;
            }

            string? station = null;
            string? stage = null;
            string? plcText = null;
            string? op = null;
            foreach (var tag in tags)
            {
                switch (tag.Key)
                {
                    case "station":
                        station = tag.Value?.ToString();
                        break;
                    case "stage":
                        stage = tag.Value?.ToString();
                        break;
                    case "plc":
                        plcText = tag.Value?.ToString();
                        break;
                    case "op":
                        op = tag.Value?.ToString();
                        break;
                }
            }

            if (instrument.Name == "dt.collect.e2e_duration")
            {
                if (!string.IsNullOrWhiteSpace(station))
                {
                    RecordLatency(station, value, DateTime.Now);
                }

                return;
            }

            int? plc = int.TryParse(plcText, out var parsedPlc) ? parsedPlc : null;
            if (instrument.Name == "dt.collect.stage_duration")
            {
                if (!string.IsNullOrWhiteSpace(stage))
                {
                    RecordStageTiming(stage!, station ?? "-", plc, value, DateTime.Now);
                }
            }
            else if (instrument.Name == "dt.plc.queue_wait")
            {
                RecordStageTiming(CollectMetrics.StageQueueWait, "-", plc, value, DateTime.Now);
            }
            else if (instrument.Name == "dt.plc.io_duration")
            {
                RecordStageTiming(CollectMetrics.StageDriver, "-", plc, value, DateTime.Now);

                // 只留读操作的样本：诊断要回答的是"读取变慢了没有"，
                // 把回写耗时的抖动混进来会让 P95 看不出读取的真实变化。
                if (plc is { } plcId && string.Equals(op, PlcMetrics.OpRead, StringComparison.Ordinal))
                {
                    RecordPlcReadSample(plcId, DateTime.Now, value);
                }
            }
        });
        _meterListener.Start();
    }

    public IReadOnlyList<StationLatencyView> RecentStationLatencies
    {
        get
        {
            lock (_gate)
            {
                var count = _latencies.Sum(x => x.Value.Count);
                PruneLatencies(DateTime.Now);
                if (count != _latencies.Sum(x => x.Value.Count)) PublishLatencies();
                return _latencySnapshot;
            }
        }
    }

    public IReadOnlyList<ActiveCollectionView> ActiveCollections
    {
        get
        {
            lock (_gate)
            {
                PublishActiveCollections();
                return _activeSnapshot;
            }
        }
    }

    public int CollectionMaxAgeSeconds => _collectionMaxAgeSeconds;

    public IReadOnlyList<ActiveCollectionView> OverdueCollections
        => _collectionMaxAgeSeconds <= 0 ? [] : ActiveCollections.Where(x => x.ElapsedMs >= _collectionMaxAgeSeconds * 1000L).ToList();

    public void BeginCollection(string stationCode, DateTime startedAt)
    {
        lock (_gate)
        {
            if (!_activeCollections.ContainsKey(stationCode) && _activeCollections.Count >= ActiveCollectionCapacity) return;
            _activeCollections[stationCode] = (startedAt, Stopwatch.GetTimestamp());
            PublishActiveCollections();
            PublishMetricsLocked();
        }
    }

    public void EndCollection(string stationCode)
    {
        lock (_gate)
        {
            if (_activeCollections.Remove(stationCode))
            {
                PublishActiveCollections();
                PublishMetricsLocked();
            }
        }
    }

    private void PublishActiveCollections()
    {
        var now = Stopwatch.GetTimestamp();
        _activeSnapshot = _activeCollections.OrderBy(x => x.Value.StartedAt)
            .Select(x => new ActiveCollectionView(x.Key, x.Value.StartedAt,
                (long)Stopwatch.GetElapsedTime(x.Value.StartedTimestamp, now).TotalMilliseconds)).ToList();
    }

    private void RecordLatency(string station, double milliseconds, DateTime at)
    {
        lock (_gate)
        {
            PruneLatencies(at);
            if (!_latencies.TryGetValue(station, out var samples))
            {
                if (_latencies.Count >= LatencyStationCapacity)
                    _latencies.Remove(_latencies.MinBy(x => x.Value.LastOrDefault().At).Key);
                samples = new Queue<(DateTime, double)>();
                _latencies[station] = samples;
            }
            samples.Enqueue((at, milliseconds));
            while (samples.Count > LatencySampleCapacity) samples.Dequeue();
            PublishLatencies();
        }
    }

    private void PruneLatencies(DateTime now)
    {
        foreach (var key in _latencies.Keys.ToList())
        {
            var samples = _latencies[key];
            while (samples.Count > 0 && now - samples.Peek().At > LatencyRetention) samples.Dequeue();
            if (samples.Count == 0) _latencies.Remove(key);
        }
    }

    private void PublishLatencies()
    {
        _latencySnapshot = _latencies.Select(pair =>
        {
            var ordered = pair.Value.Select(x => x.Ms).Order().ToArray();
            return new StationLatencyView(
                pair.Key,
                ordered.Length,
                Percentile(ordered, .50),
                Percentile(ordered, .95),
                Percentile(ordered, .99),
                pair.Value.Last().At);
        }).OrderBy(x => x.StationCode, StringComparer.Ordinal).ToList();
    }

    private static double Percentile(double[] sorted, double percentile)
        => sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(percentile * sorted.Length) - 1, 0, sorted.Length - 1)];

    public void Dispose() => _meterListener.Dispose();

    public IReadOnlyList<PlcTrafficView> PlcTraffic
    {
        get
        {
            lock (_gate)
            {
                return _trafficSnapshot;
            }
        }
    }

    public CollectorLoopView Loop
    {
        get
        {
            lock (_gate)
            {
                return _loop;
            }
        }
    }

    public void PublishPlcTraffic(PlcTrafficView traffic)
    {
        lock (_gate)
        {
            _traffic[traffic.PlcConnectionId] = traffic;
            _trafficSnapshot = _traffic.Values.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        }
    }

    public void ForgetPlc(int plcConnectionId)
    {
        lock (_gate)
        {
            if (_traffic.Remove(plcConnectionId))
            {
                _trafficSnapshot = _traffic.Values.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
            }
        }
    }

    public void PublishLoopTick(CollectorLoopTick tick)
    {
        lock (_gate)
        {
            _ticks.Enqueue(tick);
            while (_ticks.Count > LoopCapacity)
            {
                _ticks.Dequeue();
            }

            var recent = _ticks.Reverse().ToList();
            _loop = new CollectorLoopView(
                LoopCapacity,
                recent,
                recent.Count == 0 ? 0 : (long)recent.Average(t => t.WorkMs),
                recent.Count == 0 ? 0 : recent.Max(t => t.WorkMs),
                recent.Count(t => t.Overran));
        }
    }

    public RuntimeMetricSnapshot Metrics
    {
        get
        {
            lock (_gate)
            {
                return _metrics;
            }
        }
    }

    public void RecordPlcReadMs(double milliseconds) => RecordMetric(_plcReadMs, milliseconds, PublishMetricsLocked);

    public void RecordDbWriteMs(double milliseconds) => RecordMetric(_dbWriteMs, milliseconds, PublishMetricsLocked);

    public void RecordMesSendMs(double milliseconds) => RecordMetric(_mesSendMs, milliseconds, PublishMetricsLocked);

    /// <summary>
    /// 登记一次 PLC 读取耗时（带 PLC 与时间戳）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="RecordPlcReadMs"/> 分开：那一路只留"最近若干次"的无时间样本，
    /// 算不出"比刚才那段时间变慢了多少"。诊断要回答的正是后一个问题，
    /// 所以这里额外留一份带时间戳的样本，按 PLC 分桶。
    /// </remarks>
    public void RecordPlcReadSample(int plcConnectionId, DateTime at, double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_plcReadSamples.TryGetValue(plcConnectionId, out var samples))
            {
                if (_plcReadSamples.Count >= PlcReadSampleConnectionCapacity)
                {
                    _plcReadSamples.Remove(_plcReadSamples.Keys.MinBy(key => _plcReadSamples[key].LastOrDefault().At));
                }

                samples = new Queue<(DateTime At, double Ms)>();
                _plcReadSamples[plcConnectionId] = samples;
            }

            samples.Enqueue((at, milliseconds));
            while (samples.Count > PlcReadSampleCapacity)
            {
                samples.Dequeue();
            }

            PrunePlcReadSamples(at);
        }
    }

    public DataTrace.Application.Diagnostics.PlcReadLatencyTrend GetPlcReadTrend(int plcConnectionId, int windowMinutes)
    {
        if (windowMinutes <= 0)
        {
            return DataTrace.Application.Diagnostics.PlcReadLatencyTrend.Empty;
        }

        lock (_gate)
        {
            if (!_plcReadSamples.TryGetValue(plcConnectionId, out var samples) || samples.Count == 0)
            {
                return DataTrace.Application.Diagnostics.PlcReadLatencyTrend.Empty;
            }

            var now = DateTime.Now;
            var window = TimeSpan.FromMinutes(windowMinutes);
            var recent = new List<double>();
            var baseline = new List<double>();
            foreach (var (at, ms) in samples)
            {
                if (at >= now - window)
                {
                    recent.Add(ms);
                }
                else if (at >= now - window - window)
                {
                    baseline.Add(ms);
                }
            }

            if (recent.Count == 0 && baseline.Count == 0)
            {
                return DataTrace.Application.Diagnostics.PlcReadLatencyTrend.Empty;
            }

            return new DataTrace.Application.Diagnostics.PlcReadLatencyTrend
            {
                WindowMinutes = windowMinutes,
                RecentSampleCount = recent.Count,
                BaselineSampleCount = baseline.Count,
                RecentP95Ms = recent.Count == 0 ? null : Percentile(recent.Order().ToArray(), .95),
                BaselineP95Ms = baseline.Count == 0 ? null : Percentile(baseline.Order().ToArray(), .95)
            };
        }
    }

    private void PrunePlcReadSamples(DateTime now)
    {
        var cutoff = now - PlcReadSampleRetention;
        foreach (var key in _plcReadSamples.Keys.ToList())
        {
            var samples = _plcReadSamples[key];
            while (samples.Count > 0 && samples.Peek().At < cutoff)
            {
                samples.Dequeue();
            }

            if (samples.Count == 0)
            {
                _plcReadSamples.Remove(key);
            }
        }
    }

    public void RecordCollectOutcome(bool succeeded)
    {
        lock (_gate)
        {
            if (succeeded)
            {
                _collectOk++;
            }
            else
            {
                _collectFailed++;
            }

            PublishMetricsLocked();
        }
    }

    public void RecordAlarmRecovery(TimeSpan duration)
    {
        lock (_gate)
        {
            _alarmRecovery.Enqueue(duration);
            while (_alarmRecovery.Count > 64)
            {
                _alarmRecovery.Dequeue();
            }

            PublishMetricsLocked();
        }
    }

    public void SetBackfillBacklog(int count)
    {
        lock (_gate)
        {
            _backfillBacklog = Math.Max(0, count);
            PublishMetricsLocked();
        }
    }

    public IReadOnlyList<CollectStageTimingView> StageTimings
    {
        get
        {
            lock (_gate)
            {
                return _stageSnapshot;
            }
        }
    }

    public IReadOnlyList<PlcScanLatencyView> PlcScanLatencies
    {
        get
        {
            lock (_gate)
            {
                return _plcScanSnapshot;
            }
        }
    }

    public CollectionScheduleShadowView? ScheduleShadow
    {
        get
        {
            lock (_gate)
            {
                return _scheduleShadow;
            }
        }
    }

    public IReadOnlyList<StationIsolationView> StationIsolations
    {
        get
        {
            lock (_gate)
            {
                return _isolationSnapshot;
            }
        }
    }

    public void PublishPlcScanLatencies(IReadOnlyList<PlcScanLatencyView> metrics)
    {
        lock (_gate)
        {
            _plcScanSnapshot = metrics.OrderBy(item => item.PlcConnectionId).ToList();
            PublishMetricsLocked();
        }
    }

    public void PublishScheduleShadow(CollectionScheduleShadowView? shadow)
    {
        lock (_gate)
        {
            _scheduleShadow = shadow;
            PublishMetricsLocked();
        }
    }

    public void PublishStationIsolations(IReadOnlyList<StationIsolationView> isolations)
    {
        lock (_gate)
        {
            _isolationSnapshot = isolations.OrderBy(item => item.StationId).ToList();
            PublishMetricsLocked();
        }
    }

    private void RecordStageTiming(string stage, string station, int? plc, double milliseconds, DateTime at)
    {
        lock (_gate)
        {
            var key = (stage, station, plc);
            if (!_stageSamples.TryGetValue(key, out var samples))
            {
                if (_stageSamples.Count >= 512)
                {
                    var oldestKey = _stageLastAt.MinBy(pair => pair.Value).Key;
                    _stageSamples.Remove(oldestKey);
                    _stageLastAt.Remove(oldestKey);
                }

                samples = new Queue<double>();
                _stageSamples[key] = samples;
            }

            samples.Enqueue(milliseconds);
            while (samples.Count > MetricSampleCapacity)
            {
                samples.Dequeue();
            }

            _stageLastAt[key] = at;
            PublishStageSnapshotLocked();
            PublishMetricsLocked();
        }
    }

    private void PublishStageSnapshotLocked()
    {
        _stageSnapshot = _stageSamples.Select(pair =>
        {
            var ordered = pair.Value.Order().ToArray();
            return new CollectStageTimingView(
                pair.Key.Stage,
                pair.Key.Station,
                pair.Key.Plc,
                ordered.Length,
                ordered.Length == 0 ? 0 : ordered.Average(),
                Percentile(ordered, .50),
                Percentile(ordered, .95),
                Percentile(ordered, .99),
                ordered.Length == 0 ? 0 : ordered[^1],
                _stageLastAt.GetValueOrDefault(pair.Key));
        }).OrderBy(item => item.Stage, StringComparer.Ordinal)
            .ThenBy(item => item.PlcConnectionId)
            .ThenBy(item => item.StationCode, StringComparer.Ordinal)
            .ToList();
    }

    private void RecordMetric(Queue<double> buffer, double milliseconds, Action publish)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
        {
            return;
        }

        lock (_gate)
        {
            buffer.Enqueue(milliseconds);
            while (buffer.Count > MetricSampleCapacity)
            {
                buffer.Dequeue();
            }

            publish();
        }
    }

    /// <summary>调用方必须持有 <see cref="_gate"/>。</summary>
    private void PublishMetricsLocked()
    {
        var plc = Percentiles(_plcReadMs);
        var db = Percentiles(_dbWriteMs);
        var mes = Percentiles(_mesSendMs);
        var total = _collectOk + _collectFailed;
        var failureRate = total == 0 ? 0 : (double)_collectFailed / total;
        var recovery = _alarmRecovery.Count == 0
            ? (TimeSpan?)null
            : TimeSpan.FromMilliseconds(_alarmRecovery.Average(x => x.TotalMilliseconds));
        var oldest = _activeCollections.Count == 0
            ? (TimeSpan?)null
            : TimeSpan.FromMilliseconds(_activeCollections.Max(x => x.Value.StartedAt == default
                ? 0
                : (DateTime.Now - x.Value.StartedAt).TotalMilliseconds));

        _metrics = new RuntimeMetricSnapshot(
            _latencySnapshot,
            plc.P50,
            plc.P95,
            plc.P99,
            db.P50,
            db.P95,
            db.P99,
            _activeCollections.Count,
            oldest,
            _backfillBacklog,
            Math.Round(failureRate, 4),
            recovery,
            mes.P95,
            _stageSnapshot,
            _plcScanSnapshot,
            _scheduleShadow,
            _isolationSnapshot);
    }

    private static (double? P50, double? P95, double? P99) Percentiles(Queue<double> buffer)
    {
        if (buffer.Count == 0)
        {
            return (null, null, null);
        }

        var ordered = buffer.Order().ToArray();
        return (
            Percentile(ordered, .50),
            Percentile(ordered, .95),
            Percentile(ordered, .99));
    }
}
