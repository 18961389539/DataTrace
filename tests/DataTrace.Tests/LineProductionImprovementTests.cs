using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Collector;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataTrace.Tests;

public class LineProductionImprovementTests
{
    [Fact]
    public void Physical_endpoint_shares_modbus_but_not_simulators()
    {
        var left = new PlcConnection { Id = 1, Brand = PlcBrand.ModbusTcp, Host = "192.168.0.70", Port = 502 };
        var right = new PlcConnection { Id = 2, Brand = PlcBrand.ModbusTcp, Host = "192.168.0.70", Port = 502 };
        var other = new PlcConnection { Id = 3, Brand = PlcBrand.ModbusTcp, Host = "192.168.0.10", Port = 502 };
        var simA = new PlcConnection { Id = 4, Brand = PlcBrand.Simulator, Host = "127.0.0.1", Port = 6000 };
        var simB = new PlcConnection { Id = 5, Brand = PlcBrand.Simulator, Host = "127.0.0.1", Port = 6000 };

        Assert.True(PlcPhysicalEndpoint.SharesPhysicalDevice(left, right));
        Assert.False(PlcPhysicalEndpoint.SharesPhysicalDevice(left, other));
        Assert.False(PlcPhysicalEndpoint.SharesPhysicalDevice(simA, simB));
        Assert.Equal(1, PlcPhysicalEndpoint.PrimaryId([left, right], right));
    }

    [Fact]
    public void Parameter_watch_covers_excel_limits_and_dispense_fields()
    {
        Assert.True(PlcParameterWatch.ShouldTrack("压装1压力上限"));
        Assert.True(PlcParameterWatch.ShouldTrack("PIN检测下限"));
        Assert.True(PlcParameterWatch.ShouldTrack("左件pin1x上限"));
        Assert.True(PlcParameterWatch.ShouldTrack("1#点胶头自动点胶称重上限"));
        Assert.True(PlcParameterWatch.ShouldTrack("管道温度"));
        Assert.True(PlcParameterWatch.ShouldTrack("点胶量"));
        Assert.True(PlcParameterWatch.ShouldTrack("点胶速度"));
        Assert.True(PlcParameterWatch.ShouldTrack("点胶料号"));
        Assert.False(PlcParameterWatch.ShouldTrack("压装1压力值"));
        Assert.False(PlcParameterWatch.ShouldTrack(new TagDefinition
        {
            Name = "压装1压力上限",
            Address = "",
            Enabled = true
        }));
    }

    [Fact]
    public void Ng_statistics_read_gripper_and_press_results_without_invented_addresses()
    {
        var hits = StationNgStatistics.Detect(
        [
            new TagValue { TagName = "夹爪1拍照NG说明", NumericValue = 2 },
            new TagValue { TagName = "夹爪2拍照NG说明", NumericValue = 0 },
            new TagValue { TagName = "压装1结果", NumericValue = 2 },
            new TagValue { TagName = "压装2结果", NumericValue = 1 }
        ]);

        Assert.Equal(["夹爪1NG统计", "压装1NG统计"], hits.Select(x => x.Category).ToArray());
    }

    [Fact]
    public async Task Two_modbus_connections_on_the_same_endpoint_create_one_driver()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        await repo.SavePlcConnectionAsync(new PlcConnection
        {
            Name = "AC703-A",
            Brand = PlcBrand.ModbusTcp,
            Host = "192.168.0.70",
            Port = 502,
            Enabled = true
        });
        await repo.SavePlcConnectionAsync(new PlcConnection
        {
            Name = "AC703-B",
            Brand = PlcBrand.ModbusTcp,
            Host = "192.168.0.70",
            Port = 502,
            Enabled = true
        });

