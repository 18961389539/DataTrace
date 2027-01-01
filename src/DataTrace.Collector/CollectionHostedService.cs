using System.Collections.Concurrent;
using System.Diagnostics;
using DataTrace.Domain;
using DataTrace.Domain.Acquisition;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Operations;
using DataTrace.Domain.Validation;
using DataTrace.Plc;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

public sealed class CollectionHostedService : BackgroundService, IPlcQueueAccess, INonProductionWorkGate, IShutdownParticipant, IShutdownDiagnosticParticipant
{
    private const string StartupTriggerBlockedReason = "启动时触发已有效，需现场核对并使设备先回到非触发状态";
    /// <summary>
    /// 一轮干完到下一轮开始之间至少留出的时间（毫秒）。
    /// </summary>
    /// <remarks>
    /// 按周期调度要扣掉已用的时间，扣到 0 就成了紧密循环。留 1 毫秒既不影响
    /// 最小扫描间隔（20ms）下的准点，又能避免一轮异常快时把 CPU 攥住不放。
    /// </remarks>
    private const int MinLoopIdleMs = 1;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPlcDriverFactory _driverFactory;
    private readonly StationCollectPipeline _pipeline;
    private readonly IPendingWriteBackStore _pending;
    private readonly ISpoolStore _spool;
    private readonly IEmergencyCacheStore? _emergencyCache;
    private readonly IRuntimeStatusHub _status;
    private readonly ICollectorDiagnostics _diagnostics;
    private readonly PlcWriteGuardRegistry _writeGuards;
    private readonly ILogger<CollectionHostedService> _logger;
    private readonly CollectStageRunner _stages;
    private readonly CollectionRecoveryBarrier _recoveryBarrier;
    // 在途工站任务登记表：统一顺序「登记任务 → 启动任务 → 执行任务 → 写入结果 → 标记完成」
    // （审计 Q04：杜绝「启动 → 完成 → 才登记」的竞态；停机时有限收尾 + 安全收尾）。
    private readonly StationTaskRegistry _tasks;
    private readonly StationIsolationGovernor _stationIsolation;
    // 采集任务队列容量（改进项 5）：在途任务 + 被推迟触发共享一份预算，饱和后暂停调度新任务。
    private readonly QueueCapacityGuard _collectCapacity;
    // 日志队列（改进项 5）：有界环形缓冲，满则挤出最旧但保留最老任务信息。
    private readonly BoundedLogQueue _logQueue;
    // 六类队列容量登记表：PLC/采集/补传/MES/实时/日志共用，诊断页与报警读同一份。
    private readonly QueueCapacityRegistry? _capacityRegistry;
    private readonly CollectionScheduler _scheduler;
    // 每台 PLC 独立的连接健康档案：状态机、熔断连击与故障影响范围按连接隔离（改进项 4）。
    private readonly PlcConnectionHealthRegistry _health = new();
    // 并发字典：采集循环在改（配置变更时重建连接），试读从外部读 —— 普通 Dictionary 在并发读写会抛。
    private readonly ConcurrentDictionary<int, PlcRequestQueue> _queues = new();
    private readonly ConcurrentDictionary<int, HeartbeatState> _heartbeats = new();
    // One polling job per connection. A stalled PLC never holds up another connection's
    // next scan; its own queue remains serial and cannot accumulate polling jobs.
    private readonly ConcurrentDictionary<int, Task<PlcPollRound>> _pollRounds = new();
    private readonly ConcurrentDictionary<int, StartupTriggerGate> _startupTriggerGates = new();
    private readonly ConcurrentDictionary<int, DeviceAlarmSample> _deviceAlarmSamples = new();
    private readonly object _startupTriggerGateLock = new();

    private sealed record DeviceAlarmSample(
        string Address,
        bool TriggerWhenTrue,
        bool BitValue,
        DateTime ObservedAtUtc,
        DateTime ObservedAtLocal);
    private long _completedScanMs;
    private long _completedHeartbeatMs;
    private readonly Dictionary<int, string> _signatures = new();
    private readonly WarningThrottle _warnings = new();
    private readonly DataTrace.Application.Configuration.IConfigurationRuntimeReloadState? _reloadState;
    private readonly PlcRecordingCoordinator? _recordingCoordinator;
    private readonly TimeProvider _clock;
    private AppConfigurationSnapshot? _snapshot;
    private int _configVersion = -1;
    private bool _recoveryReady;
    // 停机流程（改进项 3）：停止接受新触发后不再开新任务、不再重建队列；
    // _sequencedStop 表示阶段 1-5 已由停机流水线收尾，框架 StopAsync 只停扫描循环即可。
    private volatile bool _stopIntake;
    private volatile bool _sequencedStop;
    private IReadOnlyList<string> _timedOutIncompleteTasks = [];

    public CollectionHostedService(
        IServiceScopeFactory scopeFactory,
        IPlcDriverFactory driverFactory,
        StationCollectPipeline pipeline,
        IPendingWriteBackStore pending,
        ISpoolStore spool,
        IRuntimeStatusHub status,
        ICollectorDiagnostics diagnostics,
        ILogger<CollectionHostedService> logger,
        QueueCapacityRegistry? capacityRegistry = null,
        PlcWriteGuardRegistry? writeGuards = null,
        StationIsolationGovernor? stationIsolation = null,
        CollectionScheduler? scheduler = null,
        DataTrace.Application.Configuration.IConfigurationRuntimeReloadState? reloadState = null,
        IEmergencyCacheStore? emergencyCache = null,
        TimeProvider? timeProvider = null,
        PlcRecordingCoordinator? recordingCoordinator = null)
    {
        _reloadState = reloadState;
        _recordingCoordinator = recordingCoordinator;
        _clock = timeProvider ?? TimeProvider.System;
        _scopeFactory = scopeFactory;
        _driverFactory = driverFactory;
        _pipeline = pipeline;
        _pending = pending;
        _spool = spool;
        _emergencyCache = emergencyCache;
        _status = status;
        _diagnostics = diagnostics;
        _writeGuards = writeGuards ?? new PlcWriteGuardRegistry();
        _logger = logger;
        _stages = new CollectStageRunner(logger);
        _recoveryBarrier = new CollectionRecoveryBarrier(scopeFactory, status, logger);
        _tasks = new StationTaskRegistry(logger: logger);
        // 诊断页/策略配置必须看到采集器实际使用的隔离对象，不能各自 new 一份。
        _stationIsolation = stationIsolation ?? new StationIsolationGovernor();
        _scheduler = scheduler ?? new CollectionScheduler();
        _capacityRegistry = capacityRegistry;
        _collectCapacity = new QueueCapacityGuard(
            QueueCapacityKeys.CollectTask,
            "采集任务队列",
            SystemDefaults.CollectTaskQueueCapacity);
        _logQueue = new BoundedLogQueue(
            QueueCapacityKeys.Log,
            "日志队列",
            SystemDefaults.LogQueueCapacity);
        capacityRegistry?.Register(_collectCapacity);
        capacityRegistry?.Register(_logQueue.Guard);
    }

    /// <summary>采集任务队列容量守卫：在途 + 推迟触发共享一份预算。</summary>
    public QueueCapacityGuard CollectCapacity => _collectCapacity;

    /// <summary>工站级故障隔离治理器：每个工站独立的超时、取消、熔断、容量与并发状态。</summary>
    public StationIsolationGovernor StationIsolation => _stationIsolation;

    /// <summary>独立调度器：当前仅影子计算计划并记录与线上执行的差值，策略尚未切换到线上执行。</summary>
    public CollectionScheduler Scheduler => _scheduler;

    /// <summary>慢工站/积压/熔断期间优先削减非生产试读与图表刷新。</summary>
    public bool IsThrottled(int plcConnectionId, NonProductionWorkKind kind, out string? reason)
    {
        if (_scheduler.IsPlcDegraded(plcConnectionId, out reason))
        {
            return true;
        }

        var stationIds = _snapshot?.Stations
            .Where(station => station.PlcConnectionId == plcConnectionId)
            .Select(station => station.Id)
            .ToHashSet() ?? [];
        foreach (var snapshot in _stationIsolation.Snapshots())
        {
            if ((stationIds.Contains(snapshot.StationId) || _scheduler.IsStationOnPlc(snapshot.StationId, plcConnectionId))
                && snapshot.CircuitState != StationCircuitState.Closed)
            {
                reason = $"PLC {plcConnectionId} 存在熔断工站（工站 {snapshot.StationId}），暂停非生产试读与图表刷新";
                return true;
            }
        }

        reason = null;
        return false;
    }

    /// <summary>日志队列（有界，满则挤出最旧但保留最老任务信息）。</summary>
    public BoundedLogQueue LogQueue => _logQueue;

    internal IReadOnlyDictionary<int, PlcRequestQueue> Queues => _queues;

    internal bool HasArmedStartupTrigger(int stationId)
    {
        lock (_startupTriggerGateLock)
        {
            return _startupTriggerGates.TryGetValue(stationId, out var gate) && gate.Armed;
        }
    }

