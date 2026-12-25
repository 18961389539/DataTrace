using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace DataTrace.Collector;

public sealed class LineSimulatorStatus
{
    public bool Running { get; set; }
    public string? CurrentPallet { get; set; }
    public string? CurrentStation { get; set; }
    public short? LastResultCode { get; set; }
    public string LastMessage { get; set; } = "未启动";
    public int CompletedPallets { get; set; }
    public int CompletedStations { get; set; }
    public DateTime? LastTriggerTime { get; set; }

    /// <summary>自动跑线被人工留证阻塞：开关仍是启用态，但循环已自行停下，需要先去诊断页处理。</summary>
    public bool PausedByPendingWriteBack { get; set; }

    public LineSimulatorStatus Clone() => new()
    {
        Running = Running,
        CurrentPallet = CurrentPallet,
        CurrentStation = CurrentStation,
        LastResultCode = LastResultCode,
        LastMessage = LastMessage,
        CompletedPallets = CompletedPallets,
        CompletedStations = CompletedStations,
        LastTriggerTime = LastTriggerTime,
        PausedByPendingWriteBack = PausedByPendingWriteBack
    };
}

public interface ILineSimulator
{
    LineSimulatorStatus Status { get; }
    event Action? Changed;
    void SetRunning(bool running);