        var factory = new CountingDriverFactory();
        var service = CreateCollector(ctx, factory);
        await ((IHostedService)service).StartAsync(CancellationToken.None);
        try
        {
            await CollectionHostedServiceTests.WaitUntilAsync(() => factory.CreatedFor.Count(name => name.StartsWith("AC703", StringComparison.Ordinal)) >= 1);
            await Task.Delay(200);
            Assert.Equal(1, factory.CreatedFor.Count(name => name.StartsWith("AC703", StringComparison.Ordinal)));
            Assert.True(service.Queues.TryGetValue(
                (await repo.GetPlcConnectionsAsync()).Single(x => x.Name == "AC703-A").Id, out var first));
            Assert.True(service.Queues.TryGetValue(
                (await repo.GetPlcConnectionsAsync()).Single(x => x.Name == "AC703-B").Id, out var second));
            Assert.Same(first, second);
        }
        finally
        {
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Shared_connection_stations_keep_independent_triggers_on_one_queue()
    {
        await using var harness = await CollectHarness.CreateAsync();
        Assert.All(harness.Stations, station => Assert.Equal(harness.Plc.Id, station.PlcConnectionId));

        var factory = new CountingDriverFactory();
        var service = new CollectionHostedService(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            factory,
            harness.Pipeline,
            harness.Provider.GetRequiredService<IPendingWriteBackStore>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            harness.StatusHub,
            harness.Provider.GetRequiredService<ICollectorDiagnostics>(),
            harness.Provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CollectionHostedService>>());

        await ((IHostedService)service).StartAsync(CancellationToken.None);
        try
        {
            await CollectionHostedServiceTests.WaitUntilAsync(() => service.Queues.ContainsKey(harness.Plc.Id));
            Assert.Equal(1, factory.CreateCount);
            Assert.Single(service.Queues.Values.Distinct());
        }
        finally
        {
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Station_heartbeat_is_cleared_on_shared_connection()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        station.HeartbeatAddress = "D90";
        await harness.ConfigRepository.SaveStationAsync(station);
        var plc = harness.Plc;
        plc.Heartbeat = new HeartbeatSettings
        {
            PlcConnectionId = plc.Id,
            Address = "D0",
            IntervalMs = 200,
            Mode = HeartbeatMode.PlcPulseMesClear,
            Enabled = true
        };
        await harness.ConfigRepository.SavePlcConnectionAsync(plc);
        harness.Simulator.SetInt16("D90", 1);

        var service = CreateCollector(harness);
        await ((IHostedService)service).StartAsync(CancellationToken.None);
        try
        {
            await CollectionHostedServiceTests.WaitUntilAsync(() => harness.Simulator.GetWord("D90") == 0);
        }
        finally
        {
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Plc_limit_change_is_recorded_as_a_to_b()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(1);
        await harness.ConfigRepository.SaveTagAsync(new TagDefinition
        {
            StationId = station.Id,
            Name = "压装1压力上限",
            Address = "D3062",
            DataType = PlcDataType.Float,
            Purpose = TagPurpose.Diagnostic,
            EvaluationMode = TagEvaluationMode.RecordOnly,
            IsRequired = false,
            Enabled = true
        });
        await harness.RefreshSnapshotAsync();
        station = harness.Snapshot.Stations.Single(s => s.Id == station.Id);

        harness.Simulator.SetAscii(station.PalletCodeAddress, "P7701", station.PalletCodeLength, harness.Plc.StringHighByteFirst);
        harness.Simulator.SetFloat("D3062", 12.5f, harness.Plc.FloatWordOrder);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P7701");
        harness.Simulator.SetFloat("D3062", 12.5f, harness.Plc.FloatWordOrder);
        await harness.RunAsync(station);

        var store = harness.Provider.GetRequiredService<ILineRecordStore>();
        Assert.Empty(await store.ListParameterChangesAsync());

        harness.Simulator.SetFloat("D3062", 15f, harness.Plc.FloatWordOrder);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P7702");
        harness.Simulator.SetAscii(harness.Station(0).PalletCodeAddress, "P7702", harness.Station(0).PalletCodeLength, harness.Plc.StringHighByteFirst);
        await harness.RunAsync(harness.Station(0));
        harness.Simulator.SetFloat("D3062", 15f, harness.Plc.FloatWordOrder);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P7702");
        harness.Simulator.SetFloat("D3062", 15f, harness.Plc.FloatWordOrder);
        await harness.RunAsync(station);

        var change = Assert.Single(await store.ListParameterChangesAsync());
        Assert.Equal("压装1压力上限", change.TagName);
        Assert.Equal("12.5", change.OldValue);
        Assert.Equal("15", change.NewValue);
        Assert.Contains("->", change.Summary);
    }

    [Fact]
    public async Task Piece_serials_are_generated_on_first_station_and_carried_forward()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var first = harness.Station(0);
        var second = harness.Station(1);
        first.PositionCount = 8;
        second.PositionCount = 8;
        first.IsFirstStation = true;
        await harness.ConfigRepository.SaveStationAsync(first);
        await harness.ConfigRepository.SaveStationAsync(second);
        await harness.RefreshSnapshotAsync();
        first = harness.Snapshot.Stations.Single(s => s.Id == first.Id);
        second = harness.Snapshot.Stations.Single(s => s.Id == second.Id);

        harness.Simulator.SetAscii(first.PalletCodeAddress, "1006", first.PalletCodeLength, harness.Plc.StringHighByteFirst);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, first, "1006");
        Assert.Equal(ResultCodes.Success, await harness.RunAsync(first));

        var firstQuery = await harness.QueryAsync("1006");
        var firstDetail = await harness.RuntimeStore.GetRecordAsync(firstQuery.Items[0].MonthKey, firstQuery.Items[0].Record.Id);
        Assert.Equal(8, firstDetail!.Products.Count);
        Assert.All(firstDetail.Products, product => Assert.Matches(@"^\d{12}1006[LR][1-4]$", product.SerialNo));
        var expected = firstDetail.Products.OrderBy(p => p.PositionIndex).Select(p => p.SerialNo).ToArray();

        harness.Simulator.SetAscii(second.PalletCodeAddress, "1006", second.PalletCodeLength, harness.Plc.StringHighByteFirst);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, second, "1006");
        await harness.RunAsync(second);
        var secondQuery = await harness.QueryAsync("1006");
        var later = secondQuery.Items.Select(item => item.Record).Single(record => record.StationId == second.Id);
        var laterDetail = await harness.RuntimeStore.GetRecordAsync(secondQuery.Items[0].MonthKey, later.Id);
        Assert.Equal(expected, laterDetail!.Products.OrderBy(p => p.PositionIndex).Select(p => p.SerialNo).ToArray());
    }