    /// <summary>
    /// 试读用：取该 PLC 现成的队列 —— 队列是这台 PLC 的唯一连接收口，自己新建一个会和扫描抢连接。
    /// </summary>
    /// <remarks>
    /// 取不到是常态而非异常：采集关闭时主循环直接 continue，压根不会建队列。
    /// 所以这里给出可读原因，让页面把按钮禁掉并说清为什么，而不是点下去才失败。
    /// </remarks>
    public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue queue, out string? reason)
    {
        if (_queues.TryGetValue(plcConnectionId, out var found))
        {
            queue = found;
            reason = null;
            return true;
        }

        queue = null!;
        reason = _snapshot is null
            ? "采集尚未读到配置，请稍后再试。"
            : !_snapshot.Settings.CollectEnabled
                ? "采集已关闭：PLC 连接未建立，无法试读。请先开启采集。"
                : "该工站所属的 PLC 尚未建立连接，无法试读。";
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("采集服务已启动");
        await NgStreakStartup.EnsureAsync(_scopeFactory, _status, _logger, stoppingToken).ConfigureAwait(false);

        // First scan waits for complete reconciliation; a Deferred intent is a durable readiness block.
        _recoveryReady = await ReconcileBeforeCollectionAsync(stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            var roundSw = Stopwatch.StartNew();
            // 这一轮"干活"花了多久，不含随后的等待。null 表示还没记（异常轮次由 catch 补记）。
            long? workMs = null;
            var scanMs = 0L;
            var heartbeatMs = 0L;
            var stats = ScanStats.None;
            var timing = false;
            try
            {
                if (!_recoveryReady)
                {
                    _recoveryReady = await ReconcileBeforeCollectionAsync(stoppingToken).ConfigureAwait(false);
                    if (!_recoveryReady)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), _clock, stoppingToken).ConfigureAwait(false);
                        continue;
                    }
                }
                _status.NoteCollectorTick();
                await using var scope = _scopeFactory.CreateAsyncScope();
                var configRepo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
                var version = await configRepo.GetVersionAsync(stoppingToken).ConfigureAwait(false);
                if (_snapshot is null || version != _configVersion)
                {
                    _snapshot = await configRepo.GetSnapshotAsync(stoppingToken).ConfigureAwait(false);
                }

                var snapshot = _snapshot;
                if (snapshot is null)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), _clock, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                _reloadState?.MarkLoaded(snapshot.Version, snapshot.ConfigurationRevisionId);

                if (!snapshot.Settings.CollectEnabled)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), _clock, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                timing = true;
                await EnsureQueuesAsync(snapshot, stoppingToken).ConfigureAwait(false);

                // EnsureQueuesAsync can defer a connection swap while an old scan/work round
                // drains. Never dispatch the new snapshot through the previous target's queue.
                if (_configVersion != snapshot.Version)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(20), _clock, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                stats = await ScanTriggersAsync(snapshot, stoppingToken).ConfigureAwait(false);
                // Network durations come from completed connection rounds, not from the
                // scheduler's short dispatch pass. Heartbeats share each PLC's polling job.
                scanMs = _completedScanMs;
                heartbeatMs = _completedHeartbeatMs;

                // 先取读数，再等。以前是在 finally 里读秒表，而 finally 跑在等待之后 ——
                // 于是"每轮工作耗时"恒等于扫描间隔（实测：平均 200ms、配置 200ms、28 轮超时，
                // 而同一页上扫描与心跳都是 0ms，那 200ms 就是等待本身），
                // "超时"因此永远在报，这一页也就失去了意义。
                workMs = roundSw.ElapsedMilliseconds;

                // 扫描间隔是**周期**（见 HelpTexts.ScanInterval：轮询 PLC 的周期）：扣掉这一轮已经
                // 花掉的时间，而不是干完活再整个等一遍。后者会让实际周期变成"工作 + 间隔"，
                // 工作量一涨，采样就悄悄变慢，而设置页上的数字还写着原值。
                var interval = Math.Max(SettingsLimits.MinScanIntervalMs, snapshot.Settings.ScanIntervalMs);
                var idleMs = Math.Max(interval - workMs.Value, MinLoopIdleMs);
                await Task.Delay(TimeSpan.FromMilliseconds(idleMs), _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 记在 1 秒重试等待之前：否则这一轮的工作量会把那 1 秒一起算进去。
                workMs = roundSw.ElapsedMilliseconds;
                _logger.LogError(ex, "采集扫描循环异常");
                await Task.Delay(TimeSpan.FromSeconds(1), _clock, stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                // 放在 finally 里：抛异常的那一轮同样要留痕 —— 恰恰是它最需要被看见。
                // 采集关闭或还没读到配置的轮次不算（timing=false）：那时"这一轮没干活"是设计如此，
                // 记进去会把诊断页的均值拉低，看着像采集变快了。
                if (timing && workMs is { } spent && _snapshot is { } current)
                {
                    // 与诊断页同一份数字，交给监控端聚合出轮次耗时的 P95/P99。
                    CollectMetrics.RecordPollRound(spent);
                    PublishDiagnostics(current, spent, scanMs, heartbeatMs, stats);
                }
            }
        }
    }

    /// <summary>把这一轮的耗时与各 PLC 的请求流水交给诊断页。</summary>
    private void PublishDiagnostics(
        AppConfigurationSnapshot snapshot,
        long workMs,
        long scanMs,
        long heartbeatMs,
        ScanStats stats)
    {
        static PlcExchangeView Map(PlcExchange exchange) => new(
            exchange.At,
            exchange.Kind == PlcExchangeKind.Write,
            exchange.Address,
            exchange.WordCount,
            exchange.DurationMs,
            exchange.Ok,
            exchange.Error,
            exchange.Values,
            exchange.TimedOut);

        foreach (var plc in snapshot.PlcConnections.Where(x => x.Enabled))
        {
            if (!_queues.TryGetValue(plc.Id, out var queue))
            {
                continue;
            }

            var traffic = queue.Traffic.Snapshot();
            _diagnostics.PublishPlcTraffic(new PlcTrafficView(
                plc.Id,
                plc.Name,
                traffic.TotalCount,
                traffic.FailureCount,
                traffic.LastDurationMs,
                traffic.MaxDurationMs,
                traffic.LastSuccessAt,
                traffic.Recent.Select(Map).ToList(),
                // 失败另存的那一份：否则几十条流水一冲，标题里的"失败 N"就再没有下文。
                traffic.RecentFailures.Select(Map).ToList(),
                traffic.AverageDurationMs,
                traffic.P95DurationMs,
                traffic.P99DurationMs,
                traffic.TimeoutCount,
                traffic.DisconnectCount,
                traffic.ReconnectCount));
        }

        _diagnostics.PublishLoopTick(new CollectorLoopTick(
            DateTime.Now,
            snapshot.Settings.ScanIntervalMs,
            workMs,
            scanMs,
            heartbeatMs,
            _queues.Count,
            stats.Triggered,
            stats.CoolingDownPlcs,
            stats.SkippedStations));

        var schedule = _scheduler.Snapshot();
        _diagnostics.PublishPlcScanLatencies(schedule.PlcScanMetrics?.Values
            .Select(item => new PlcScanLatencyView(
                item.PlcConnectionId,
                item.PlcName,
                item.SampleCount,
                item.AverageMs,
                item.P95Ms,
                item.P99Ms,
                item.MaxMs,
                item.MissedCount,
                item.SkipReasons))
            .OrderBy(item => item.PlcConnectionId)
            .ToList() ?? []);
        _diagnostics.PublishScheduleShadow(schedule.Shadow is { } shadow
            ? new CollectionScheduleShadowView(
                shadow.ComparedRounds,
                shadow.CumulativeOrderMismatchCount,
                shadow.PlannedOrder,
                shadow.ActualOrder,
                shadow.PlannedSkipped,
                shadow.ActualSkipped,
                shadow.PlannedSkipReasons,
                shadow.ActualSkipReasons,
                shadow.QueueAgeMs,
                shadow.TailLatencyMs,
                shadow.PolicyAppliedToExecution)
            : null);

        var stationLookup = snapshot.Stations.ToDictionary(station => station.Id);
        var isolations = snapshot.Stations
            .Select(station => _stationIsolation.Snapshot(station.Id))
            .Select(item =>
            {
                stationLookup.TryGetValue(item.StationId, out var station);
                return new StationIsolationView(
                    item.StationId,
                    station?.Code ?? item.StationId.ToString(),
                    station?.Name ?? "",
                    item.CircuitState.ToString(),
                    item.ActiveCount,
                    item.QueuedCount,
                    item.FailureStreak,
                    item.RejectedCount,
                    item.TimeoutCount,
                    item.RetryCount,
                    item.LastFailureAtUtc,
                    item.LastFailureReason,
                    item.CircuitOpenUntilUtc);
            })
            .OrderBy(item => item.StationId)
            .ToList();
        _diagnostics.PublishStationIsolations(isolations);
    }

    /// <summary>一轮扫描里"该触发但没触发"的分布。数字本身比日志更能说明问题出在哪一类。</summary>
    private readonly record struct ScanStats(int Triggered, int CoolingDownPlcs, int SkippedStations)
    {
        public static ScanStats None { get; } = new(0, 0, 0);
    }

    private async Task EnsureQueuesAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken)
    {
        // 停机后不再重建队列：阶段 5 释放掉的连接收口不能被空闲扫描轮又拉起来。
        if (_stopIntake)
        {
            return;
        }

        if (_configVersion != snapshot.Version)
        {
            PruneStartupTriggerGates(snapshot);
        }

        if (_configVersion == snapshot.Version && _queues.Count > 0)
        {
            return;
        }

        var desired = snapshot.PlcConnections.Where(x => x.Enabled).ToList();
        var signatures = desired.ToDictionary(p => p.Id, p => PlcConnectionSignature.GroupOf(desired, p));

        WarnLineTopology(snapshot);

        // 需要拆掉的：已停用/已删除的连接，以及连接参数变了的连接。
        var obsolete = _queues.Keys
            .Where(id => !signatures.TryGetValue(id, out var signature)
                         || _signatures.GetValueOrDefault(id) != signature)
            .ToList();

        if (obsolete.Count > 0 && (!_tasks.IsEmpty
            || obsolete.Any(id => _pollRounds.TryGetValue(id, out var round) && !round.IsCompleted)))
        {
            // 有采集任务正在用这些队列，等它跑完再换，避免把请求丢在半路。
            return;
        }

        // 只重建需要换的连接：其余连接保持原样，不会因为"改了一个点位"就全体断线重连。
        var retiredQueues = new HashSet<PlcRequestQueue>();
        foreach (var id in obsolete)
        {
            if (_queues.TryRemove(id, out var queue))
            {
                retiredQueues.Add(queue);
            }

            _heartbeats.TryRemove(id, out _);
            _pollRounds.TryRemove(id, out _);
            _signatures.Remove(id);
            // 连接没了就把它的流水一起撤掉，否则诊断页会一直挂着一台已经不存在的 PLC。
            _diagnostics.ForgetPlc(id);
            _health.Remove(id);
        }

        foreach (var queue in retiredQueues)
        {
            if (_queues.Values.Any(existing => ReferenceEquals(existing, queue)))
            {
                continue;
            }

            await queue.DisposeAsync().ConfigureAwait(false);
        }

        // 需要新建的：还没有队列的连接。签名已记录说明上一轮建过（可能失败），不重复重试。
        var pending = desired
            .Where(p => !_queues.ContainsKey(p.Id) && _signatures.GetValueOrDefault(p.Id) != signatures[p.Id])
            .ToList();

        if (obsolete.Count == 0 && pending.Count == 0)
        {
            if (_configVersion != snapshot.Version)
            {
                // 版本变了但连接本身没变（改的是工站点位/曲线/设置）：连接不动，只认下新版本号。
                _configVersion = snapshot.Version;
                RefreshStationStatuses(snapshot);
                _logger.LogDebug("配置版本 {Version} 变更未影响 PLC 连接，保留现有连接", snapshot.Version);
            }

            return;
        }

        foreach (var plc in pending.OrderBy(p => p.Id))
        {
            var primaryId = PlcPhysicalEndpoint.PrimaryId(desired, plc);
            if (primaryId != plc.Id && _queues.TryGetValue(primaryId, out var shared))
            {
                _queues[plc.Id] = shared;
                var sharedHealth = _health.Register(plc.Id, plc.Name);
                PublishPlcHealth(sharedHealth);
                _signatures[plc.Id] = signatures[plc.Id];
                _logger.LogInformation(
                    "PLC {Name}（{Host}:{Port}）与连接 {PrimaryId} 共用同一条物理连接",
                    plc.Name, plc.Host, plc.Port, primaryId);
                continue;
            }

            try
            {
                var innerDriver = _driverFactory.Create(plc);
                var owns = plc.Brand != PlcBrand.Simulator;
                IPlcDriver driver = _recordingCoordinator is null
                    ? innerDriver
                    : new RecordingPlcDriver(plc.Id, innerDriver, _recordingCoordinator, owns);
                // 每条连接必须带上自己的 ConnectionId：容量守卫键、遥测与诊断都按它隔离，
                // 默认构造的 ConnectionId=0 会让多台 PLC 共用同一个容量键。
                // 优先级配额保留默认 4:2:1，确保正常采集始终保有最低配额。
                var queue = new PlcRequestQueue(driver, new PlcQueueOptions { ConnectionId = plc.Id }, _recordingCoordinator is not null || owns);
                _queues[plc.Id] = queue;
                _capacityRegistry?.Register(queue.Capacity);
                var health = driver.IsConnected
                    ? _health.ReportSuccess(plc.Id, plc.Name)
                    : _health.Register(plc.Id, plc.Name);
                PublishPlcHealth(health);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "创建 PLC 连接 {Name} 失败", plc.Name);
                var health = _health.ReportFailure(plc.Id, plc.Name, ex.Message, failureStreak: 1, cooldownUntil: null);
                PublishPlcHealth(health);
            }

            // 无论成败都记下签名：失败的连接等配置再变时重试，而不是每个扫描周期都重来一次。
            _signatures[plc.Id] = signatures[plc.Id];
        }

        RefreshStationStatuses(snapshot);

        _configVersion = snapshot.Version;
        _status.SetActiveRecipe(snapshot.ActiveRecipe?.Code, snapshot.ActiveRecipe?.Name);
        _logger.LogInformation("已加载配置版本 {Version}，PLC {PlcCount}（本轮重建 {Rebuilt} 台），工站 {StationCount}",
            snapshot.Version, _queues.Count, obsolete.Count, snapshot.Stations.Count);
    }

    private void RefreshStationStatuses(AppConfigurationSnapshot snapshot)
    {
        // 故障影响范围：按拓扑把启用工站挂到各自 PLC 名下（只随配置变化，不随故障抖动）。
        foreach (var group in snapshot.Stations.Where(s => s.Enabled).GroupBy(s => s.PlcConnectionId))
        {
            var codes = group.OrderBy(s => s.Sequence).ThenBy(s => s.Code, StringComparer.Ordinal)
                .Select(s => s.Code).ToList();
            var health = _health.SetAffectedStations(group.Key, codes);
            PublishPlcHealth(health);
        }

        var activeAlarmById = snapshot.Stations
            .Where(s => s.Enabled)
            .SelectMany(s => s.Alarms.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress)))
            .ToDictionary(a => a.Id);
        foreach (var (staleAlarmId, cachedSample) in _deviceAlarmSamples.ToList())
        {
            if (!activeAlarmById.TryGetValue(staleAlarmId, out var latestAlarm)
                || !string.Equals(cachedSample.Address, latestAlarm.PlcAddress!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                _deviceAlarmSamples.TryRemove(staleAlarmId, out _);
            }
            else if (cachedSample.TriggerWhenTrue != latestAlarm.TriggerWhenTrue)
            {
                _deviceAlarmSamples[staleAlarmId] = cachedSample with { TriggerWhenTrue = latestAlarm.TriggerWhenTrue };
            }
        }

        foreach (var station in snapshot.Stations)
        {
            var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
            var hasDirectAlarms = station.Enabled && station.Alarms.Any(a => a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress));
            _status.UpsertStation(new StationRuntimeStatus
            {
                StationId = station.Id,
                StationCode = station.Code,
                StationName = station.Name,
                Sequence = station.Sequence,
                State = !station.Enabled
                    ? StationRuntimeState.Disabled
                    : previous?.State is StationRuntimeState.Busy or StationRuntimeState.Fault
                        ? previous.State
                        : StationRuntimeState.Idle,
                LastPalletCode = previous?.LastPalletCode,
                LastSerialNo = previous?.LastSerialNo,
                LastResultCode = previous?.LastResultCode,
                LastJudgement = previous?.LastJudgement ?? Judgement.None,
                LastCompleteTime = previous?.LastCompleteTime,
                LastPieceGap = previous?.LastPieceGap,
                LastDurationMs = previous?.LastDurationMs,
                LastError = previous?.LastError,
                LastMonthKey = previous?.LastMonthKey,
                LastRecordId = previous?.LastRecordId,
                LastWriteBackAttempts = previous?.LastWriteBackAttempts ?? 0,
                LastWriteBackOk = previous?.LastWriteBackOk ?? false,
                DeviceStateCode = !string.IsNullOrWhiteSpace(station.DeviceStateAddress) ? previous?.DeviceStateCode : null,
                DeviceState = !string.IsNullOrWhiteSpace(station.DeviceStateAddress) ? previous?.DeviceState : null,
                DeviceStateUpdatedAt = !string.IsNullOrWhiteSpace(station.DeviceStateAddress) ? previous?.DeviceStateUpdatedAt : null,
                LiveDeviceAlarms = hasDirectAlarms ? BuildLiveDeviceAlarmsFor(station) : [],
                LastTags = previous?.LastTags ?? [],
                LastCurves = previous?.LastCurves ?? []
            });
        }
    }

    private void PruneStartupTriggerGates(AppConfigurationSnapshot snapshot)
    {
        var activeStationIds = snapshot.Stations
            .Where(x => x.Enabled && AcquisitionStrategyConfig.RequiresPlcTrigger(x))
            .Select(x => x.Id)
            .ToHashSet();
        lock (_startupTriggerGateLock)
        {
            foreach (var stationId in _startupTriggerGates.Keys)
            {
                if (!activeStationIds.Contains(stationId))
                {
                    _startupTriggerGates.TryRemove(stationId, out _);
                }
            }
        }
    }

    /// <summary>
    /// New process/target must observe a non-trigger state before treating an active value as a new event.
    /// Returns true while the startup gate blocks an active trigger.
    /// </summary>
    private bool ObserveStartupTrigger(
        Station station,
        PlcConnection plc,
        short observedValue,
        out bool firstActiveObservation)
    {
        firstActiveObservation = false;
        var targetKey = $"{ConfirmationTargetFingerprint.Of(plc)}|{station.TriggerAddress}|{station.TriggerValue}|{station.EventIdAddress}|{station.ConfirmationRequestAddress}|{station.ConfirmationAckAddress}";
        lock (_startupTriggerGateLock)
        {
            _startupTriggerGates.TryGetValue(station.Id, out var gate);
            if (gate is null || gate.TargetKey != targetKey)
            {
                var hadStartupGateFault = gate?.BlockedByStartupGate == true;
                gate = new StartupTriggerGate(targetKey)
                {
                    // A prior startup-gate fault still belongs to this station. If the target
                    // changes and the new target is observed inactive, that observation is
                    // enough to clear only that gate-owned fault.
                    BlockedByStartupGate = hadStartupGateFault
                };
                _startupTriggerGates[station.Id] = gate;
            }

            if (observedValue != station.TriggerValue)
            {
                gate.Armed = true;
                if (gate.BlockedByStartupGate)
                {
                    gate.BlockedByStartupGate = false;
                    ClearStartupTriggerFault(station);
                }

                return false;
            }

            if (gate.Armed)
            {
                return false;
            }

            if (!gate.BlockedByStartupGate)
            {
                gate.BlockedByStartupGate = true;
                firstActiveObservation = true;
            }

            return true;
        }
    }

    private void SetStartupTriggerFault(Station station)
    {
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = StationRuntimeState.Fault,
            LastPalletCode = previous?.LastPalletCode,
            LastSerialNo = previous?.LastSerialNo,
            LastResultCode = previous?.LastResultCode,
            LastJudgement = previous?.LastJudgement ?? Judgement.None,
            LastCompleteTime = previous?.LastCompleteTime,
            LastPieceGap = previous?.LastPieceGap,
            LastDurationMs = previous?.LastDurationMs,
            LastError = StartupTriggerBlockedReason,
            LastMonthKey = previous?.LastMonthKey,
            LastRecordId = previous?.LastRecordId,
            LastWriteBackAttempts = previous?.LastWriteBackAttempts ?? 0,
            LastWriteBackOk = previous?.LastWriteBackOk ?? false,
            DeviceStateCode = previous?.DeviceStateCode,
            DeviceState = previous?.DeviceState,
            DeviceStateUpdatedAt = previous?.DeviceStateUpdatedAt,
            LiveDeviceAlarms = previous?.LiveDeviceAlarms ?? [],
            LastTags = previous?.LastTags ?? [],
            LastCurves = previous?.LastCurves ?? []
        });
    }

    private void ClearStartupTriggerFault(Station station)
    {
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        // Only undo the fault this gate itself published. Pending/spool and unrelated faults
        // remain visible until their own recovery path completes.
        if (previous is null || previous.State != StationRuntimeState.Fault || previous.LastError != StartupTriggerBlockedReason)
        {
            return;
        }

        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = StationRuntimeState.Idle,
            LastPalletCode = previous.LastPalletCode,
            LastSerialNo = previous.LastSerialNo,
            LastResultCode = previous.LastResultCode,
            LastJudgement = previous.LastJudgement,
            LastCompleteTime = previous.LastCompleteTime,
            LastPieceGap = previous.LastPieceGap,
            LastDurationMs = previous.LastDurationMs,
            LastError = null,
            LastMonthKey = previous.LastMonthKey,
            LastRecordId = previous.LastRecordId,
            LastWriteBackAttempts = previous.LastWriteBackAttempts,
            LastWriteBackOk = previous.LastWriteBackOk,
            DeviceStateCode = previous.DeviceStateCode,
            DeviceState = previous.DeviceState,
            DeviceStateUpdatedAt = previous.DeviceStateUpdatedAt,
            LiveDeviceAlarms = previous.LiveDeviceAlarms,
            LastTags = previous.LastTags,
            LastCurves = previous.LastCurves
        });
    }

    /// <summary>同一个问题最多每分钟记一条：采集循环很快，配置类告警不能每轮都刷。</summary>
    private void WarnSkipped(string key, string message)
    {
        if (_warnings.ShouldWarn(key))
        {
            _logger.LogWarning("{Message}", message);
        }
    }

    /// <summary>
    /// 启动恢复屏障：七步全部完成后才允许首次扫描。
    /// 页面在步骤推进期间显示“恢复中”，不会提前显示运行态。
    /// </summary>
    private async Task<bool> ReconcileBeforeCollectionAsync(CancellationToken cancellationToken)
    {
        var report = await _recoveryBarrier.RunAsync(new HostRecoveryPlcProbe(this), cancellationToken).ConfigureAwait(false);
        return report.IsReady;
    }

    private async Task<bool> HasEmergencyPendingForStationAsync(int stationId, CancellationToken cancellationToken)
    {
        if (_emergencyCache is null || !_emergencyCache.IsConfigured)
        {
            return false;
        }

        try
        {
            var entries = await _emergencyCache.ListEntriesAsync(cancellationToken).ConfigureAwait(false);
            return entries.Any(entry => entry.StationId == stationId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 恢复第 6 步：实际读取 PLC 当前触发状态（不是查数据库推断设备身份）。
    /// 每台 PLC 独立并发观测并设观测上限：一台无响应的 PLC 不能拖住健康 PLC 的恢复与扫描，
    /// 未在时限内确认的连接单独标出，由既有扫描超时/熔断继续保护对应工站。
    /// </summary>
    internal async Task<RecoveryStepResult> ConfirmPlcStateForRecoveryAsync(
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        await EnsureQueuesAsync(snapshot, cancellationToken).ConfigureAwait(false);
        if (_stopIntake)
        {
            return RecoveryStepResult.Failure(RecoveryStep.ConfirmPlcState, "服务正在停机，未确认 PLC 当前状态");
        }

        var enabledPlcs = snapshot.PlcConnections.Where(x => x.Enabled).ToList();
        var stationsByPlc = snapshot.Stations
            .Where(x => x.Enabled && AcquisitionStrategyConfig.RequiresPlcTrigger(x))
            .GroupBy(x => x.PlcConnectionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var observations = new ConcurrentBag<(string Plc, int Readable, int Active, int Inactive, int Skipped, string? Error)>();
        var pending = new List<Task>();
        foreach (var plc in enabledPlcs)
        {
            if (!PlcPhysicalEndpoint.IsPrimary(enabledPlcs, plc))
            {
                continue;
            }

            if (!_queues.TryGetValue(plc.Id, out var queue))
            {
                observations.Add((plc.Name, 0, 0, 0, stationsByPlc.GetValueOrDefault(plc.Id)?.Count ?? 0, "PLC 连接未建立"));
                continue;
            }

            var sharedIds = PlcPhysicalEndpoint.SharedIds(enabledPlcs, plc.Id).ToHashSet();
            var stations = snapshot.Stations
                .Where(x => x.Enabled && sharedIds.Contains(x.PlcConnectionId) && AcquisitionStrategyConfig.RequiresPlcTrigger(x))
                .ToList();
            pending.Add(ObservePlcStateAsync(plc, queue, stations, observations, cancellationToken));
        }

        if (pending.Count > 0)
        {
            // 每台 PLC 的观测有上限；超时的读请求留在队列中由驱动超时/停机回收，
            // 不取消也不阻塞其他 PLC —— 与独立轮询隔离语义一致。
            var observationTimeout = TimeSpan.FromMilliseconds(800);
            var all = Task.WhenAll(pending);
            await Task.WhenAny(all, Task.Delay(observationTimeout, cancellationToken)).ConfigureAwait(false);
            _ = all.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        var totalReadable = observations.Sum(x => x.Readable);
        var active = observations.Sum(x => x.Active);
        var inactive = observations.Sum(x => x.Inactive);
        var skipped = observations.Sum(x => x.Skipped);
        var unconfirmed = observations.Count(x => x.Error is not null);
        var summary = $"已确认 PLC 当前状态：触发有效 {active} 站，非触发 {inactive} 站"
                      + (skipped > 0 ? $"，跳过 {skipped} 站（不可读地址/未启用）" : "")
                      + (unconfirmed > 0
                          ? $"，未在限时内确认 {unconfirmed} 台（{string.Join("；", observations.Where(x => x.Error is not null).Select(x => $"{x.Plc}：{x.Error}").Take(3))}），对应工站由扫描超时与熔断保护"
                          : "");
        if (unconfirmed > 0)
        {
            _logger.LogWarning("恢复屏障：{Summary}", summary);
        }
        else
        {
            _logger.LogInformation("恢复屏障：{Summary}", summary);
        }

        return RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, summary, totalReadable);
    }

    private async Task ObservePlcStateAsync(
        PlcConnection plc,
        PlcRequestQueue queue,
        IReadOnlyList<Station> stations,
        ConcurrentBag<(string Plc, int Readable, int Active, int Inactive, int Skipped, string? Error)> observations,
        CancellationToken cancellationToken)
    {
        var readable = 0;
        var active = 0;
        var inactive = 0;
        var skipped = 0;
        string? error = null;
        try
        {
            foreach (var station in stations)
            {
                if (!queue.Driver.TryParseAddress(station.TriggerAddress, out var address) || address.IsBit)
                {
                    skipped++;
                    continue;
                }

                var words = await queue.ReadWordsAsync(address, 1, cancellationToken).ConfigureAwait(false);
                if (words.Length == 0)
                {
                    skipped++;
                    continue;
                }

                readable++;
                if (unchecked((short)words[0]) == station.TriggerValue)
                {
                    active++;
                }
                else
                {
                    inactive++;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        observations.Add((plc.Name, readable, active, inactive, skipped, error));
    }

    private sealed class HostRecoveryPlcProbe(CollectionHostedService host) : IRecoveryPlcProbe
    {
        public Task<RecoveryStepResult> ConfirmCurrentStateAsync(
            AppConfigurationSnapshot snapshot,
            CancellationToken cancellationToken = default)
            => host.ConfirmPlcStateForRecoveryAsync(snapshot, cancellationToken);
    }

    /// <summary>
    /// 产线拓扑自检：首站/末站缺失或重复、顺序冲突都会让采集端表现得很怪
    /// （会话永不关闭、同一托盘多个序列号、误报跳站），这里按配置版本变化记一条日志说清楚。
    /// </summary>
    private void WarnLineTopology(AppConfigurationSnapshot snapshot)
    {
        var enabled = snapshot.Stations.Where(x => x.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return;
        }

        if (enabled.Count(x => x.IsFirstStation) == 0)
        {
            WarnSkipped("line_no_first",
                "配置里没有任何启用的首站：托盘不会建立会话，采集记录会按「未找到在制托盘会话（可能跳站）」处理");
        }

        if (enabled.Count(x => x.IsLastStation) == 0)
        {
            WarnSkipped("line_no_last",
                "配置里没有任何启用的末站：托盘会话永远不会关闭，在制托盘只会增不会减，MES 也不会收到上报");
        }

        var firstStations = enabled.Where(x => x.IsFirstStation).ToList();
        if (firstStations.Count == 1)
        {
            var first = firstStations[0];
            var beforeFirst = enabled.Where(x => x.Sequence < first.Sequence).ToList();
            if (beforeFirst.Count > 0)
            {
                WarnSkipped("line_before_first",
                    $"启用工站 {string.Join("、", beforeFirst.Select(x => x.Code))} 的顺序在首站 {first.Code} 之前：" +
                    "仿真若从顺序最小站开跑，会先建孤儿会话，再到首站触发会话抢占；请把首站改到最前，或禁用这些站");
            }
        }

        foreach (var group in enabled.GroupBy(x => x.Sequence).Where(g => g.Count() > 1))
        {
            WarnSkipped($"line_seq_{group.Key}",
                $"产线顺序 {group.Key} 被多个启用的工站共用（{string.Join("、", group.Select(x => x.Code))}）：" +
                "顺序决定前后站与跳站判定的口径，请改成互不相同");
        }
    }

    /// <summary>把健康档案发布到状态面板；hub 按字段去重，同一状态的重复观测不触发 Changed。</summary>
    private void PublishPlcHealth(PlcConnectionHealth health)
        => _status.UpsertPlc(_health.ToStatus(health));

    /// <summary>本连接熔断器的冷却截止（换算成墙上时钟）；不在冷却期时为 null。</summary>
    private static DateTime? CooldownUntilOf(PlcRequestQueue queue)
    {
        var remainingMs = queue.Breaker.CooldownRemainingMs;
        return remainingMs > 0 ? DateTime.Now.AddMilliseconds(remainingMs) : null;
    }

    private sealed record PlcScanOutcome(
        ScanStats Stats,
        IReadOnlyList<CollectionActualTurn> Turns,
        IReadOnlyDictionary<string, int> SkipReasons,
        int Missed,
        double QueueAgeMs);

    private sealed record PlcPollRound(
        ScanStats Stats,
        long ScanMs,
        long HeartbeatMs,
        string PlcName,
        CollectionSchedulePlan? Plan,
        PlcScanOutcome? Outcome);

    private Task<ScanStats> ScanTriggersAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken)
    {
        var combined = ScanStats.None;
        _completedScanMs = 0;
        _completedHeartbeatMs = 0;

        // 独立调度器只做影子计划：登记当前启用工站，比较计划顺序与实际执行顺序，
        // 不改变下面逐 PLC 扫描的真实顺序与触发处理。
        var registrations = snapshot.Stations
            .Where(station => station.Enabled)
            .Select(station => new StationScheduleRegistration(
                station.Id,
                station.PlcConnectionId,
                snapshot.Settings.ScanIntervalMs,
                -station.Sequence,
                station.Code))
            .ToList();
        _scheduler.SynchronizeStations(registrations, _clock.GetUtcNow().UtcDateTime);
        var plcBacklog = snapshot.PlcConnections
            .Where(plc => plc.Enabled && _queues.ContainsKey(plc.Id))
            .ToDictionary(plc => plc.Id, plc => _queues[plc.Id].PendingCount);
        var shadowPlan = _scheduler.PlanRound(_clock.GetUtcNow().UtcDateTime, plcBacklog);

        foreach (var plc in snapshot.PlcConnections.Where(x => x.Enabled))
        {
            if (_pollRounds.TryGetValue(plc.Id, out var previous))
            {
                if (!previous.IsCompleted) continue;
                try
                {
                    var round = previous.GetAwaiter().GetResult();
                    combined = new ScanStats(combined.Triggered + round.Stats.Triggered,
                        combined.CoolingDownPlcs + round.Stats.CoolingDownPlcs,
                        combined.SkippedStations + round.Stats.SkippedStations);
                    _completedScanMs = Math.Max(_completedScanMs, round.ScanMs);
                    _completedHeartbeatMs = Math.Max(_completedHeartbeatMs, round.HeartbeatMs);
                    if (round.Outcome is { } outcome)
                    {
                        _scheduler.RecordPlcScan(
                            plc.Id,
                            round.PlcName,
                            round.ScanMs,
                            outcome.Missed,
                            outcome.SkipReasons);
                        if (round.Plan is { } plan)
                        {
                            _scheduler.RecordShadowRound(
                                plan,
                                outcome.Turns,
                                outcome.SkipReasons,
                                outcome.QueueAgeMs,
                                round.ScanMs);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception ex) { _logger.LogError(ex, "PLC {Name} 独立轮询异常", plc.Name); }
                _pollRounds.TryRemove(plc.Id, out _);
            }

            if (!_queues.ContainsKey(plc.Id) || cancellationToken.IsCancellationRequested) continue;
            if (!PlcPhysicalEndpoint.IsPrimary(snapshot.PlcConnections, plc)) continue;

            // 登记先于启动（审计 Q04 统一顺序）：先把稳定句柄写入表，再交给调度器 ——
            // 快速完成的轮次不可能在句柄落表前结束；停止令牌不传给调度器，
            // 取消早于执行也保证收尾代码跑完，句柄必定被收割。
            var roundCompletion = new TaskCompletionSource<PlcPollRound>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pollRounds[plc.Id] = roundCompletion.Task;
            var plcPlan = FilterPlanForPlc(shadowPlan, plc.Id);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        roundCompletion.TrySetCanceled(cancellationToken);
                        return;
                    }

                    var scanWatch = Stopwatch.StartNew();
                    var outcome = await ScanPlcTriggersAsync(snapshot, plc.Id, cancellationToken).ConfigureAwait(false);
                    var scanElapsed = scanWatch.ElapsedMilliseconds;
                    var heartbeatWatch = Stopwatch.StartNew();
                    await WriteHeartbeatsAsync(snapshot, plc.Id, cancellationToken).ConfigureAwait(false);
                    roundCompletion.TrySetResult(new PlcPollRound(
                        outcome.Stats,
                        scanElapsed,
                        heartbeatWatch.ElapsedMilliseconds,
                        plc.Name,
                        plcPlan,
                        outcome));
                }
                catch (OperationCanceledException oce)
                {
                    roundCompletion.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    roundCompletion.TrySetException(ex);
                }
            });
        }

        return Task.FromResult(combined);
    }

    private static CollectionSchedulePlan FilterPlanForPlc(CollectionSchedulePlan plan, int plcConnectionId)
        => plan with
        {
            Turns = plan.Turns.Where(turn => turn.PlcConnectionId == plcConnectionId).ToList()
        };

    private async Task<PlcScanOutcome> ScanPlcTriggersAsync(AppConfigurationSnapshot snapshot, int plcConnectionId, CancellationToken cancellationToken)
    {
        var triggered = 0;
        var coolingDown = 0;
        var skipped = 0;
        var missed = 0;
        var turns = new List<CollectionActualTurn>();
        var skipReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var queueAgeMs = 0d;

        void CountSkip(string reason, bool configurationSkip = false, bool missedTrigger = false, int count = 1)
        {
            if (count <= 0)
            {
                return;
            }

            if (configurationSkip)
            {
                skipped += count;
            }

            if (missedTrigger)
            {
                missed += count;
            }

            skipReasons[reason] = skipReasons.GetValueOrDefault(reason) + count;
        }

        foreach (var plc in snapshot.PlcConnections.Where(x => x.Enabled && x.Id == plcConnectionId))
        {
            if (!_queues.TryGetValue(plc.Id, out var queue))
            {
                continue;
            }

            var capacity = queue.Capacity.Snapshot();
            if (capacity.Depth > 0 && capacity.OldestAt is { } oldest)
            {
                queueAgeMs = Math.Max(queueAgeMs, Math.Max(0, (DateTime.Now - oldest).TotalMilliseconds));
            }

            if (queue.IsCoolingDown)
            {
                // 刚怀疑断过线：冷却期内不再发起请求，否则每轮都要付出重连超时的代价，
                // 把整条扫描循环拖到远慢于 ScanIntervalMs，其他工站跟着一起慢。
                // 冷却只属于这一台 PLC：其它连接的轮次照常跑（每 PLC 独立熔断/退避）。
                coolingDown++;
                var coolingIds = PlcPhysicalEndpoint.SharedIds(snapshot.PlcConnections, plc.Id).ToHashSet();
                var coolingStations = snapshot.Stations.Count(s =>
                    s.Enabled && coolingIds.Contains(s.PlcConnectionId) && AcquisitionStrategyConfig.RequiresPlcTrigger(s));
                CountSkip("cooling_down", missedTrigger: true, count: coolingStations);
                PublishPlcHealth(_health.ReportCoolingDown(
                    plc.Id, plc.Name, queue.Breaker.FailureStreak,
                    CooldownUntilOf(queue)));
                MarkPlcOfflineDeviceStates(snapshot, plc.Id);
                continue;
            }

            var sharedPlcIds = PlcPhysicalEndpoint.SharedIds(snapshot.PlcConnections, plc.Id).ToHashSet();
            var stations = snapshot.Stations
                .Where(s => s.Enabled && sharedPlcIds.Contains(s.PlcConnectionId) && AcquisitionStrategyConfig.RequiresPlcTrigger(s))
                .ToList();
            var deviceStateStations = snapshot.Stations
                .Where(s => s.Enabled && sharedPlcIds.Contains(s.PlcConnectionId) && !string.IsNullOrWhiteSpace(s.DeviceStateAddress))
                .ToList();
            var directAlarmStations = snapshot.Stations
                .Where(s => s.Enabled && sharedPlcIds.Contains(s.PlcConnectionId)
                            && s.Alarms.Any(a => a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress)))
                .ToList();
            if (stations.Count == 0 && deviceStateStations.Count == 0 && directAlarmStations.Count == 0)
            {
                continue;
            }

            var requests = new List<AddressReadRequest>();
            foreach (var station in stations)
            {
                if (!queue.Driver.TryParseAddress(station.TriggerAddress, out var addr))
                {
                    CountSkip("trigger_parse", configurationSkip: true);
                    WarnSkipped($"t_parse_{station.Id}",
                        $"工站 {station.Code} 的触发地址「{station.TriggerAddress}」解析失败，本轮不参与触发判定");
                    continue;
                }

                if (addr.IsBit)
                {
                    // 位地址进不了读计划（只收字地址），以前这里会静默跳过：工站从不触发，现场看不出原因。
                    CountSkip("trigger_bit", configurationSkip: true);
                    WarnSkipped($"t_bit_{station.Id}",
                        $"工站 {station.Code} 的触发地址「{station.TriggerAddress}」是位地址，读计划只收字地址，" +
                        "该工站不会被触发；请改用字地址（如 D100，非 0 即触发）");
                    continue;
                }

                if (StationConfigLimits.IsWriteBackCode(station.TriggerValue))
                {
                    // 历史脏配置的兜底：触发值等于回写码时，写完响应码寄存器仍等于触发值，
                    // 会一个扫描周期采一次同一托盘。宁可跳过并说清楚，也不能让它无限循环。
                    CountSkip("trigger_value_in_writeback_range", configurationSkip: true);
                    WarnSkipped($"t_value_{station.Id}",
                        $"工站 {station.Code} 的触发值 {station.TriggerValue} 落在回写码区间" +
                        $"（2–{ResultCodes.ArchiveFailed}），触发位永远不会被清掉，该工站已被跳过；" +
                        $"请把触发值改回 1（或 2–{ResultCodes.ArchiveFailed} 以外的值）");
                    continue;
                }

                requests.Add(new AddressReadRequest
                {
                    Key = $"t_{station.Id}",
                    Address = addr,
                    WordCount = 1
                });
            }

            foreach (var station in deviceStateStations)
            {
                if (!queue.Driver.TryParseAddress(station.DeviceStateAddress, out var stateAddr))
                {
                    WarnSkipped($"ds_parse_{station.Id}",
                        $"工站 {station.Code} 的设备状态地址「{station.DeviceStateAddress}」解析失败，本轮跳过设备状态读取");
                    continue;
                }

                if (stateAddr.IsBit)
                {
                    WarnSkipped($"ds_bit_{station.Id}",
                        $"工站 {station.Code} 的设备状态地址「{station.DeviceStateAddress}」是位地址，仅支持 Int16 字地址（如 D100）");
                    continue;
                }

                requests.Add(new AddressReadRequest
                {
                    Key = $"ds_{station.Id}",
                    Address = stateAddr,
                    WordCount = 1
                });
            }

            var nowUtc = DateTime.UtcNow;
            var wordBitAlarms = new List<(Station Station, StationAlarmDefinition Alarm, PlcAddress Parsed)>();
            var pureBitAlarms = new List<(Station Station, StationAlarmDefinition Alarm, PlcAddress Parsed)>();
            foreach (var station in directAlarmStations)
            {
                foreach (var alarm in station.Alarms.Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress)))
                {
                    if (_deviceAlarmSamples.TryGetValue(alarm.Id, out var prevSample)
                        && string.Equals(prevSample.Address, alarm.PlcAddress!.Trim(), StringComparison.OrdinalIgnoreCase)
                        && (nowUtc - prevSample.ObservedAtUtc).TotalMilliseconds < Math.Clamp(alarm.SampleIntervalMs, 500, 60000))
                    {
                        continue;
                    }

                    if (!PlcAddressValidator.TryValidateBitOrWord(plc.Brand, alarm.PlcAddress, out var alarmAddr, out var alarmAddrErr))
                    {
                        WarnSkipped($"da_parse_{station.Id}_{alarm.Id}",
                            $"工站 {station.Code} 设备报警「{alarm.Name}」地址「{alarm.PlcAddress}」无效：{alarmAddrErr}");
                        continue;
                    }

                    var range = PlcAddressRanges.For(plc.Brand, alarmAddr.Area);
                    var canBatchAsWord = !alarmAddr.IsBit
                        || (range is { IsBitArea: false } && plc.Brand != PlcBrand.SiemensS7);
                    if (canBatchAsWord)
                    {
                        var wordAddr = alarmAddr.IsBit
                            ? new PlcAddress(alarmAddr.Area, alarmAddr.Offset, -1, AddressKind.Word, $"{alarmAddr.Area}{alarmAddr.Offset}", alarmAddr.OffsetUnit)
                            : alarmAddr;
                        requests.Add(new AddressReadRequest
                        {
                            Key = $"da_{alarm.Id}",
                            Address = wordAddr,
                            WordCount = 1
                        });
                        wordBitAlarms.Add((station, alarm, alarmAddr));
                    }
                    else
                    {
                        pureBitAlarms.Add((station, alarm, alarmAddr));
                    }
                }
            }

            if (requests.Count == 0 && pureBitAlarms.Count == 0)
            {
                continue;
            }

            try
            {
                ReadPlan? plan = null;
                ushort[][] buffers = [];
                if (requests.Count > 0)
                {
                    // 阶段 1：触发检测与设备状态/字报警块读。批量读按阶段策略执行（超时/取消见 CollectStageCatalog）。
                    (plan, buffers) = await _stages.RunAsync(CollectStage.TriggerDetection, async ct =>
                    {
                        var built = ReadPlanBuilder.Build(requests, queue.Driver.Capabilities.MaxWordsPerRead, plc.MergeGapWords);
                        var blocks = new ushort[built.Blocks.Count][];
                        for (var i = 0; i < built.Blocks.Count; i++)
                        {
                            var block = built.Blocks[i];
                            blocks[i] = await queue.ReadWordsAsync(block.StartAddress(), block.WordCount, ct)
                                .ConfigureAwait(false);
                        }

                        return (built, blocks);
                    }, cancellationToken).ConfigureAwait(false);
                }

                foreach (var (_, alarm, parsed) in pureBitAlarms)
                {
                    var bitVal = await queue.ReadBitAsync(parsed, PlcQueuePriority.Normal, cancellationToken)
                        .ConfigureAwait(false);
                    var sampledAt = DateTime.Now;
                    _deviceAlarmSamples[alarm.Id] = new DeviceAlarmSample(
                        alarm.PlcAddress!.Trim(), alarm.TriggerWhenTrue, bitVal, DateTime.UtcNow, sampledAt);
                }

                // 独立连接状态：本 PLC 请求成功 → Connected，熔断连击清零（其余 PLC 的档案不动）。
                PublishPlcHealth(_health.ReportSuccess(plc.Id, plc.Name));

                if (plan is not null)
                {
                    foreach (var (_, alarm, parsed) in wordBitAlarms)
                    {
                        if (!plan.Items.ContainsKey($"da_{alarm.Id}"))
                        {
                            continue;
                        }

                        var words = plan.GetWords($"da_{alarm.Id}", buffers);
                        if (words.Length == 0)
                        {
                            continue;
                        }

                        var bitVal = parsed.IsBit
                            ? (words[0] & (1 << Math.Clamp(parsed.BitIndex, 0, 15))) != 0
                            : words[0] != 0;
                        _deviceAlarmSamples[alarm.Id] = new DeviceAlarmSample(
                            alarm.PlcAddress!.Trim(), alarm.TriggerWhenTrue, bitVal, DateTime.UtcNow, DateTime.Now);
                    }
                }

                foreach (var station in directAlarmStations)
                {
                    ObserveStationDeviceAlarms(station);
                }

                if (plan is not null)
                {
                    foreach (var station in deviceStateStations)
                    {
                        if (!plan.Items.ContainsKey($"ds_{station.Id}"))
                        {
                            continue;
                        }

                        var dsWords = plan.GetWords($"ds_{station.Id}", buffers);
                        if (dsWords.Length > 0)
                        {
                            ObserveStationDeviceState(station, (short)dsWords[0]);
                        }
                    }
                }

                await ObserveTrackedParametersAsync(snapshot, plc, queue, sharedPlcIds, cancellationToken)
                    .ConfigureAwait(false);

                if (plan is null)
                {
                    continue;
                }

                foreach (var station in stations)
                {
                    if (!plan.Items.ContainsKey($"t_{station.Id}"))
                    {
                        CountSkip("trigger_not_in_plan", configurationSkip: true);
                        WarnSkipped($"t_plan_{station.Id}",
                            $"工站 {station.Code} 的触发地址未进入读计划，本轮跳过；请检查触发地址配置");
                        continue;
                    }

                    var words = plan.GetWords($"t_{station.Id}", buffers);
                    if (words.Length == 0)
                    {
                        continue;
                    }

                    var observedTrigger = (short)words[0];
                    if (_pipeline.HasHeldPersistence(station.Id))
                    {
                        // The poll round has read the current trigger state. Retry only durable
                        // persistence of the exact held request; never reacquire measurements or ack.
                        await _pipeline.RetryHeldPersistenceAsync(station.Id, observedTrigger, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (observedTrigger != station.TriggerValue && !DeviceEventProtocol.Enabled(station))
                    {
                        ObserveStartupTrigger(station, ConnectionOf(snapshot, station, plc), observedTrigger, out _);
                        continue;
                    }

                    // 回写未确认的已提交件：设备无事件号时只转人工核对，绝不自动重写或重新采集 —— 重新采集会让首站
                    // 把旧会话标异常、新建流水号，其他站新增重复记录。留证查询发生在触发命中
                    // 之后（每件一次），不在每轮扫描的公共路径上。
                    if (await _spool.HasPendingForStationAsync(station.Id, cancellationToken).ConfigureAwait(false)
                        || await HasEmergencyPendingForStationAsync(station.Id, cancellationToken).ConfigureAwait(false))
                    {
                        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
                        _status.UpsertStation(new StationRuntimeStatus
                        {
                            StationId = station.Id,
                            StationCode = station.Code,
                            StationName = station.Name,
                            Sequence = station.Sequence,
                            State = StationRuntimeState.Fault,
                            LastPalletCode = previous?.LastPalletCode,
                            LastSerialNo = previous?.LastSerialNo,
                            LastResultCode = ResultCodes.DatabaseWriteFailed,
                            LastJudgement = previous?.LastJudgement ?? Judgement.None,
                            LastCompleteTime = previous?.LastCompleteTime,
                            LastDurationMs = previous?.LastDurationMs,
                            LastError = "该工站存在待补传 spool 事件，补传入库前禁止重新采集",
                            LastMonthKey = previous?.LastMonthKey,
                            LastRecordId = previous?.LastRecordId,
                            LastWriteBackAttempts = previous?.LastWriteBackAttempts ?? 0,
                            LastWriteBackOk = false,
                            DeviceStateCode = previous?.DeviceStateCode,
                            DeviceState = previous?.DeviceState,
                            DeviceStateUpdatedAt = previous?.DeviceStateUpdatedAt,
                            LiveDeviceAlarms = previous?.LiveDeviceAlarms ?? [],
                            LastTags = previous?.LastTags ?? [],
                            LastCurves = previous?.LastCurves ?? []
                        });
                        CountSkip("spool_pending", missedTrigger: true);
                        continue;
                    }

                    var pending = await _pending.FindOldestUnconfirmedAsync(station.Id, cancellationToken)
                        .ConfigureAwait(false);
                    if (pending is not null)
                    {
                        if (pending.ManualReviewRequired)
                        {
                            var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
                            _status.UpsertStation(new StationRuntimeStatus
                            {
                                StationId = station.Id,
                                StationCode = station.Code,
                                StationName = station.Name,
                                Sequence = station.Sequence,
                                State = StationRuntimeState.Fault,
                                LastPalletCode = pending.PalletCode,
                                LastSerialNo = pending.SerialNo,
                                LastResultCode = pending.ResultCode,
                                LastJudgement = previous?.LastJudgement ?? Judgement.None,
                                LastCompleteTime = previous?.LastCompleteTime,
                                LastDurationMs = previous?.LastDurationMs,
                                LastError = pending.ManualReviewReason ?? "存在待人工核对的设备事件身份留证",
                                LastMonthKey = pending.MonthKey,
                                LastRecordId = pending.CollectRecordId ?? previous?.LastRecordId,
                                LastWriteBackAttempts = pending.Attempts,
                                LastWriteBackOk = false,
                                DeviceStateCode = previous?.DeviceStateCode,
                                DeviceState = previous?.DeviceState,
                                DeviceStateUpdatedAt = previous?.DeviceStateUpdatedAt,
                                LiveDeviceAlarms = previous?.LiveDeviceAlarms ?? [],
                                LastTags = previous?.LastTags ?? [],
                                LastCurves = previous?.LastCurves ?? []
                            });
                            CountSkip("manual_review", missedTrigger: true);
                            continue;
                        }

                        if (_clock.GetUtcNow().UtcDateTime < pending.NextAttemptAt)
                        {
                            // 指数退避窗口内不动作：回写失败多数是通讯断了，别把重试打成报文风暴。
                            CountSkip("confirmation_backoff", missedTrigger: true);
                            continue;
                        }

                        if (!StartStationWork(station.Id, async ct =>
                        {
                            await _pipeline.RetryPendingConfirmationAsync(station, ConnectionOf(snapshot, station, plc), snapshot, queue, pending, ct).ConfigureAwait(false);
                        }, cancellationToken, out var pendingSkipReason))
                        {
                            CountSkip(pendingSkipReason ?? "busy", missedTrigger: true);
                            MarkStationBacklog(station, pendingSkipReason ?? "busy");
                            continue;
                        }

                        turns.Add(new CollectionActualTurn(station.Id, plc.Id, _clock.GetUtcNow().UtcDateTime));
                        triggered++;
                        continue;
                    }

                    if (observedTrigger != station.TriggerValue)
                    {
                        ObserveStartupTrigger(station, ConnectionOf(snapshot, station, plc), observedTrigger, out _);
                        continue;
                    }

                    if (ObserveStartupTrigger(station, ConnectionOf(snapshot, station, plc), observedTrigger, out var firstActiveObservation))
                    {
                        if (firstActiveObservation)
                        {
                            SetStartupTriggerFault(station);
                            _logger.LogCritical(
                                "工站 {Station} 启动或目标变更后首次观测到触发值有效；没有待确认证据，保持触发并等待现场回到非触发状态",
                                station.Code);
                        }
                        CountSkip("startup_guard", missedTrigger: true);
                        continue;
                    }

                    if (!StartStationWork(station.Id, async ct =>
                    {
                        await _pipeline.ExecuteAsync(station, ConnectionOf(snapshot, station, plc), snapshot, queue, ct).ConfigureAwait(false);
                    }, cancellationToken, out var skipReason))
                    {
                        // 触发已到达但本周期无法读取：保留触发进入明确积压状态，不能静默丢弃。
                        CountSkip(skipReason ?? "busy", missedTrigger: true);
                        MarkStationBacklog(station, skipReason ?? "busy");
                        continue;
                    }

                    turns.Add(new CollectionActualTurn(station.Id, plc.Id, _clock.GetUtcNow().UtcDateTime));
                    triggered++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "扫描 PLC {Name} 触发位失败", plc.Name);
                CountSkip("scan_error", missedTrigger: true);
                // 失败只记到这一台 PLC 的档案：连击与冷却读数取自它自己的熔断器，别的 PLC 不受影响。
                var breaker = queue.Breaker;
                PublishPlcHealth(_health.ReportFailure(
                    plc.Id, plc.Name, ex.Message, breaker.FailureStreak, CooldownUntilOf(queue)));
                MarkPlcOfflineDeviceStates(snapshot, plc.Id);
            }
        }

        return new PlcScanOutcome(
            new ScanStats(triggered, coolingDown, skipped),
            turns,
            skipReasons,
            missed,
            queueAgeMs);
    }

    private List<StationLiveDeviceAlarm> BuildLiveDeviceAlarmsFor(Station station)
    {
        var list = new List<StationLiveDeviceAlarm>();
        foreach (var alarm in station.Alarms
                     .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress))
                     .OrderBy(a => a.Name, StringComparer.Ordinal))
        {
            if (!_deviceAlarmSamples.TryGetValue(alarm.Id, out var sample))
            {
                continue;
            }

            var active = alarm.TriggerWhenTrue ? sample.BitValue : !sample.BitValue;
            list.Add(new StationLiveDeviceAlarm(
                alarm.Id,
                alarm.Name,
                alarm.PlcAddress!.Trim(),
                active,
                sample.BitValue ? "True (1)" : "False (0)",
                sample.ObservedAtLocal));
        }

        return list;
    }

    private void ObserveStationDeviceAlarms(Station station)
    {
        var list = BuildLiveDeviceAlarmsFor(station);

        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = previous?.State ?? (station.Enabled ? StationRuntimeState.Idle : StationRuntimeState.Disabled),
            LastPalletCode = previous?.LastPalletCode,
            LastSerialNo = previous?.LastSerialNo,
            LastResultCode = previous?.LastResultCode,
            LastJudgement = previous?.LastJudgement ?? Judgement.None,
            LastCompleteTime = previous?.LastCompleteTime,
            LastPieceGap = previous?.LastPieceGap,
            LastDurationMs = previous?.LastDurationMs,
            LastError = previous?.LastError,
            LastMonthKey = previous?.LastMonthKey,
            LastRecordId = previous?.LastRecordId,
            LastWriteBackAttempts = previous?.LastWriteBackAttempts ?? 0,
            LastWriteBackOk = previous?.LastWriteBackOk ?? false,
            DeviceStateCode = previous?.DeviceStateCode,
            DeviceState = previous?.DeviceState,
            DeviceStateUpdatedAt = previous?.DeviceStateUpdatedAt,
            LiveDeviceAlarms = list,
            LastTags = previous?.LastTags ?? [],
            LastCurves = previous?.LastCurves ?? []
        });
    }

    private void MarkPlcOfflineDeviceStates(AppConfigurationSnapshot snapshot, int plcId)
    {
        var sharedIds = PlcPhysicalEndpoint.SharedIds(snapshot.PlcConnections, plcId).ToHashSet();
        foreach (var station in snapshot.Stations.Where(s =>
                     s.Enabled && sharedIds.Contains(s.PlcConnectionId) && !string.IsNullOrWhiteSpace(s.DeviceStateAddress)))
        {
            ObserveStationDeviceState(station, (short)StationDeviceState.Offline, StationDeviceState.Offline);
        }
    }

    private void ObserveStationDeviceState(Station station, short rawCode, StationDeviceState? forcedState = null)
    {
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        var decoded = forcedState
            ?? (StationDeviceStateRules.TryDecode(rawCode, station.DeviceStateMapJson, out var state)
                ? state
                : (StationDeviceState?)null);
        if (previous is not null && previous.DeviceStateCode == rawCode && previous.DeviceState == decoded)
        {
            return;
        }

        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = previous?.State ?? (station.Enabled ? StationRuntimeState.Idle : StationRuntimeState.Disabled),
            LastPalletCode = previous?.LastPalletCode,
            LastSerialNo = previous?.LastSerialNo,
            LastResultCode = previous?.LastResultCode,
            LastJudgement = previous?.LastJudgement ?? Judgement.None,
            LastCompleteTime = previous?.LastCompleteTime,
            LastPieceGap = previous?.LastPieceGap,
            LastDurationMs = previous?.LastDurationMs,
            LastError = previous?.LastError,
            LastMonthKey = previous?.LastMonthKey,
            LastRecordId = previous?.LastRecordId,
            LastWriteBackAttempts = previous?.LastWriteBackAttempts ?? 0,
            LastWriteBackOk = previous?.LastWriteBackOk ?? false,
            DeviceStateCode = rawCode,
            DeviceState = decoded,
            DeviceStateUpdatedAt = DateTime.Now,
            LiveDeviceAlarms = previous?.LiveDeviceAlarms ?? [],
            LastTags = previous?.LastTags ?? [],
            LastCurves = previous?.LastCurves ?? []
        });

        var alarming = decoded is StationDeviceState.Fault or StationDeviceState.EmergencyStop;
        var reason = previous?.LiveDeviceAlarms is { Count: > 0 } alarms
            ? string.Join("、", alarms.Select(item => item.Name))
            : decoded is { } stateValue
                ? StationDeviceStateRules.DisplayText(stateValue)
                : $"设备状态码 {rawCode}";
        _ = RecordDeviceAlarmEpisodeAsync(station, alarming, reason);
    }

    private void MarkStationBacklog(Station station, string skipReason)
    {
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        if (previous?.State == StationRuntimeState.Fault)
        {
            return;
        }

        var reasonText = skipReason switch
        {
            "busy" => "上一件采集仍在途",
            "backlog" => "采集任务队列饱和",
            "isolated" => "工站隔离/熔断中",
            "stopped" => "停止接受新触发",
            _ => skipReason
        };
        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = StationRuntimeState.Backlog,
            LastPalletCode = previous?.LastPalletCode,
            LastSerialNo = previous?.LastSerialNo,
            LastResultCode = previous?.LastResultCode,
            LastJudgement = previous?.LastJudgement ?? Judgement.None,
            LastCompleteTime = previous?.LastCompleteTime,
            LastDurationMs = previous?.LastDurationMs,
            LastError = $"积压：触发已到达但本周期无法读取（{reasonText}），触发保留等待下一周期",
            LastMonthKey = previous?.LastMonthKey,
            LastRecordId = previous?.LastRecordId,
            LastWriteBackAttempts = previous?.LastWriteBackAttempts ?? 0,
            LastWriteBackOk = previous?.LastWriteBackOk ?? false,
            DeviceStateCode = previous?.DeviceStateCode,
            DeviceState = previous?.DeviceState,
            DeviceStateUpdatedAt = previous?.DeviceStateUpdatedAt,
            LiveDeviceAlarms = previous?.LiveDeviceAlarms ?? [],
            LastTags = previous?.LastTags ?? [],
            LastCurves = previous?.LastCurves ?? []
        });
    }

    private static PlcConnection ConnectionOf(AppConfigurationSnapshot snapshot, Station station, PlcConnection fallback)
        => snapshot.PlcConnections.FirstOrDefault(item => item.Id == station.PlcConnectionId) ?? fallback;

    private async Task RecordDeviceAlarmEpisodeAsync(Station station, bool alarming, string reason)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var store = scope.ServiceProvider.GetService<ILineRecordStore>();
            if (store is null)
            {
                return;
            }

            await store.ObserveDeviceStateAsync(
                station.Id, station.Code, alarming, reason, DateTime.Now).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "工站 {Station} 设备报警汇总写入失败", station.Code);
        }
    }

    private async Task ObserveTrackedParametersAsync(
        AppConfigurationSnapshot snapshot,
        PlcConnection plc,
        PlcRequestQueue queue,
        HashSet<int> sharedPlcIds,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<ILineRecordStore>();
        if (store is null)
        {
            return;
        }

        foreach (var station in snapshot.Stations.Where(s => s.Enabled && sharedPlcIds.Contains(s.PlcConnectionId)))
        {
            foreach (var tag in station.Tags.Where(PlcParameterWatch.ShouldTrack))
            {
                if (!queue.Driver.TryParseAddress(tag.Address, out var address) || address.IsBit)
                {
                    continue;
                }

                try
                {
                    var words = await queue.ReadWordsAsync(
                            address,
                            ValueCodec.WordCountOf(tag.DataType, tag.Length),
                            cancellationToken)
                        .ConfigureAwait(false);
                    string value;
                    if (tag.DataType == PlcDataType.String)
                    {
                        value = ValueCodec.DecodeAscii(words, tag.Length, plc.StringHighByteFirst);
                    }
                    else
                    {
                        var numeric = ValueCodec.DecodeNumeric(
                            words, tag.DataType, plc.FloatWordOrder, tag.Scale, tag.Offset);
                        value = PlcParameterWatch.FormatValue(numeric, null);
                    }

                    await store.ObserveParameterAsync(
                            station.Id, station.Code, tag.Id, tag.Name, tag.Address, value, DateTime.Now, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "工站 {Station} 参数 {Tag} 变更观测失败", station.Code, tag.Name);
                }
            }
        }
    }

    private async Task WriteStationHeartbeatsAsync(
        AppConfigurationSnapshot snapshot,
        IReadOnlyList<int> sharedIds,
        CancellationToken cancellationToken)
    {
        foreach (var station in snapshot.Stations.Where(s =>
                     s.Enabled && sharedIds.Contains(s.PlcConnectionId) && !string.IsNullOrWhiteSpace(s.HeartbeatAddress)))
        {
            var plc = snapshot.PlcConnections.FirstOrDefault(item => item.Id == station.PlcConnectionId);
            if (plc is null || !_queues.TryGetValue(plc.Id, out var queue) || queue.IsCoolingDown)
            {
                continue;
            }

            var key = $"station-hb-{station.Id}";
            if (!_heartbeats.TryGetValue(station.Id + 1_000_000, out var state))
            {
                state = new HeartbeatState();
                _heartbeats[station.Id + 1_000_000] = state;
            }

            var interval = plc.Heartbeat?.IntervalMs ?? 5000;
            if (_clock.GetUtcNow().UtcDateTime - state.LastWrite < TimeSpan.FromMilliseconds(Math.Max(200, interval)))
            {
                continue;
            }

            if (!queue.Driver.TryParseAddress(station.HeartbeatAddress, out var addr) || addr.IsBit)
            {
                WarnSkipped($"hb_station_{station.Id}",
                    $"工站 {station.Code} 的心跳地址「{station.HeartbeatAddress}」无效，心跳未写入");
                continue;
            }

            try
            {
                var mode = plc.Heartbeat?.Mode ?? HeartbeatMode.PlcPulseMesClear;
                short value;
                if (mode == HeartbeatMode.PlcPulseMesClear)
                {
                    value = 0;
                    state.Value = 0;
                }
                else if (mode == HeartbeatMode.Toggle)
                {
                    state.Value = state.Value == 0 ? (short)1 : (short)0;
                    value = state.Value;
                }
                else
                {
                    state.Value++;
                    value = state.Value;
                }

                await queue.WriteWordsAsync(addr, ValueCodec.EncodeInt16(value), PlcQueuePriority.Low, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "工站 {Station} 心跳写入失败 {Key}", station.Code, key);
            }
            finally
            {
                state.LastWrite = _clock.GetUtcNow().UtcDateTime;
            }
        }
    }

    private async Task WriteHeartbeatsAsync(AppConfigurationSnapshot snapshot, int plcConnectionId, CancellationToken cancellationToken)
    {
        var sharedIds = PlcPhysicalEndpoint.SharedIds(snapshot.PlcConnections, plcConnectionId);
        foreach (var plc in snapshot.PlcConnections.Where(x => x.Enabled && sharedIds.Contains(x.Id) && x.Heartbeat is { Enabled: true }))
        {
            if (!_queues.TryGetValue(plc.Id, out var queue) || plc.Heartbeat is null)
            {
                continue;
            }

            if (queue.IsCoolingDown)
            {
                continue;
            }

            if (!_heartbeats.TryGetValue(plc.Id, out var state))
            {
                state = new HeartbeatState();
                _heartbeats[plc.Id] = state;
            }

            if (_clock.GetUtcNow().UtcDateTime - state.LastWrite < TimeSpan.FromMilliseconds(Math.Max(200, plc.Heartbeat.IntervalMs)))
            {
                continue;
            }

            if (!queue.Driver.TryParseAddress(plc.Heartbeat.Address, out var addr))
            {
                WarnSkipped($"hb_parse_{plc.Id}",
                    $"PLC {plc.Name} 的心跳地址「{plc.Heartbeat.Address}」解析失败，心跳未写入");
                continue;
            }

            if (addr.IsBit)
            {
                WarnSkipped($"hb_bit_{plc.Id}",
                    $"PLC {plc.Name} 的心跳地址「{plc.Heartbeat.Address}」是位地址，心跳只支持字地址（如 D100），未写入");
                continue;
            }

            try
            {
                short value;
                if (plc.Heartbeat.Mode == HeartbeatMode.PlcPulseMesClear)
                {
                    // Excel 协议：PLC 周期写 1，MES 清 0。这里只写 0，不自增、不翻转。
                    value = 0;
                    state.Value = 0;
                }
                else if (plc.Heartbeat.Mode == HeartbeatMode.Toggle)
                {
                    state.Value = state.Value == 0 ? (short)1 : (short)0;
                    value = state.Value;
                }
                else
                {
                    state.Value++;
                    value = state.Value;
                }

                var words = ValueCodec.EncodeInt16(value);
                var fingerprint = ConfirmationTargetFingerprint.Of(plc);
                var guard = _writeGuards.GetOrCreate(
                    plc, station: null, PlcWritePurpose.Heartbeat, fingerprint, plc.Heartbeat.Address);
                var request = new PlcWriteRequest(
                    Actor: "collector",
                    ConnectionName: plc.Name,
                    Address: plc.Heartbeat.Address,
                    Words: words,
                    Purpose: PlcWritePurpose.Heartbeat,
                    ConnectionFingerprint: fingerprint,
                    Brand: plc.Brand,
                    Reason: "周期心跳",
                    RecordKey: $"heartbeat:{plc.Id}");
                var validation = guard.Validate(request);
                if (!validation.Allowed)
                {
                    guard.RecordOutcome(request, validation, executed: false, succeeded: false, readBackOk: false,
                        error: validation.FirstViolation);
                    _logger.LogWarning(
                        "心跳写入被拒绝（{Purpose}）：PLC {Plc} 地址 {Address}；原因：{Reason}",
                        PlcWritePurposeText.Describe(request.Purpose), plc.Name, plc.Heartbeat.Address, validation.FirstViolation);
                    continue;
                }

                try
                {
                    // 周期心跳是后台维护流量：用低优先级，让生产确认和正常采集优先通过。
                    await queue.WriteWordsAsync(
                        addr, words, PlcQueuePriority.Low, cancellationToken).ConfigureAwait(false);
                    guard.RecordOutcome(request, validation, executed: true, succeeded: true, readBackOk: true, error: null);
                }
                catch (Exception ex)
                {
                    guard.RecordOutcome(request, validation, executed: true, succeeded: false, readBackOk: false, error: ex.Message);
                    throw;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "心跳写入失败 {Plc}", plc.Name);
            }
            finally
            {
                // 成功失败都推进下次尝试时间：扫描周期远小于心跳周期，
                // 失败时若只在成功时推进，断线的 PLC 会被每个扫描周期重试一次。
                state.LastWrite = _clock.GetUtcNow().UtcDateTime;
            }
        }

        await WriteStationHeartbeatsAsync(snapshot, sharedIds, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 统一任务顺序（审计 Q04）：登记任务 → 启动任务 → 执行任务 → 写入结果 → 标记完成。
    /// 先登记占住工站槽位再交给调度器，「启动任务 → 任务已经完成 → 才登记任务」无从发生；
    /// 执行 → 写入结果 → 标记完成由 <see cref="StationTaskRegistry"/> 统一驱动，调用方不（也无从）自行收尾。
    /// </summary>
    private bool StartStationWork(int stationId, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
        => StartStationWork(stationId, work, cancellationToken, out _);

    private bool StartStationWork(
        int stationId,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken,
        out string? skipReason)
    {
        skipReason = null;
        // 停机阶段 1（停止接受新触发）的单收口：不再登记新任务，触发命中只跳过不启动。
        if (_stopIntake)
        {
            skipReason = "stopped";
            return false;
        }

        // 背压闸门（改进项 5）：采集任务队列饱和后暂停调度新任务；单工站占用超限只隔离该工站。
        var stationKey = stationId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _collectCapacity.ReportDepth(_tasks.Count);
        if (!_collectCapacity.TryAdmit())
        {
            skipReason = "backlog";
            var nowUtc = _clock.GetUtcNow().UtcDateTime;
            _collectCapacity.ReportStationRejected(stationKey, $"工站 {stationId}", nowUtc, $"工站 {stationId}",
                "采集任务队列饱和，已暂停调度新任务，等待在途任务完成");
            _logQueue.Enqueue(nowUtc, "Warn",
                $"采集任务队列饱和，暂停调度工站 {stationId} 的新任务", "collect-capacity");
            return false;
        }

        // 工站级故障隔离：熔断中/队列满/并发超限的工站直接跳过，不占用其他工站资源。
        if (!_stationIsolation.TryAcquire(stationId, cancellationToken, out var lease, out var isolationReason))
        {
            skipReason = "isolated";
            var nowUtc = _clock.GetUtcNow().UtcDateTime;
            _collectCapacity.ReportStationRejected(stationKey, $"工站 {stationId}", nowUtc, $"工站 {stationId} 隔离：{isolationReason}",
                $"工站 {stationId} 当前被隔离：{isolationReason}");
            _logQueue.Enqueue(nowUtc, "Warn",
                $"工站 {stationId} 被隔离跳过：{isolationReason}", "station-isolation");
            return false;
        }

        // 登记任务（第 1 步）：任务身份写入在途表并占住工站槽位；已有在途任务或停机后返回 false。
        if (!_tasks.TryRegister(stationId, out var task))
        {
            lease.Abandon();
            lease.Dispose();
            // 工站忙：记一次推迟，积压原因写「上一件还在跑」—— 与配置错误的"跳过"区分开。
            skipReason = "busy";
            _collectCapacity.ReportStationRejected(stationKey, $"工站 {stationId}", _clock.GetUtcNow().UtcDateTime,
                $"工站 {stationId} 忙", "工站上一件采集仍在途，新触发被推迟");
            return false;
        }

        _collectCapacity.OnStationEnqueued(stationKey, $"工站 {stationId}", _clock.GetUtcNow().UtcDateTime, $"工站 {stationId} 任务 {task.TaskId}", 1);
        _collectCapacity.ReportDepth(_tasks.Count);

        // 启动任务（第 2 步）：只能启动已登记的任务；取消早于执行时业务体不运行，
        // 但登记必定被解除（收尾不依赖调度器真正跑到业务体）。
        _tasks.Start(task, async _ =>
        {
            var workSw = Stopwatch.StartNew();
            var recordCompletion = true;
            var timedOut = false;
            try
            {
                // 该工站独立超时/取消令牌：本工站超时只触发自身失败与熔断，不影响其他工站。
                await work(lease.Token).ConfigureAwait(false);
                lease.Complete(true);
                return StationTaskResult.Ok();
            }
            catch (OperationCanceledException) when (lease.TimedOut)
            {
                timedOut = true;
                lease.Complete(false, $"工站 {stationId} 执行超时", timedOut: true);
                return StationTaskResult.Failed($"工站 {stationId} 执行超时");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                recordCompletion = false;
                lease.Abandon();
                return StationTaskResult.Cancelled("宿主停机取消");
            }
            catch (Exception ex)
            {
                lease.Complete(false, ex.Message);
                throw;
            }
            finally
            {
                if (recordCompletion)
                {
                    _scheduler.RecordCompletion(stationId, workSw.Elapsed.TotalMilliseconds, timedOut);
                }

                lease.Dispose();
                _collectCapacity.OnStationCompleted(stationKey, 1);
                _collectCapacity.ReportDepth(_tasks.Count);
                if (_tasks.IsEmpty)
                {
                    _collectCapacity.ResetOldestIfIdle();
                }
            }
        }, cancellationToken);
        return true;
    }

    /// <summary>停机收尾兜底预算：未挂停机流水线（独立宿主/测试）时 StopAsync 自行收尾的上限。</summary>
    private static readonly TimeSpan StopDrainBudget = TimeSpan.FromSeconds(10);

    private static readonly IReadOnlySet<ShutdownPhase> OwnedShutdownPhases = new HashSet<ShutdownPhase>
    {
        ShutdownPhase.StopAcceptingTriggers,
        ShutdownPhase.AwaitInflightTasks,
        ShutdownPhase.CancelNotStartedTasks,
        ShutdownPhase.SaveIntermediateState,
        ShutdownPhase.StopPlcReading
    };

    string IShutdownParticipant.Name => "采集宿主";

    IReadOnlySet<ShutdownPhase> IShutdownParticipant.Phases => OwnedShutdownPhases;

    IReadOnlyList<string> IShutdownDiagnosticParticipant.GetIncompleteTasks()
    {
        var items = new List<string>(_timedOutIncompleteTasks);
        foreach (var task in _tasks.SnapshotIncompleteTasks())
        {
            if (!items.Contains(task, StringComparer.Ordinal))
            {
                items.Add(task);
            }
        }

        foreach (var pair in _pollRounds.Where(p => !p.Value.IsCompleted).OrderBy(p => p.Key))
        {
            var desc = $"PLC轮询(PlcConnectionId={pair.Key})";
            if (!items.Contains(desc, StringComparer.Ordinal))
            {
                items.Add(desc);
            }
        }

        return items;
    }

    /// <summary>停机流水线入口：按阶段执行采集侧收尾（改进项 3，阶段 1-5）。</summary>
    async Task IShutdownParticipant.RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
    {
        switch (phase)
        {
            case ShutdownPhase.StopAcceptingTriggers:
                StopAcceptingTriggersStep();
                break;
            case ShutdownPhase.AwaitInflightTasks:
                await AwaitInflightTasksStepAsync(budgetToken).ConfigureAwait(false);
                break;
            case ShutdownPhase.CancelNotStartedTasks:
                CancelNotStartedTasksStep();
                break;
            case ShutdownPhase.SaveIntermediateState:
                SaveIntermediateStateStep();
                break;
            case ShutdownPhase.StopPlcReading:
                await StopPlcReadingStepAsync(budgetToken).ConfigureAwait(false);
                _sequencedStop = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(phase), phase, "采集宿主不承接该停机阶段");
        }
    }

    /// <summary>阶段 1：停止接受新触发 —— 不再登记新任务、不再重建队列；已在途的不受影响。</summary>
    private void StopAcceptingTriggersStep()
    {
        _stopIntake = true;
        _tasks.StopAccepting();
    }

    /// <summary>阶段 2：等待在途任务 —— 限时汇合执行中的任务与轮询轮次，不强制打断。</summary>
    private async Task AwaitInflightTasksStepAsync(CancellationToken budgetToken)
    {
        var stuck = await _tasks.WaitInflightAsync(Timeout.InfiniteTimeSpan, budgetToken).ConfigureAwait(false);
        var timedOut = new List<string>();
        if (stuck > 0)
        {
            var activeTasks = _tasks.SnapshotIncompleteTasks();
            timedOut.AddRange(activeTasks);
            _logger.LogWarning("停机等待在途任务到期，{Count} 个仍在执行（{Tasks}），转入取消未开始/安全收尾",
                stuck, activeTasks.Count > 0 ? string.Join("；", activeTasks) : "无明细");
        }

        var stuckRounds = await DrainPollRoundsAsync(Timeout.InfiniteTimeSpan, budgetToken).ConfigureAwait(false);
        if (stuckRounds > 0)
        {
            var activeRounds = _pollRounds
                .Where(p => !p.Value.IsCompleted)
                .OrderBy(p => p.Key)
                .Select(p => $"PLC轮询(PlcConnectionId={p.Key})")
                .ToList();
            timedOut.AddRange(activeRounds);
            _logger.LogWarning("停机等待 {Count} 个在途轮询到期（{Rounds}），继续后续阶段",
                stuckRounds, activeRounds.Count > 0 ? string.Join("；", activeRounds) : "无明细");
        }

        _timedOutIncompleteTasks = timedOut;
    }

    /// <summary>
    /// 阶段 3：取消未开始任务 —— 登记了但业务体未跑的直接取消；
    /// 等待到期后仍在执行的按安全收尾强制完成（审计 Q04：停机不被单件拖死）。
    /// </summary>
    private void CancelNotStartedTasksStep()
    {
        var cancelled = _tasks.CancelNotStarted("停机：取消未开始任务");
        if (cancelled > 0)
        {
            _logger.LogInformation("停机取消未开始任务 {Count} 个", cancelled);
        }

        var forced = _tasks.ForceCompleteAll("停机：等待到期，任务被安全收尾强制完成");
        if (forced > 0)
        {
            _logger.LogWarning("停机安全收尾：{Count} 个在途任务被强制完成", forced);
        }
    }

    /// <summary>
    /// 阶段 4：保存中间状态 —— 采集侧的 spool 缓存、回写留证、索引意图均在产生时即时持久化，
    /// 无内存待落盘项；辅助后台服务的收尾由 HostedServiceDrainParticipant 在本阶段完成。
    /// </summary>
    private void SaveIntermediateStateStep()
    {
        _logger.LogInformation("停机阶段 {Phase}：采集侧无内存待落盘状态（spool/留证/意图均即时持久化）",
            ShutdownPhase.SaveIntermediateState);
    }

    /// <summary>阶段 5：停止PLC读取 —— 释放全部 PLC 队列，此后不再有任何 PLC IO。</summary>
    private async Task StopPlcReadingStepAsync(CancellationToken budgetToken)
    {
        foreach (var queue in _queues.Values.Distinct())
        {
            try
            {
                using var perQueueCts = CancellationTokenSource.CreateLinkedTokenSource(budgetToken);
                if (!budgetToken.IsCancellationRequested)
                {
                    perQueueCts.CancelAfter(TimeSpan.FromSeconds(2));
                }

                var disposeTask = queue.DisposeAsync().AsTask();
                if (budgetToken.IsCancellationRequested)
                {
                    // 预算已耗尽时仍需触发所有队列释放，但只做短时等待，绝不跳过后续 PLC 连接。
                    await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromMilliseconds(200))).ConfigureAwait(false);
                }
                else
                {
                    await disposeTask.WaitAsync(perQueueCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("PLC 队列释放超时，继续释放其余队列");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PLC 队列释放失败，继续释放其余队列");
            }
        }

        _queues.Clear();
        _heartbeats.Clear();
        _pollRounds.Clear();
        _signatures.Clear();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // 先停扫描循环（不再发起任何新工作），再按同一阶段顺序收尾。
        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("采集循环未在宿主停机期限内退出，继续按当前期限收尾");
        }

        // 停机流水线已走过阶段 1-5（含队列释放），这里只剩扫描循环的收尾。
        if (_sequencedStop)
        {
            return;
        }

        // 兜底路径：未挂停机流水线时按同一阶段顺序收尾，等待共享 10 秒预算（审计 Q04：停机时限覆盖所有等待）。
        using var fallback = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        fallback.CancelAfter(StopDrainBudget);
        var token = fallback.Token;

        StopAcceptingTriggersStep();
        await AwaitInflightTasksStepAsync(token).ConfigureAwait(false);
        CancelNotStartedTasksStep();
        SaveIntermediateStateStep();
        await StopPlcReadingStepAsync(token).ConfigureAwait(false);
        _sequencedStop = true;
    }

    /// <summary>限时汇合在途轮询轮次；超时返回未完成数量（轮询无业务收尾，计数后继续释放队列）。</summary>
    private async Task<int> DrainPollRoundsAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var inflight = _pollRounds.Values.Cast<Task>().ToArray();
        if (inflight.Length == 0)
        {
            return 0;
        }

        var settled = Task.WhenAll(inflight);
        var finished = await Task.WhenAny(settled, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
        if (finished == settled)
        {
            // 汇合成功也要观察异常，避免未观察异常挂在后台。
            try { await settled.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogDebug(ex, "停机汇合轮询轮次时有轮次以异常结束"); }
            return 0;
        }

        return inflight.Count(t => !t.IsCompleted);
    }

    private sealed class HeartbeatState
    {
        public DateTime LastWrite { get; set; }
        public short Value { get; set; }
    }

    private sealed class StartupTriggerGate(string targetKey)
    {
        public string TargetKey { get; } = targetKey;
        public bool Armed { get; set; }
        public bool BlockedByStartupGate { get; set; }
    }
}
