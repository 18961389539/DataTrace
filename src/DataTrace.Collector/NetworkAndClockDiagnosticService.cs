using System.Collections.Concurrent;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Operations;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Diagnostics;
using DataTrace.Plc.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 后台现场网络与时钟诊断服务（非侵入式）：
/// - 每 15 秒对启用 PLC 执行独立 ICMP Ping + TCP 握手探测（不经过 PLC 采集队列）
/// - 每 60 秒查询工控机 NTP 状态，并在队列空闲且非冷却期时以 Low 优先级读取 PLC 时钟
/// - 维护 24 小时断线/恢复/预警时间线与最新诊断快照
/// </summary>
public sealed class NetworkAndClockDiagnosticService : BackgroundService, INetworkAndClockDiagnosticsStore
{
    private const int ProbeIntervalSeconds = 15;
    private const int SlowClockIntervalSeconds = 60;
    private const int MaxTimelineEvents = 500;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPlcNetworkProber _networkProber;
    private readonly IPlcClockReader _clockReader;
    private readonly INtpStatusProvider _ntpProvider;
    private readonly ICollectorDiagnostics _collectorDiag;
    private readonly IPlcQueueAccess _queueAccess;
    private readonly PlcConnectionRetryTracker _retryTracker;
    private readonly INonProductionWorkGate _nonProductionGate;
    private readonly ILogger<NetworkAndClockDiagnosticService> _logger;
    private readonly QueueCapacityRegistry? _capacityRegistry;
    private readonly NetworkAndClockDiagnosticOptions _options;

    private readonly ConcurrentDictionary<int, NetworkProbeWindow> _probeWindows = new();
    private readonly ConcurrentDictionary<int, PlcClockReadResult> _lastClocks = new();
    private readonly ConcurrentDictionary<int, bool> _lastConnectedState = new();
    private readonly ConcurrentDictionary<int, bool> _lastPreWarningState = new();
    private readonly ConcurrentDictionary<int, int> _lastDisconnectCounts = new();

    private readonly object _timelineGate = new();
    private readonly List<NetworkTimelineEvent> _timeline = [];

    private NtpStatusSnapshot _lastNtp = NtpStatusSnapshot.Unknown;
    private DateTime _lastSlowCheckUtc = DateTime.MinValue;
    private volatile NetworkAndClockSnapshot _snapshot = NetworkAndClockSnapshot.Empty;

    public NetworkAndClockDiagnosticService(
        IServiceScopeFactory scopeFactory,
        IPlcNetworkProber networkProber,
        IPlcClockReader clockReader,
        INtpStatusProvider ntpProvider,
        ICollectorDiagnostics collectorDiag,
        IPlcQueueAccess queueAccess,
        PlcConnectionRetryTracker retryTracker,
        INonProductionWorkGate nonProductionGate,
        ILogger<NetworkAndClockDiagnosticService> logger,
        QueueCapacityRegistry? capacityRegistry = null,
        NetworkAndClockDiagnosticOptions? options = null)
    {
        _scopeFactory = scopeFactory;
        _networkProber = networkProber;
        _clockReader = clockReader;
        _ntpProvider = ntpProvider;
        _collectorDiag = collectorDiag;
        _queueAccess = queueAccess;
        _retryTracker = retryTracker;
        _nonProductionGate = nonProductionGate;
        _logger = logger;
        _capacityRegistry = capacityRegistry;
        _options = options ?? NetworkAndClockDiagnosticOptions.Default;
    }