    [Fact]
    public async Task Device_alarm_four_fields_are_summarized_from_device_state()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        station.DeviceStateAddress = "D80";
        station.DeviceStateMapJson = StationDeviceStateMap.Serialize(StationDeviceStateMap.Es2tPreset());
        await harness.ConfigRepository.SaveStationAsync(station);
        harness.Simulator.SetInt16("D80", 3);

        var service = CreateCollector(harness);
        await ((IHostedService)service).StartAsync(CancellationToken.None);
        var store = harness.Provider.GetRequiredService<ILineRecordStore>();
        try
        {
            await CollectionHostedServiceTests.WaitUntilAsync(() =>
                store.ListAlarmEpisodesAsync().GetAwaiter().GetResult().Any(item => item.StationId == station.Id && item.RecoveredAt is null));
            var open = Assert.Single(await store.ListAlarmEpisodesAsync(), item => item.StationId == station.Id);
            Assert.False(string.IsNullOrWhiteSpace(open.Reason));
            Assert.Null(open.RecoveredAt);

            harness.Simulator.SetInt16("D80", 1);
            await CollectionHostedServiceTests.WaitUntilAsync(() =>
                store.ListAlarmEpisodesAsync().GetAwaiter().GetResult().Any(item => item.StationId == station.Id && item.RecoveredAt is not null));
            var closed = Assert.Single(await store.ListAlarmEpisodesAsync(), item => item.StationId == station.Id);
            Assert.NotNull(closed.RecoveredAt);
            Assert.True(closed.DurationMs >= 0);
        }
        finally
        {
            await ((IHostedService)service).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Gripper_and_press_ng_are_counted_from_collected_tags()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var first = harness.Station(0);
        await harness.ConfigRepository.SaveTagAsync(new TagDefinition
        {
            StationId = first.Id,
            Name = "夹爪1拍照NG说明",
            Address = "D70",
            DataType = PlcDataType.Int16,
            Purpose = TagPurpose.Diagnostic,
            EvaluationMode = TagEvaluationMode.RecordOnly,
            IsRequired = false,
            Enabled = true
        });
        var press = harness.Station(1);
        await harness.ConfigRepository.SaveTagAsync(new TagDefinition
        {
            StationId = press.Id,
            Name = "压装1结果",
            Address = "D71",
            DataType = PlcDataType.Int16,
            Purpose = TagPurpose.DiscreteResult,
            EvaluationMode = TagEvaluationMode.RecordOnly,
            IsRequired = false,
            Enabled = true
        });
        await harness.RefreshSnapshotAsync();
        first = harness.Snapshot.Stations.Single(s => s.Id == first.Id);
        press = harness.Snapshot.Stations.Single(s => s.Id == press.Id);

        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, first, "P8801");
        harness.Simulator.SetInt16("D70", 2);
        await harness.RunAsync(first);

        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, press, "P8801");
        harness.Simulator.SetInt16("D71", 2);
        await harness.RunAsync(press);

        var store = harness.Provider.GetRequiredService<ILineRecordStore>();
        var counters = await store.ListNgCountersAsync();
        Assert.Contains(counters, item => item.Category == "夹爪1NG统计" && item.Count == 1);
        Assert.Contains(counters, item => item.Category == "压装1NG统计" && item.Count == 1);
        Assert.Contains(await store.ListNgEventsAsync(), item => item.Category == StationNgStatistics.PhotoNgTimeCategory);
    }

    private static CollectionHostedService CreateCollector(CollectHarness harness)
        => new(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<IPlcDriverFactory>(),
            harness.Pipeline,
            harness.Provider.GetRequiredService<IPendingWriteBackStore>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            harness.StatusHub,
            harness.Provider.GetRequiredService<ICollectorDiagnostics>(),
            harness.Provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CollectionHostedService>>());

    private static CollectionHostedService CreateCollector(InfrastructureContext ctx, IPlcDriverFactory factory)
        => new(
            ctx.ScopeFactory,
            factory,
            new StationCollectPipeline(
                ctx.ScopeFactory,
                ctx.Provider.GetRequiredService<DataTrace.Application.Realtime.IRuntimeStatusHub>(),
                ctx.Provider.GetRequiredService<ICollectEventBus>(),
                ctx.Provider.GetRequiredService<ICurveBaselineCache>(),
                ctx.Provider.GetRequiredService<ICollectArchiveStore>(),
                ctx.Provider.GetRequiredService<IPendingWriteBackStore>(),
                new CollectFailureEvidenceStore(ctx.ScopeFactory, ctx.Logger<CollectFailureEvidenceStore>()),
                ctx.Logger<StationCollectPipeline>()),
            ctx.Provider.GetRequiredService<IPendingWriteBackStore>(),
            ctx.Provider.GetRequiredService<ISpoolStore>(),
            ctx.Provider.GetRequiredService<DataTrace.Application.Realtime.IRuntimeStatusHub>(),
            ctx.Provider.GetRequiredService<ICollectorDiagnostics>(),
            ctx.Logger<CollectionHostedService>());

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
}
