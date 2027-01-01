using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Simulator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Tests;

/// <summary>
/// 采集扫描循环：连接重建的判定范围，以及配置类问题不再被静默吞掉。
/// </summary>
public class CollectionHostedServiceTests
{
    /// <summary>按需产生模拟驱动并记录创建次数，用来观察"哪些配置改动触发了连接重建"。</summary>
    private sealed class CountingDriverFactory : IPlcDriverFactory
    {
        public int CreateCount;

        public List<string> CreatedFor { get; } = [];

        public IPlcDriver Create(PlcConnection connection)
        {
            Interlocked.Increment(ref CreateCount);
            lock (CreatedFor)
            {
                CreatedFor.Add(connection.Name);
            }

            return new InMemoryPlcDriver();
        }
    }

    private static CollectionHostedService CreateService(InfrastructureContext ctx, IPlcDriverFactory factory)
        => new(
            ctx.ScopeFactory,
            factory,
            new StationCollectPipeline(
                ctx.ScopeFactory,
                ctx.Provider.GetRequiredService<IRuntimeStatusHub>(),
                ctx.Provider.GetRequiredService<ICollectEventBus>(),
                ctx.Provider.GetRequiredService<ICurveBaselineCache>(),
                ctx.Provider.GetRequiredService<ICollectArchiveStore>(),
                ctx.Provider.GetRequiredService<IPendingWriteBackStore>(),
                new CollectFailureEvidenceStore(ctx.ScopeFactory, ctx.Logger<CollectFailureEvidenceStore>()),
                ctx.Logger<StationCollectPipeline>()),
            ctx.Provider.GetRequiredService<IPendingWriteBackStore>(),
            ctx.Provider.GetRequiredService<ISpoolStore>(),
            ctx.Provider.GetRequiredService<IRuntimeStatusHub>(),
            ctx.Provider.GetRequiredService<ICollectorDiagnostics>(),
            ctx.Logger<CollectionHostedService>());

    /// <summary>启动后台服务，等条件成立再停机（比 HostedServiceProbe 更细，可分阶段断言）。</summary>
    internal static async Task RunUntilAsync(
        CollectionHostedService service,
        Func<bool> condition,
        Func<string>? diagnostics = null,
        int timeoutMs = 15000)
    {
        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            var startedAt = DateTime.UtcNow;
            while (!condition())
            {
                if ((DateTime.UtcNow - startedAt).TotalMilliseconds > timeoutMs)
                {
                    var detail = diagnostics?.Invoke() ?? "";
                    throw new TimeoutException(
                        "采集服务在超时前未满足条件" + (string.IsNullOrEmpty(detail) ? "" : $"；日志：{detail}"));
                }

                await Task.Delay(20);
            }
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        var startedAt = DateTime.UtcNow;
        while (!condition())
        {
            if ((DateTime.UtcNow - startedAt).TotalMilliseconds > timeoutMs)
            {
                throw new TimeoutException("等待条件成立超时");
            }

            await Task.Delay(20);
        }
    }

    private static bool Logged(InfrastructureContext ctx, string fragment)
        => ctx.Logs.Snapshot().Any(x => x.Message.Contains(fragment));

    // ---------- 采集循环的耗时度量 ----------

    /// <summary>
    /// 工作耗时的读数里不能含"等待扫描间隔"的时间。
    /// </summary>
    /// <remarks>
    /// 回填一个埋点错误：读数原来写在 finally 里，而 finally 跑在 Task.Delay 之后，
    /// 于是每轮工作量恒等于扫描间隔 —— 实测表现为"平均 200ms、配置 200ms、28 轮超时"，
    /// 而同一页上扫描与心跳都是 0ms：那 200ms 就是等待本身。
    /// 工作量把等待算进去之后，"超时"永远在报，这一页也就失去了意义。
    /// </remarks>
    [Fact]
    public async Task Loop_work_time_excludes_the_scan_interval_wait()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var service = CreateService(ctx, new CountingDriverFactory());
        var diagnostics = ctx.Provider.GetRequiredService<ICollectorDiagnostics>();

        // 头几轮还要建连接、拉配置快照，看稳定态。
        await RunUntilAsync(service, () => diagnostics.Loop.Ticks.Count >= 6, () => ctx.Logs.Dump());