    public NetworkAndClockSnapshot GetSnapshot() => _snapshot;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "现场网络与时钟诊断周期执行异常");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(ProbeIntervalSeconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var configSnapshot = await config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var plcs = configSnapshot.PlcConnections.Where(p => p.Enabled).ToList();

        var runSlowClock = (DateTime.UtcNow - _lastSlowCheckUtc).TotalSeconds >= SlowClockIntervalSeconds;
        if (runSlowClock)
        {
            _lastSlowCheckUtc = DateTime.UtcNow;
            try
            {
                _lastNtp = await _ntpProvider.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "查询 NTP 状态失败");
            }
        }

        // 1. 独立网络探测（不进入 PLC 队列）
        foreach (var plc in plcs)
        {
            var sample = await _networkProber.ProbeAsync(plc, Math.Min(plc.TimeoutMs, 1500), cancellationToken)
                .ConfigureAwait(false);
            var window = _probeWindows.GetOrAdd(plc.Id, _ => new NetworkProbeWindow());
            window.Record(sample);

            if (runSlowClock)
            {
                await TryReadPlcClockNonIntrusiveAsync(plc, cancellationToken).ConfigureAwait(false);
            }
        }

        // 2. 结合采集器运行指标做三域归因与时间线记录
        var now = DateTime.Now;
        var trafficById = _collectorDiag.PlcTraffic
            .ToDictionary(t => t.PlcConnectionId);
        var metrics = _collectorDiag.Metrics;
        var loop = _collectorDiag.Loop;
        var spoolCount = metrics.BackfillBacklog;
        var saturatedQueues = _capacityRegistry?.Snapshot().Count(q => q.Pressure == QueuePressureLevel.Saturated) ?? 0;

        var plcViews = new List<PlcNetworkClockDiagnosticView>(plcs.Count);
        var faultInputs = new List<PlcFaultInput>(plcs.Count);

        foreach (var plc in plcs)
        {
            trafficById.TryGetValue(plc.Id, out var traffic);
            var netSummary = _probeWindows.GetOrAdd(plc.Id, _ => new NetworkProbeWindow()).Summarize();
            _lastClocks.TryGetValue(plc.Id, out var clock);

            var connected = traffic is null
                ? netSummary.TcpFailureCount == 0 && netSummary.SampleCount > 0
                : (traffic.LastSuccessAt is not null && traffic.DisconnectCount <= traffic.ReconnectCount);

            var prevDisconnects = _lastDisconnectCounts.GetOrAdd(plc.Id, traffic?.DisconnectCount ?? 0);
            if (traffic is not null && traffic.DisconnectCount > prevDisconnects)
            {
                _lastDisconnectCounts[plc.Id] = traffic.DisconnectCount;
                _retryTracker.RecordDisconnect(plc.Id);
            }

            if (traffic is not null && traffic.ReconnectCount > _retryTracker.Get(plc.Id).ReconnectCount)
            {
                _retryTracker.RecordReconnect(plc.Id);
            }

            var retrySnapshot = _retryTracker.Get(plc.Id);
            var retryCount = Math.Max(retrySnapshot.RetryCount, traffic?.ReconnectCount ?? 0);
            var disconnectCount = Math.Max(retrySnapshot.DisconnectCount, traffic?.DisconnectCount ?? 0);
            var reconnectCount = Math.Max(retrySnapshot.ReconnectCount, traffic?.ReconnectCount ?? 0);

            var readP95 = traffic?.P95DurationMs ?? 0;
            var readP99 = traffic?.P99DurationMs ?? 0;
            var failureRate = traffic?.FailureRate ?? 0;

            var faultInput = new PlcFaultInput(
                plc.Id,
                plc.Name,
                connected,
                netSummary,
                readP95,
                readP99,
                failureRate,
                retryCount,
                clock);
            faultInputs.Add(faultInput);

            var (domain, reason, preWarn, preWarnReason) = CommunicationFaultClassifier.ClassifyPlc(faultInput, _options);
            var clockDriftAlarm = clock?.OffsetSeconds is { } off && Math.Abs(off) >= _options.ClockDriftAlarmSeconds;

            RecordTimelineTransitions(plc, connected, preWarn, preWarnReason, domain, reason, now);

            plcViews.Add(new PlcNetworkClockDiagnosticView(
                plc.Id,
                plc.Name,
                plc.Host,
                plc.Port,
                plc.SwitchPortRemark,
                connected,
                netSummary.LastPingMs,
                netSummary.AvgPingMs,
                netSummary.P95PingMs,
                netSummary.LastTcpMs,
                netSummary.AvgTcpMs,
                netSummary.P95TcpMs,
                netSummary.PacketLossRate,
                retryCount,
                disconnectCount,
                reconnectCount,
                readP95,
                readP99,
                failureRate,
                clock?.PlcTime,
                clock?.ServerTime,
                clock?.OffsetSeconds,
                clock?.Status ?? PlcClockReadStatus.NotConfigured,
                clock?.SourceDescription ?? "未检测",
                clock?.Error,
                preWarn,
                preWarnReason,
                clockDriftAlarm,
                domain,
                reason,
                netSummary.LastProbeAt));
        }

        var appInput = new ApplicationHealthInput(
            loop.OverrunCount,
            saturatedQueues,
            metrics.DbWriteP95Ms,
            spoolCount);

        var classification = CommunicationFaultClassifier.ClassifySystem(faultInputs, appInput, _options);
        var timeline24h = SnapshotTimeline24h(now);

        _snapshot = new NetworkAndClockSnapshot(now, _lastNtp, plcViews, timeline24h, classification);
    }

    private async Task TryReadPlcClockNonIntrusiveAsync(PlcConnection plc, CancellationToken cancellationToken)
    {
        if (!_queueAccess.TryGetTrialQueue(plc.Id, out var queue, out _))
        {
            return;
        }

        // 冷却期或高/正常优先级队列有积压时主动让路，保证诊断零干扰正常采集
        if (queue.IsCoolingDown ||
            queue.QueueDepth(PlcQueuePriority.High) > 0 ||
            queue.QueueDepth(PlcQueuePriority.Normal) > 0)
        {
            return;
        }

        try
        {
            var adapter = new LowPriorityQueueDriverAdapter(plc.Brand, queue);
            var result = await _clockReader.ReadClockAsync(plc, adapter, cancellationToken).ConfigureAwait(false);
            _lastClocks[plc.Id] = result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "低优先级读取 PLC「{PlcName}」时钟失败", plc.Name);
        }
    }

    private void RecordTimelineTransitions(
        PlcConnection plc,
        bool connected,
        bool preWarn,
        string? preWarnReason,
        FaultDomain domain,
        string reason,
        DateTime now)
    {
        if (_lastConnectedState.TryGetValue(plc.Id, out var wasConnected))
        {
            if (wasConnected && !connected)
            {
                AddTimelineEvent(new NetworkTimelineEvent(now, plc.Id, plc.Name, "Disconnected", $"{domain}: {reason}"));
            }
            else if (!wasConnected && connected)
            {
                AddTimelineEvent(new NetworkTimelineEvent(now, plc.Id, plc.Name, "Reconnected", "通信恢复正常"));
            }
        }
        else if (!connected)
        {
            AddTimelineEvent(new NetworkTimelineEvent(now, plc.Id, plc.Name, "Disconnected", $"{domain}: {reason}"));
        }

        _lastConnectedState[plc.Id] = connected;

        var wasPreWarn = _lastPreWarningState.GetOrAdd(plc.Id, false);
        if (!wasPreWarn && preWarn && preWarnReason is not null)
        {
            AddTimelineEvent(new NetworkTimelineEvent(now, plc.Id, plc.Name, "LatencyWarning", preWarnReason));
        }

        _lastPreWarningState[plc.Id] = preWarn;
    }

    private void AddTimelineEvent(NetworkTimelineEvent ev)
    {
        lock (_timelineGate)
        {
            _timeline.Add(ev);
            var cutoff = ev.At.AddHours(-24);
            _timeline.RemoveAll(x => x.At < cutoff);
            if (_timeline.Count > MaxTimelineEvents)
            {
                _timeline.RemoveRange(0, _timeline.Count - MaxTimelineEvents);
            }
        }
    }

    private IReadOnlyList<NetworkTimelineEvent> SnapshotTimeline24h(DateTime now)
    {
        var cutoff = now.AddHours(-24);
        lock (_timelineGate)
        {
            return _timeline
                .Where(x => x.At >= cutoff)
                .OrderByDescending(x => x.At)
                .ToList();
        }
    }

    private sealed class LowPriorityQueueDriverAdapter(PlcBrand brand, PlcRequestQueue queue) : IPlcDriver
    {
        public PlcBrand Brand { get; } = brand;
        public PlcCapabilities Capabilities { get; } = new()
        {
            MaxWordsPerRead = 64,
            MaxWordsPerWrite = 0,
            Supported = PlcCapability.ReadWord
        };
        public bool IsConnected => !queue.IsCoolingDown;

        public bool TryParseAddress(string text, out PlcAddress address)
            => AddressParsers.For(Brand).TryParse(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
            => queue.ReadWordsAsync(start, wordCount, PlcQueuePriority.Low, cancellationToken);

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("诊断只读适配器禁止写入 PLC");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