    /// <summary>
    /// 走一托盘（逐站触发并等回写）。返回是否真的走完了 —— 中途超时/没有可跑的工站都会如实返回，
    /// 调用方不能再把"点过按钮"当成"走完了"。
    /// </summary>
    Task<LineRunResult> RunOnePalletAsync(string? palletCode = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// 一次走线的结果：<see cref="Completed"/> 为 false 时 <see cref="Message"/> 说明卡在哪、
/// 以及该往哪个方向查（通常是采集是否停用、地址/扫描间隔是否配错）。
/// </summary>
public sealed record LineRunResult(bool Completed, string? StoppedAtStation, bool TimedOut, string Message,
    bool NeedsManualReview = false);

public sealed class LineSimulatorHostedService : BackgroundService, ILineSimulator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SimulatorCatalog _simulators;
    private readonly ILogger<LineSimulatorHostedService> _logger;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _stationLocks = new();
    private readonly object _statusGate = new();
    private readonly LineSimulatorStatus _status = new();
    private readonly Random _random = new();
    private int _palletSeq;
    private volatile bool _running;
    private readonly TimeProvider _clock;

    public LineSimulatorHostedService(
        IServiceScopeFactory scopeFactory,
        SimulatorCatalog simulators,
        ILogger<LineSimulatorHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _simulators = simulators;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public LineSimulatorStatus Status
    {
        get
        {
            lock (_statusGate)
            {
                return _status.Clone();
            }
        }
    }

    public event Action? Changed;

    private void UpdateStatus(Action<LineSimulatorStatus> update)
    {
        lock (_statusGate)
        {
            update(_status);
        }

        Changed?.Invoke();
    }

    public void SetRunning(bool running)
    {
        _running = running;
        UpdateStatus(s =>
        {
            s.Running = running;
            s.PausedByPendingWriteBack = false;
            s.LastMessage = running ? "自动仿真运行中" : "已停止";
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(800), _clock, stoppingToken).ConfigureAwait(false);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
                .GetSnapshotAsync(stoppingToken).ConfigureAwait(false);
            if (snapshot.Settings.SimulatorAutoRun && snapshot.PlcConnections.Any(p => p.Enabled && p.Brand == PlcBrand.Simulator))
            {
                SetRunning(true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取仿真配置失败");
        }

        _logger.LogInformation("产线仿真服务已启动");
        var strategyPhase = 0.0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAuxSimulatorsAsync(strategyPhase, stoppingToken).ConfigureAwait(false);
                strategyPhase += 0.35;

                if (!_running)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300), _clock, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var result = await RunAutoCycleAsync(stoppingToken).ConfigureAwait(false);
                if (!result.Completed)
                {
                    // 超时/池满/留证阻塞时绝不再循环开新件：否则在制托盘池一满就会复用号并刷会话抢占报警。
                    if (_running)
                    {
                        _logger.LogWarning("自动仿真已暂停：{Message}", result.Message);
                        _running = false;
                        UpdateStatus(s =>
                        {
                            s.Running = false;
                            s.PausedByPendingWriteBack = result.NeedsManualReview;
                            s.LastMessage = $"自动仿真已暂停：{result.Message}";
                        });
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(1000), _clock, stoppingToken).ConfigureAwait(false);
                    continue;
                }

                var interval = 2500;
                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    interval = Math.Max(500, (await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
                        .GetSnapshotAsync(stoppingToken).ConfigureAwait(false)).Settings.SimulatorIntervalMs);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(interval), _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "产线仿真循环异常");
                UpdateStatus(s => s.LastMessage = ex.Message);
                await Task.Delay(TimeSpan.FromMilliseconds(1000), _clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<LineRunResult> RunAutoCycleAsync(CancellationToken cancellationToken)
    {
        await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UpdateStatus(s => s.PausedByPendingWriteBack = false);
            await using var scope = _scopeFactory.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
                .GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var topology = await PrepareTopologyAsync(scope.ServiceProvider, snapshot, cancellationToken).ConfigureAwait(false);
            if (topology.Failure is { } failure)
            {
                return failure;
            }

            var plan = topology.Plan!;
            var concurrency = Math.Min(plan.Pool, plan.RunStations.Count);
            if (concurrency <= 1)
            {
                var singleCode = AllocatePalletOrFail(plan);
                if (singleCode is null)
                {
                    return FailPoolFull(plan.Pool);
                }

                return await RunSinglePalletCoreAsync(plan, singleCode, cancellationToken).ConfigureAwait(false);
            }

            // 流水线并行在制：最多 concurrency 个托盘错峰推进，各工站独立加锁，互不抢占。
            var codes = new List<string>(concurrency);
            for (var i = 0; i < concurrency; i++)
            {
                var allocated = AllocatePalletOrFail(plan);
                if (allocated is null)
                {
                    break;
                }

                codes.Add(allocated);
                plan.BusyPallets.Add(allocated);
            }

            if (codes.Count == 0)
            {
                return FailPoolFull(plan.Pool);
            }

            var stepDelayMs = Math.Max(150, snapshot.Settings.SimulatorIntervalMs / Math.Max(2, plan.RunStations.Count));
            var tasks = new List<Task<LineRunResult>>(codes.Count);
            for (var i = 0; i < codes.Count; i++)
            {
                var code = codes[i];
                var stagger = i * stepDelayMs;
                tasks.Add(Task.Run(async () =>
                {
                    if (stagger > 0)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(stagger), _clock, cancellationToken).ConfigureAwait(false);
                    }

                    return await RunSinglePalletCoreAsync(plan, code, cancellationToken).ConfigureAwait(false);
                }, cancellationToken));
            }

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var firstFailure = results.FirstOrDefault(r => !r.Completed);
            return firstFailure ?? new LineRunResult(true, null, false, $"本轮 {codes.Count} 个并发托盘已全部走完全线");
        }
        finally
        {
            _runLock.Release();
        }
    }

    public async Task<LineRunResult> RunOnePalletAsync(string? palletCode = null, CancellationToken cancellationToken = default)
    {
        await _runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UpdateStatus(s => s.PausedByPendingWriteBack = false);
            await using var scope = _scopeFactory.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
                .GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var topology = await PrepareTopologyAsync(scope.ServiceProvider, snapshot, cancellationToken).ConfigureAwait(false);
            if (topology.Failure is { } failure)
            {
                return failure;
            }

            var plan = topology.Plan!;
            string code;
            if (!string.IsNullOrWhiteSpace(palletCode))
            {
                code = palletCode.Trim();
                if (plan.BusyPallets.Contains(code))
                {
                    var message = $"托盘 {code} 仍在制，不能再次从首站进入；请等末站关闭会话或先处理在制件";
                    UpdateStatus(s => s.LastMessage = message);
                    return new LineRunResult(false, null, false, message);
                }
            }
            else
            {
                var allocated = AllocatePalletOrFail(plan);
                if (allocated is null)
                {
                    return FailPoolFull(plan.Pool);
                }

                code = allocated;
            }

            if (plan.FirstStation.PalletCodeDataType != PlcDataType.String)
            {
                code = SimulatorScenario.NormalizePalletCode(plan.FirstStation, code);
            }

            return await RunSinglePalletCoreAsync(plan, code, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private sealed record LineSimulationPlan(
        Dictionary<int, PlcConnection> PlcById,
        Station FirstStation,
        IReadOnlyList<Station> RunStations,
        int Pool,
        HashSet<string> BusyPallets,
        int SkippedBeforeFirstCount,
        int SkippedIntermediateCount,
        int NgPercent);

    private async Task<(LineSimulationPlan? Plan, LineRunResult? Failure)> PrepareTopologyAsync(
        IServiceProvider services,
        AppConfigurationSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var plcById = snapshot.PlcConnections.ToDictionary(p => p.Id);
        var stations = snapshot.Stations
            .Where(s => s.Enabled
                        && plcById.TryGetValue(s.PlcConnectionId, out var plc)
                        && plc.Enabled
                        && plc.Brand == PlcBrand.Simulator)
            .OrderBy(s => s.Sequence)
            .ToList();
        if (stations.Count == 0)
        {
            const string message = "没有启用的模拟 PLC / 工站";
            UpdateStatus(s => s.LastMessage = message);
            return (null, new LineRunResult(false, null, false, message));
        }

        var pool = Math.Max(1, snapshot.Settings.SimulatorPalletPool);
        var firstStation = stations.FirstOrDefault(station => station.IsFirstStation);
        if (firstStation is null)
        {
            const string message = "启用的模拟工站里没有首站，无法按产线拓扑仿真";
            UpdateStatus(s => s.LastMessage = message);
            return (null, new LineRunResult(false, null, false, message));
        }

        var beforeFirst = stations.Where(station => station.Sequence < firstStation.Sequence).ToList();
        if (beforeFirst.Count > 0)
        {
            _logger.LogWarning(
                "仿真跳过首站 {First} 之前的启用工站：{Codes}",
                firstStation.Code,
                string.Join(", ", beforeFirst.Select(station => station.Code)));
        }

        var lastStation = stations.LastOrDefault(station => station.IsLastStation);
        var runStations = stations
            .Where(station => station.Sequence >= firstStation.Sequence
                             && (lastStation is null || station.Sequence <= lastStation.Sequence))
            .ToList();
        if (runStations.Count == 0)
        {
            const string message = "首站到末站之间没有可仿真的启用工站";
            UpdateStatus(s => s.LastMessage = message);
            return (null, new LineRunResult(false, null, false, message));
        }

        var intermediateNonSim = snapshot.Stations
            .Where(s => s.Enabled
                        && s.Sequence > firstStation.Sequence
                        && (lastStation is null || s.Sequence < lastStation.Sequence)
                        && (!plcById.TryGetValue(s.PlcConnectionId, out var plc) || !plc.Enabled || plc.Brand != PlcBrand.Simulator))
            .ToList();
        if (intermediateNonSim.Count > 0)
        {
            _logger.LogWarning(
                "仿真链路中间跳过 {Count} 个非模拟/停用 PLC 工站（{Codes}），若这些工站参与拓扑，采集端可能产生跳站记录",
                intermediateNonSim.Count,
                string.Join(", ", intermediateNonSim.Select(s => s.Code)));
        }

        var pendingStore = services.GetRequiredService<IPendingWriteBackStore>();
        foreach (var station in runStations)
        {
            var pending = await pendingStore.FindOldestUnconfirmedAsync(station.Id, cancellationToken)
                .ConfigureAwait(false);
            if (pending is { ManualReviewRequired: true })
            {
                var message =
                    $"工站 {station.Code} 存在待人工核对的回写留证（{pending.SerialNo}），仿真已停止；请在诊断页解除留证后再开自动仿真";
                UpdateStatus(s =>
                {
                    s.PausedByPendingWriteBack = true;
                    s.LastMessage = message;
                });
                return (null, new LineRunResult(false, station.Code, false, message, NeedsManualReview: true));
            }
        }

        var busyPallets = (await services.GetRequiredService<IActiveSessionStore>()
                .ListAsync(cancellationToken).ConfigureAwait(false))
            .Select(session => session.PalletCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return (new LineSimulationPlan(
            plcById,
            firstStation,
            runStations,
            pool,
            busyPallets,
            beforeFirst.Count,
            intermediateNonSim.Count,
            Math.Clamp(snapshot.Settings.SimulatorNgPercent, 0, 100)), null);
    }

    private string? AllocatePalletOrFail(LineSimulationPlan plan)
    {
        var allocated = TryAllocatePalletCode(plan.FirstStation, plan.RunStations, plan.Pool, plan.BusyPallets);
        if (allocated is not null && plan.FirstStation.PalletCodeDataType != PlcDataType.String)
        {
            allocated = SimulatorScenario.NormalizePalletCode(plan.FirstStation, allocated);
        }

        return allocated;
    }

    private LineRunResult FailPoolFull(int pool)
    {
        var message =
            $"托盘池（{pool}）内全部在制，拒绝复用以免会话抢占；请检查卡在中途的工站（常见：回写留证阻塞）并清理在制会话";
        UpdateStatus(s => s.LastMessage = message);
        return new LineRunResult(false, null, false, message);
    }

    private async Task<LineRunResult> RunSinglePalletCoreAsync(
        LineSimulationPlan plan,
        string code,
        CancellationToken cancellationToken)
    {
        var injectNg = _random.Next(100) < plan.NgPercent;
        var ngStationId = injectNg ? plan.RunStations[_random.Next(plan.RunStations.Count)].Id : -1;

        var startMessage = injectNg
            ? $"托盘 {code} 本轮将注入 NG"
            : plan.SkippedIntermediateCount > 0
                ? $"托盘 {code} 上线（警告：跳过 {plan.SkippedIntermediateCount} 个非模拟中间工站）"
                : plan.SkippedBeforeFirstCount > 0
                    ? $"托盘 {code} 上线（已跳过首站前 {plan.SkippedBeforeFirstCount} 站）"
                    : $"托盘 {code} 上线";

        UpdateStatus(s =>
        {
            s.CurrentPallet = code;
            s.LastMessage = startMessage;
        });

        var completedAll = true;
        string? stalledAt = null;
        var timedOut = false;

        foreach (var station in plan.RunStations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stationLock = _stationLocks.GetOrAdd(station.Id, _ => new SemaphoreSlim(1, 1));
            await stationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var plcConfig = plan.PlcById[station.PlcConnectionId];
                var driver = _simulators.Get(plcConfig.Id);
                if (!driver.IsConnected)
                {
                    await driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(station.DeviceStateAddress))
                {
                    driver.SetInt16(station.DeviceStateAddress.Trim(), (short)StationDeviceState.Running);
                }

                if (plcConfig.Heartbeat is { Enabled: true } hb)
                {
                    driver.TickHeartbeat(hb);
                }

                UpdateStatus(s => s.CurrentStation = station.Code);

                SimulatorScenario.LoadStationCycle(driver, plcConfig, station, code, new SimulatedCycleOptions
                {
                    Random = _random,
                    InjectNg = station.Id == ngStationId
                });

                var triggerNow = _clock.GetLocalNow().DateTime;
                UpdateStatus(s => s.LastTriggerTime = triggerNow);

                var timeoutMs = Math.Clamp(Math.Max(plcConfig.TimeoutMs * 4, 8000), 8000, 30000);
                var result = await WaitHandshakeAsync(driver, station, TimeSpan.FromMilliseconds(timeoutMs), _clock, cancellationToken)
                    .ConfigureAwait(false);
                SimulatorScenario.ResetOccupied(driver, station);

                UpdateStatus(s =>
                {
                    s.LastResultCode = result;
                    s.LastMessage = result is null
                        ? $"{station.Code} 等待上位机回写超时"
                        : $"{station.Code} 回写 {ResultCodes.Describe(result.Value)}";
                    if (result is not null)
                    {
                        s.CompletedStations++;
                    }
                });

                if (result is null)
                {
                    completedAll = false;
                    stalledAt = station.Code;
                    timedOut = true;
                    break;
                }
            }
            finally
            {
                stationLock.Release();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(350), _clock, cancellationToken).ConfigureAwait(false);
        }

        UpdateStatus(s =>
        {
            s.CurrentStation = null;
            if (completedAll)
            {
                s.CompletedPallets++;
                s.PausedByPendingWriteBack = false;
                s.LastMessage = $"托盘 {code} 已走完全线";
            }
        });

        return completedAll
            ? new LineRunResult(true, null, false, $"托盘 {code} 已走完全线")
            : new LineRunResult(
                false,
                stalledAt,
                timedOut,
                timedOut
                    ? $"托盘 {code} 在 {stalledAt} 等待上位机回写超时，未走完；请确认采集已启用、该工站是否被回写留证阻塞、地址与扫描间隔是否正确"
                    : $"托盘 {code} 在 {stalledAt} 未走完；请确认采集已启用、该工站地址与扫描间隔是否正确");
    }

    private string? TryAllocatePalletCode(
        Station firstStation,
        IReadOnlyList<Station> runStations,
        int pool,
        HashSet<string> busyPallets)
    {
        // 产线混用 String / Int16 托盘地址时，若首站发 P0001、后站被 Normalize 成 1，
        // 会在 ActiveSessions 里拆成两套身份，末站关不掉首站会话，池一复用就会话抢占。
        // 只要本趟有任一非 String 托盘站，就统一发纯数字号，各站都能读成同一身份。
        var useNumeric = runStations.Any(station => station.PalletCodeDataType != PlcDataType.String)
                         || firstStation.PalletCodeDataType != PlcDataType.String;

        for (var attempt = 0; attempt < Math.Max(pool, 1) * 2; attempt++)
        {
            var seq = Interlocked.Increment(ref _palletSeq) - 1;
            var candidate = useNumeric
                ? ((seq % pool) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : $"P{(seq % pool) + 1:0000}";
            if (!busyPallets.Contains(candidate))
            {
                return candidate;
            }
        }

        // 池内全忙：宁可停仿真，也不复用在制号去刷「还没走完末站又从首站进入」。
        return null;
    }

    private static async Task<short?> WaitHandshakeAsync(
        InMemoryPlcDriver plc,
        Station station,
        TimeSpan timeout,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var isBitTrigger = plc.TryParseAddress(station.TriggerAddress, out var parsed)
            && (parsed.IsBit || PlcAddressRanges.For(PlcBrand.Simulator, parsed.Area) is { IsBitArea: true });
        var hasConfirmAck = DeviceEventProtocol.Enabled(station)
            && !string.IsNullOrWhiteSpace(station.ConfirmationAckAddress)
            && plc.TryParseAddress(station.ConfirmationAckAddress, out var ackAddr);
        var expectedEventId = plc.CurrentEventId;

        var start = clock.GetUtcNow();
        while (clock.GetUtcNow() - start < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hasConfirmAck)
            {
                var ackEventId = unchecked((long)(
                    (ulong)plc.GetWord($"{station.ConfirmationAckAddress}")
                    | ((ulong)GetWordAt(plc, station.ConfirmationAckAddress, 1) << 16)
                    | ((ulong)GetWordAt(plc, station.ConfirmationAckAddress, 2) << 32)
                    | ((ulong)GetWordAt(plc, station.ConfirmationAckAddress, 3) << 48)));
                if (ackEventId != 0 && ackEventId == expectedEventId)
                {
                    return (short)GetWordAt(plc, station.ConfirmationAckAddress, 4);
                }
            }

            if (isBitTrigger)
            {
                var bit = plc.GetBit(station.TriggerAddress);
                if (bit != (station.TriggerValue != 0))
                {
                    return bit ? (short)1 : (short)0;
                }
            }
            else
            {
                var word = (short)plc.GetWord(station.TriggerAddress);
                if (word != station.TriggerValue)
                {
                    return word;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(40), clock, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static ushort GetWordAt(InMemoryPlcDriver plc, string baseAddress, int offsetDelta)
    {
        if (!plc.TryParseAddress(baseAddress, out var addr))
        {
            return 0;
        }

        return plc.GetWord($"{addr.Area}{addr.Offset + offsetDelta}");
    }

    private async Task TickAuxSimulatorsAsync(double phase, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<IConfigRepository>()
                .GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

            foreach (var plc in snapshot.PlcConnections.Where(p => p.Enabled && p.Brand == PlcBrand.Simulator))
            {
                var driver = _simulators.Get(plc.Id);
                if (!driver.IsConnected)
                {
                    continue;
                }

                if (plc.Heartbeat is { Enabled: true } hb)
                {
                    driver.TickHeartbeat(hb);
                }

                if (_running)
                {
                    foreach (var station in snapshot.Stations.Where(s =>
                                 s.Enabled
                                 && s.PlcConnectionId == plc.Id
                                 && !string.IsNullOrWhiteSpace(s.AcquisitionStrategyJson)))
                    {
                        SimulatorScenario.TickStrategySignals(driver, plc, station, phase, _random);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "辅助仿真心跳/策略信号刷新异常");
        }
    }
}