        Assert.All(diagnostics.Loop.Ticks.Take(3), tick =>
        {
            Assert.True(
                tick.WorkMs < tick.ConfiguredIntervalMs,
                $"第 {tick.At:HH:mm:ss} 轮的工作耗时 {tick.WorkMs}ms 不该含等待（间隔 {tick.ConfiguredIntervalMs}ms）");
            Assert.False(tick.Overran);
        });
    }

    // ---------- 连接重建的判定范围（P9） ----------

    [Fact]
    public async Task ChangingOnlyStationConfig_doesNotRebuildPlcConnections()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var factory = new CountingDriverFactory();
        var service = CreateService(ctx, factory);
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var status = ctx.Provider.GetRequiredService<IRuntimeStatusHub>();

        // 连接建好之后再改工站配置：版本号会 +1，但 PLC 连接本身没变。
        var mutator = Task.Run(async () =>
        {
            await WaitUntilAsync(() => Volatile.Read(ref factory.CreateCount) >= 1);
            var station = (await repo.GetStationsAsync()).First();
            station.Name = $"{station.Name}-改名";
            await repo.SaveStationAsync(station);
        });

        // 服务认出这次变更后会刷新工站状态，用状态里的新名字作为"这一轮已经处理完"的信号。
        await RunUntilAsync(service, () => status.Stations.Any(x => x.StationName.EndsWith("-改名", StringComparison.Ordinal)));
        await mutator;

        // 只改点位/工站不该把 PLC 连接拆掉重建（现场表现就是产线全体断线重连）。
        Assert.Equal(1, Volatile.Read(ref factory.CreateCount));
    }

    [Fact]
    public async Task ChangingPlcConnection_rebuildsThatConnection()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var factory = new CountingDriverFactory();
        var service = CreateService(ctx, factory);
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var plcId = (await repo.GetPlcConnectionsAsync()).Single().Id;

        var mutator = Task.Run(async () =>
        {
            await WaitUntilAsync(() => Volatile.Read(ref factory.CreateCount) >= 1);
            var plc = await repo.GetPlcConnectionAsync(plcId);
            plc!.TimeoutMs = 4321;
            await repo.SavePlcConnectionAsync(plc);
        });

        // 连接参数变了必须重建，否则新超时永远不生效。
        await RunUntilAsync(service, () => Volatile.Read(ref factory.CreateCount) >= 2);
        await mutator;

        Assert.Equal(2, Volatile.Read(ref factory.CreateCount));
    }

    // ---------- 配置类问题不再静默（P1） ----------

    [Fact]
    public void Signature_coversDriverAndPlanningRelevantFieldsOnly()
    {
        var plc = new PlcConnection
        {
            Id = 7,
            Name = "一号线",
            Brand = PlcBrand.SiemensS7,
            Host = "10.0.0.5",
            Port = 102,
            TimeoutMs = 2000,
            MergeGapWords = 16,
            Extra = "0,1",
            Heartbeat = new HeartbeatSettings { Address = "MW10", IntervalMs = 1000, Enabled = true }
        };

        var baseline = PlcConnectionSignature.Of(plc);
        Assert.Equal(baseline, PlcConnectionSignature.Of(Clone(plc)));

        // 影响驱动/读计划的每一项都必须让签名变化，否则改了参数却不会重建连接。
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Name = "二号线")));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Host = "10.0.0.6")));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Port = 103)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.TimeoutMs = 5000)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.MergeGapWords = 32)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.StringHighByteFirst = false)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.FloatWordOrder = DataTrace.Domain.Enums.FloatWordOrder.ABCD)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Extra = "0,2")));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Enabled = false)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Heartbeat!.Address = "MW12")));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Heartbeat!.IntervalMs = 2000)));
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Heartbeat = null)));

        // Brand 变了也要重建（换了品牌就是另一套协议与解析器）。
        Assert.NotEqual(baseline, PlcConnectionSignature.Of(Clone(plc, x => x.Brand = PlcBrand.ModbusTcp)));
    }

    private static PlcConnection Clone(PlcConnection source, Action<PlcConnection>? mutate = null)
    {
        var copy = new PlcConnection
        {
            Id = source.Id,
            Name = source.Name,
            Brand = source.Brand,
            Host = source.Host,
            Port = source.Port,
            TimeoutMs = source.TimeoutMs,
            FloatWordOrder = source.FloatWordOrder,
            StringHighByteFirst = source.StringHighByteFirst,
            MergeGapWords = source.MergeGapWords,
            Enabled = source.Enabled,
            Extra = source.Extra,
            Heartbeat = source.Heartbeat is null
                ? null
                : new HeartbeatSettings
                {
                    Address = source.Heartbeat.Address,
                    IntervalMs = source.Heartbeat.IntervalMs,
                    Mode = source.Heartbeat.Mode,
                    Enabled = source.Heartbeat.Enabled
                }
        };
        mutate?.Invoke(copy);
        return copy;
    }

    [Fact]
    public async Task BitAddressTrigger_isReportedInsteadOfSilentlySkipped()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var station = (await repo.GetStationsAsync()).First();

        // 位地址解析得出来，但进不了读计划：以前这里静默 continue，工站永远不触发且无人知道。
        station.TriggerAddress = "M100";
        await repo.SaveStationAsync(station);

        var service = CreateService(ctx, new CountingDriverFactory());
        await RunUntilAsync(service, () => Logged(ctx, "是位地址"), () => ctx.Logs.Dump());

        var warning = ctx.Logs.Snapshot().First(x => x.Message.Contains("是位地址")).Message;
        Assert.Contains("M100", warning);
        Assert.Contains(station.Code, warning);
        Assert.Contains("字地址", warning);
    }

    [Fact]
    public async Task UnparsableHeartbeatAddress_isReported()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var plc = (await repo.GetPlcConnectionsAsync()).Single();
        plc.Heartbeat!.Address = "ZZ999";
        await repo.SavePlcConnectionAsync(plc);

        var service = CreateService(ctx, new CountingDriverFactory());
        await RunUntilAsync(service, () => Logged(ctx, "心跳地址"));

        Assert.Contains(ctx.Logs.Snapshot(), x => x.Message.Contains("ZZ999"));
    }

    [Fact]
    public async Task FailingHeartbeat_retriesAtHeartbeatIntervalNotEveryScan()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();

        // 心跳周期 1 秒，扫描周期 200 毫秒：写失败时若只在成功时推进时间戳，
        // 每个扫描周期都会重试一次，把扫描循环拖慢 5 倍。
        var plc = (await repo.GetPlcConnectionsAsync()).Single();
        plc.Heartbeat!.IntervalMs = 1000;
        await repo.SavePlcConnectionAsync(plc);

        var factory = new HeartbeatFailingDriverFactory();
        var service = CreateService(ctx, factory);

        await RunUntilAsync(service, () => Volatile.Read(ref factory.HeartbeatWrites) >= 1);
        var afterFirstFailure = Volatile.Read(ref factory.HeartbeatWrites);
        await Task.Delay(900);

        // 900ms 内（不足一个心跳周期）不该再出现成批的重试。
        Assert.Equal(afterFirstFailure, Volatile.Read(ref factory.HeartbeatWrites));
    }

    /// <summary>
    /// 历史脏配置的兜底：触发值等于回写码时，写完响应码寄存器仍等于触发值。
    /// </summary>
    /// <remarks>
    /// 这种情况以前会一个扫描周期采一次同一托盘（实测约 2 秒落库 3 条以上）。
    /// 现在采集侧要跳过该工站并留下明确说明，而不是继续循环。
    /// </remarks>
    [Fact]
    public async Task WriteBackTriggerValue_isSkippedInsteadOfLooping()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);

        // 绕开仓储（仓储会拒绝这种配置）直接改库，模拟现场已经存在的坏数据。
        using (var scope = harness.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
            var stored = await db.Stations.FirstAsync(x => x.Id == station.Id);
            stored.TriggerValue = ResultCodes.Success;
            await db.SaveChangesAsync();
        }

        SimulatorScenario.LoadStationCycle(
            harness.Simulator, harness.Plc, station, "P0009", new SimulatedCycleOptions { Random = new Random(7) });
        // 触发位正好等于触发值：等同于"上一轮写完响应码后没被清掉"，也就是无限重复采集的现场形态。
        harness.Simulator.SetWord(station.TriggerAddress, (ushort)ResultCodes.Success);
        Assert.Equal(ResultCodes.Success, (short)harness.Simulator.GetWord(station.TriggerAddress));

        await using var ctx = new HarnessServiceContext(harness);
        await RunUntilAsync(ctx.Service, () => ctx.Logged("回写码"));

        // 跳过而不是循环：这条托盘一条记录都不该产生。
        Assert.Empty((await harness.QueryAsync("P0009")).Items);
        var warning = harness.Logs.Snapshot().First(x => x.Message.Contains("回写码")).Message;
        Assert.Contains(station.Code, warning);
    }

    /// <summary>
    /// 一条线没有启用的末站：会话永远不会关闭，必须给出说明。
    /// </summary>
    [Fact]
    public async Task LineWithoutEnabledLastStation_isReported()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var lastStations = (await repo.GetStationsAsync()).Where(x => x.IsLastStation).ToList();
        Assert.NotEmpty(lastStations);
        foreach (var last in lastStations)
        {
            last.Enabled = false;
            await repo.SaveStationAsync(last);
        }

        var service = CreateService(ctx, new CountingDriverFactory());
        await RunUntilAsync(service, () => Logged(ctx, "没有任何启用的末站"));

        Assert.Contains(ctx.Logs.Snapshot(), x => x.Message.Contains("会话永远不会关闭"));
    }

    [Fact]
    public async Task DeviceStateAddress_roundtrips_validates_conflicts_shifts_on_copy_and_polls_live_states()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetSnapshotAsync();
        var plc = snapshot.PlcConnections.First();
        var station = snapshot.Stations.First();

        // 1) 保存、重读与快照包含 DeviceStateAddress（例如 D100）。
        station.DeviceStateAddress = "D100";
        station.DeviceStateMapJson = StationDeviceStateMap.Serialize(StationDeviceStateMap.Es2tPreset());
        await repo.SaveStationAsync(SaveStationCommand.From(station));
        var reloaded = await repo.GetStationAsync(station.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("D100", reloaded!.DeviceStateAddress);
        Assert.Contains("\"raw\":2", reloaded.DeviceStateMapJson);
        Assert.Contains("\"state\":4", reloaded.DeviceStateMapJson);

        var updatedSnapshot = await repo.GetSnapshotAsync();
        var bundle = ConfigurationSnapshotComponents.Build(updatedSnapshot);
        Assert.Equal("D100", bundle.Stations.Stations.Single(s => s.Id == station.Id).DeviceStateAddress);
        Assert.Equal(reloaded.DeviceStateMapJson, bundle.Stations.Stations.Single(s => s.Id == station.Id).DeviceStateMapJson);

        // 2) 地址合法性（拒绝位地址）与地址冲突分析（检测点位重复使用 D100）。
        var bitStation = SaveStationCommand.From(reloaded).ToEntity();
        bitStation.DeviceStateAddress = "M100";
        var bitErrors = DataTrace.Plc.Planning.StationAcquisitionContract.ValidateForSave(bitStation, plc);
        Assert.Contains(bitErrors, e => e.Contains("设备状态地址"));

        var conflicts = PlcAddressConflictAnalyzer.Analyze(
            plc.Brand, "D100", PlcDataType.Int16, 0, excludeTagId: null,
            reloaded.Tags.ToList(), reloaded, [], plc);
        Assert.Contains(conflicts, c => c.Category == "设备状态地址");

        // 3) 周期扫描按工站映射把 PLC 原始码翻译成软件七态。
        var driver = new InMemoryPlcDriver();
        driver.SetInt16("D100", 1);
        var hub = ctx.Provider.GetRequiredService<IRuntimeStatusHub>();
        var service = CreateService(ctx, new FixedDriverFactory(driver));

        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.DeviceStateCode == 1
                && s.DeviceState == StationDeviceState.Running));

            driver.SetInt16("D100", 2);
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.DeviceStateCode == 2
                && s.DeviceState == StationDeviceState.Paused));

            driver.SetInt16("D100", 3);
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.DeviceStateCode == 3
                && s.DeviceState == StationDeviceState.Fault));
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DirectPlcBitAndWordAlarms_save_validate_poll_independently_and_drive_alarm_lifecycle()
    {
        // 1) 多品牌位地址校验：三菱 M10/D100.3、西门子 DB1.DBX0.0、Modbus 0x00010、欧姆龙 CIO0.0、基恩士 MR100 均合法；无效语法拒绝。
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.MitsubishiMc3E, "M10", out _, out _));
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.MitsubishiMc3E, "D100.3", out _, out _));
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.SiemensS7, "DB1.DBX0.0", out _, out _));
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.ModbusTcp, "0x00010", out _, out _));
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.OmronFins, "CIO0.0", out _, out _));
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.KeyenceKv, "MR100", out _, out _));
        Assert.False(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.MitsubishiMc3E, "ZZ999", out _, out _));

        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetSnapshotAsync();
        var plc = snapshot.PlcConnections.First();
        var station = snapshot.Stations.First();

        // 2) 保存三条独立 PLC 设备报警：M10=True(电机过热)、D100.3=True(变频器报警)、M11=False(常闭急停/断线)。
        var motorOverheatId = await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "电机过热", true, null, StationAlarmCompare.Above, null, 500, "M10位触发",
            PlcAddress: "M10", TriggerWhenTrue: true, Severity: AlarmSeverity.Critical));
        await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "变频器报警", true, null, StationAlarmCompare.Above, null, 500, "字内位",
            PlcAddress: "D100.3", TriggerWhenTrue: true, Severity: AlarmSeverity.High));
        await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "常闭安全回路", true, null, StationAlarmCompare.Above, null, 500, "常闭=False报警",
            PlcAddress: "M11", TriggerWhenTrue: false, Severity: AlarmSeverity.Critical));

        var updatedSnapshot = await repo.GetSnapshotAsync();
        var bundle = ConfigurationSnapshotComponents.Build(updatedSnapshot);
        var savedMotor = bundle.Alarms.Alarms.Single(a => a.Id == motorOverheatId);
        Assert.Equal("M10", savedMotor.PlcAddress);
        Assert.True(savedMotor.TriggerWhenTrue);
        Assert.Equal(AlarmSeverity.Critical, savedMotor.Severity);

        // 非法 PLC 地址保存到报警必须拦截。
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "坏报警", true, null, StationAlarmCompare.Above, null, 1000, null,
            PlcAddress: "INVALID_ADDR", TriggerWhenTrue: true)));

        // 同工站重复绑定同一位(M10)必须被仓储层拦截；同字不同位(D500.0 与 D500.1)应允许共享保存。
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "重复M10", true, null, StationAlarmCompare.Above, null, 1000, null,
            PlcAddress: "m10", TriggerWhenTrue: true)));
        var wordBit0Id = await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "状态字位0", true, null, StationAlarmCompare.Above, null, 1000, null,
            PlcAddress: "D500.0", TriggerWhenTrue: true));
        var wordBit1Id = await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "状态字位1", true, null, StationAlarmCompare.Above, null, 1000, null,
            PlcAddress: "D500.1", TriggerWhenTrue: true));
        Assert.True(wordBit0Id > 0 && wordBit1Id > 0);
        await repo.DeleteStationAlarmAsync(wordBit0Id);
        await repo.DeleteStationAlarmAsync(wordBit1Id);

        // 地址冲突分析必须能识别与报警 D100.3 重叠的 D100 占用。
        var reloadedStation = updatedSnapshot.Stations.Single(s => s.Id == station.Id);
        var conflicts = PlcAddressConflictAnalyzer.Analyze(
            plc.Brand, "D100", PlcDataType.Int16, 0, excludeTagId: null,
            reloadedStation.Tags.ToList(), reloadedStation, [], plc);
        Assert.Contains(conflicts, c => c.Category == "设备报警" && c.Name == "变频器报警");

        // 3) 无采集触发情况下独立周期扫描 M10=True、D100.3=True，并随信号恢复自动撤回。
        var driver = new InMemoryPlcDriver();
        driver.SetBit("M10", true);
        driver.SetBit("D100.3", true);
        driver.SetBit("M11", true); // 常闭正常为 True -> 不触发
        var hub = ctx.Provider.GetRequiredService<IRuntimeStatusHub>();
        var service = CreateService(ctx, new FixedDriverFactory(driver));

        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.LiveDeviceAlarms.Any(a => a.Name == "电机过热" && a.Active)
                && s.LiveDeviceAlarms.Any(a => a.Name == "变频器报警" && a.Active)
                && s.LiveDeviceAlarms.Any(a => a.Name == "常闭安全回路" && !a.Active)));

            var raised = StationCustomAlarmRules.Evaluate(updatedSnapshot.Stations, hub.Stations);
            var motorLineAlarm = Assert.Single(raised, a => a.Message.Contains("电机过热"));
            Assert.Equal(AlarmSeverity.Critical, motorLineAlarm.Severity);
            Assert.Equal("True (1)", motorLineAlarm.RawValue);
            Assert.Contains(raised, a => a.Message.Contains("变频器报警") && a.Severity == AlarmSeverity.High);
            Assert.DoesNotContain(raised, a => a.Message.Contains("常闭安全回路"));

            // 等待采样周期（500ms）后翻转：M10 恢复 False，M11 变为 False（常闭触发）。
            await Task.Delay(550);
            driver.SetBit("M10", false);
            driver.SetBit("M11", false);

            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.LiveDeviceAlarms.Any(a => a.Name == "电机过热" && !a.Active)
                && s.LiveDeviceAlarms.Any(a => a.Name == "常闭安全回路" && a.Active)));

            var recovered = StationCustomAlarmRules.Evaluate(updatedSnapshot.Stations, hub.Stations);
            Assert.DoesNotContain(recovered, a => a.Message.Contains("电机过热"));
            Assert.Contains(recovered, a => a.Message.Contains("常闭安全回路") && a.RawValue == "False (0)");
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task AlarmAddressRecommender_conflict_analyzer_and_bit_probe_work_across_brands()
    {
        // 1) 连续位递增与跨字/字节进位
        Assert.True(PlcAddressRecommender.TryAdvanceAlarmAddress(PlcBrand.MitsubishiMc3E, "M10", out var nextM));
        Assert.Equal("M11", nextM);
        Assert.True(PlcAddressRecommender.TryAdvanceAlarmAddress(PlcBrand.MitsubishiMc3E, "D500.15", out var nextWordBit));
        Assert.Equal("D501.0", nextWordBit);
        Assert.True(PlcAddressRecommender.TryAdvanceAlarmAddress(PlcBrand.SiemensS7, "DB1.DBX0.7", out var nextS7Bit));
        Assert.Equal("DB1.DBX1.0", nextS7Bit);
        Assert.True(PlcAddressRecommender.TryAdvanceAlarmAddress(PlcBrand.ModbusTcp, "0x00010", out var nextModbus));
        Assert.Equal("0x00011", nextModbus);
        Assert.True(PlcAddressRecommender.TryAdvanceAlarmAddress(PlcBrand.OmronFins, "CIO0.15", out var nextOmron));
        Assert.Equal("CIO1.0", nextOmron);
        Assert.True(PlcAddressRecommender.TryAdvanceAlarmAddress(PlcBrand.KeyenceKv, "MR100", out var nextKeyence));
        Assert.Equal("MR101", nextKeyence);

        // 2) 冲突分析：同字不同位（D500.0 与 D500.1）共享读取不判冲突；完全相同位或与点位字重叠才告警
        var station = new Station
        {
            Id = 1,
            PlcConnectionId = 1,
            Code = "ST01",
            Name = "测试站",
            TriggerAddress = "D100",
            PalletCodeAddress = "D110",
            PalletCodeLength = 4,
            Tags = [new TagDefinition { Id = 10, Name = "压力", Address = "D200", DataType = PlcDataType.Float, Source = TagDataSource.Plc }],
            Alarms =
            [
                new StationAlarmDefinition { Id = 1, StationId = 1, Name = "报警0", Enabled = true, PlcAddress = "D500.0" },
                new StationAlarmDefinition { Id = 2, StationId = 1, Name = "M10报警", Enabled = true, PlcAddress = "M10" }
            ]
        };

        Assert.Empty(PlcAddressConflictAnalyzer.AnalyzeAlarm(
            PlcBrand.MitsubishiMc3E, "D500.1", null, null, station, [], null));
        Assert.NotEmpty(PlcAddressConflictAnalyzer.AnalyzeAlarm(
            PlcBrand.MitsubishiMc3E, "D500.0", null, null, station, [], null));
        Assert.NotEmpty(PlcAddressConflictAnalyzer.AnalyzeAlarm(
            PlcBrand.MitsubishiMc3E, "D200.3", null, null, station, [], null));
        Assert.Empty(PlcAddressConflictAnalyzer.AnalyzeAlarm(
            PlcBrand.MitsubishiMc3E, "D500.0", excludeAlarmId: 1, "报警0", station, [], null));

        // 推荐自动跳过 M10（已有）与保留区（M11）落到 M12
        Assert.True(PlcAddressOccupancy.TryComputeBitOrWord(PlcBrand.MitsubishiMc3E, "M11", out var reservedM11, out _));
        Assert.True(PlcAddressRecommender.TryRecommendAlarmAddress(
            PlcBrand.MitsubishiMc3E, "M10", null, null, station, [], null, [reservedM11],
            out var recAddr, out _));
        Assert.Equal("M12", recAddr);

        // 3) PlcConnectionProbe.ReadBitAsync 只读单点试读（临时连接走模拟器驱动）
        var simConn = new PlcConnection { Id = 77, Name = "Sim", Brand = PlcBrand.Simulator, Host = "127.0.0.1", Port = 5000, Enabled = true };
        var simDriver = new InMemoryPlcDriver();
        simDriver.SetBit("M10", true);
        var probe = new PlcConnectionProbe(
            new NoQueueAccess(),
            new FixedDriverFactory(simDriver),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PlcConnectionProbe>.Instance);

        var bitProbe = await probe.ReadBitAsync(simConn, "M10");
        Assert.True(bitProbe.Ok);
        Assert.True(bitProbe.Value);
        Assert.Equal("True (1)", bitProbe.RawText);
    }

    [Fact]
    public async Task DirectPlcAlarm_hot_reload_of_address_invalidates_stale_sample_even_with_long_interval()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetSnapshotAsync();
        var station = snapshot.Stations.First();

        // 配置一条采样周期 30 秒的 M10=True 报警（此时 M10=True -> 报警激活）
        var alarmId = await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
            0, station.Id, "热更新测试报警", true, null, StationAlarmCompare.Above, null, 30000, null,
            PlcAddress: "M10", TriggerWhenTrue: true, Severity: AlarmSeverity.Critical));

        var driver = new InMemoryPlcDriver();
        driver.SetBit("M10", true);
        driver.SetBit("M12", false);
        var hub = ctx.Provider.GetRequiredService<IRuntimeStatusHub>();
        var service = CreateService(ctx, new FixedDriverFactory(driver));

        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.LiveDeviceAlarms.Any(a => a.AlarmId == alarmId && a.Active && a.Address == "M10")));

            // 立刻把同一条报警改绑到 M12（当前 False），且保持 30000ms 采样周期；
            // 若旧采样缓存不随地址失效，则 30 秒内都会错用 M10 的 True 值！
            await repo.SaveStationAlarmAsync(new SaveStationAlarmCommand(
                alarmId, station.Id, "热更新测试报警", true, null, StationAlarmCompare.Above, null, 30000, null,
                PlcAddress: "M12", TriggerWhenTrue: true, Severity: AlarmSeverity.Critical));

            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id
                && s.LiveDeviceAlarms.Any(a => a.AlarmId == alarmId && !a.Active && a.Address == "M12")));
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task DeviceState_downgrades_to_offline_when_plc_scan_fails_or_cools_down()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetSnapshotAsync();
        var station = snapshot.Stations.First();

        station.DeviceStateAddress = "D1050";
        await repo.SaveStationAsync(SaveStationCommand.From(station));

        var inner = new InMemoryPlcDriver();
        inner.SetInt16("D1050", (short)StationDeviceState.Running);
        var driver = new ToggleFailDriver(inner);
        var hub = ctx.Provider.GetRequiredService<IRuntimeStatusHub>();
        var service = CreateService(ctx, new FixedDriverFactory(driver));

        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id && s.DeviceState == StationDeviceState.Running));

            driver.ShouldFail = true;
            await WaitUntilAsync(() => hub.Stations.Any(s =>
                s.StationId == station.Id && s.DeviceState == StationDeviceState.Offline));
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    private sealed class ToggleFailDriver(InMemoryPlcDriver inner) : IPlcDriver
    {
        public volatile bool ShouldFail;

        public PlcBrand Brand => inner.Brand;
        public PlcCapabilities Capabilities => inner.Capabilities;
        public bool IsConnected => !ShouldFail && inner.IsConnected;
        public bool TryParseAddress(string text, out PlcAddress address) => inner.TryParseAddress(text, out address);
        public Task ConnectAsync(CancellationToken cancellationToken = default)
            => ShouldFail ? throw new PlcDriverException("模拟断线") : inner.ConnectAsync(cancellationToken);
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => inner.DisconnectAsync(cancellationToken);
        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
            => ShouldFail ? throw new PlcDriverException("模拟读取断线") : inner.ReadWordsAsync(start, wordCount, cancellationToken);
        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
            => ShouldFail ? throw new PlcDriverException("模拟写入断线") : inner.WriteWordsAsync(start, words, cancellationToken);
        public Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
            => ShouldFail ? throw new PlcDriverException("模拟位读断线") : inner.ReadBitAsync(address, cancellationToken);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class NoQueueAccess : IPlcQueueAccess
    {
        public bool TryGetTrialQueue(int plcConnectionId, out DataTrace.Plc.Queue.PlcRequestQueue queue, out string? reason)
        {
            queue = null!;
            reason = "no queue";
            return false;
        }
    }

    private sealed class FixedDriverFactory(IPlcDriver driver) : IPlcDriverFactory
    {
        public IPlcDriver Create(PlcConnection connection) => driver;
    }

    /// <summary>把采集环境包装成与 InfrastructureContext 一致的两件事：服务实例 + 日志查询。</summary>
    internal sealed class HarnessServiceContext : IAsyncDisposable
    {
        private readonly CollectHarness _harness;

        public HarnessServiceContext(CollectHarness harness)
        {
            _harness = harness;
            Service = new CollectionHostedService(
                harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                harness.Provider.GetRequiredService<IPlcDriverFactory>(),
                harness.Pipeline,
                harness.Provider.GetRequiredService<IPendingWriteBackStore>(),
                harness.Provider.GetRequiredService<ISpoolStore>(),
                harness.StatusHub,
                harness.Provider.GetRequiredService<ICollectorDiagnostics>(),
                harness.Provider.GetRequiredService<ILogger<CollectionHostedService>>());
        }

        public CollectionHostedService Service { get; }

        public bool Logged(string fragment) => _harness.Logs.Snapshot().Any(x => x.Message.Contains(fragment));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>心跳写入一律失败的驱动，用于观察重试节奏。</summary>
    private sealed class HeartbeatFailingDriverFactory : IPlcDriverFactory
    {
        public int HeartbeatWrites;

        public IPlcDriver Create(PlcConnection connection) => new FailingWriteDriver(() => Interlocked.Increment(ref HeartbeatWrites));

        private sealed class FailingWriteDriver(Action onWrite) : IPlcDriver
        {
            private readonly MitsubishiAddressParser _parser = new();

            public PlcBrand Brand => PlcBrand.Simulator;

            public PlcCapabilities Capabilities => PlcCapabilities.Simulator;

            public bool IsConnected { get; private set; }

            public bool TryParseAddress(string text, out PlcAddress address) => _parser.TryParse(text, out address);

            public Task ConnectAsync(CancellationToken cancellationToken = default)
            {
                IsConnected = true;
                return Task.CompletedTask;
            }

            public Task DisconnectAsync(CancellationToken cancellationToken = default)
            {
                IsConnected = false;
                return Task.CompletedTask;
            }

            public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
                => Task.FromResult(new ushort[wordCount]);

            public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
            {
                onWrite();
                // 驱动保持"已连接"（心跳写失败属于业务错误），避免连带触发连接熔断。
                throw new PlcDriverException("模拟心跳写入失败");
            }

            public ValueTask DisposeAsync()
            {
                IsConnected = false;
                return ValueTask.CompletedTask;
            }
        }
    }
}



