using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Diagnostics;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;

namespace DataTrace.Tests;

public class ExtendedSimulatorTests
{
    [Fact]
    public async Task Heartbeat_ticks_increment_and_toggle_and_respects_freeze()
    {
        await using var driver = new InMemoryPlcDriver();
        await driver.ConnectAsync();

        var incHb = new HeartbeatSettings { Address = "D500", Mode = HeartbeatMode.Increment, Enabled = true };
        driver.TickHeartbeat(incHb);
        driver.TickHeartbeat(incHb);
        Assert.Equal((ushort)2, driver.GetWord("D500"));

        var toggleHb = new HeartbeatSettings { Address = "M20", Mode = HeartbeatMode.Toggle, Enabled = true };
        driver.TickHeartbeat(toggleHb);
        Assert.True(driver.GetBit("M20"));
        driver.TickHeartbeat(toggleHb);
        Assert.False(driver.GetBit("M20"));

        driver.Faults.FreezeHeartbeat = true;
        driver.TickHeartbeat(incHb);
        Assert.Equal((ushort)2, driver.GetWord("D500"));
    }

    [Fact]
    public async Task Plc_clock_reader_surfaces_simulator_clock_drift_and_timeout()
    {
        var fixedNow = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Local);
        var reader = new PlcClockReader(() => fixedNow);
        await using var driver = new InMemoryPlcDriver();
        await driver.ConnectAsync();
        var conn = new PlcConnection { Id = 1, Name = "Sim", Brand = PlcBrand.Simulator };

        driver.Faults.ClockDrift = TimeSpan.FromSeconds(120);
        var drifted = await reader.ReadClockAsync(conn, driver);
        Assert.Equal(PlcClockReadStatus.Success, drifted.Status);
        Assert.Equal(120d, drifted.OffsetSeconds);
        Assert.Equal(fixedNow.AddSeconds(120), drifted.PlcTime);

        driver.Faults.ReadTimeout = TimeSpan.FromSeconds(1);
        var timedOut = await reader.ReadClockAsync(conn, driver);
        Assert.Equal(PlcClockReadStatus.ReadFailed, timedOut.Status);
    }

    [Fact]
    public async Task Strategy_signal_tick_updates_registers_across_phases()
    {
        await using var driver = new InMemoryPlcDriver();
        await driver.ConnectAsync();
        var conn = new PlcConnection { Id = 1, Brand = PlcBrand.Simulator, FloatWordOrder = FloatWordOrder.CDAB };
        var station = new Station
        {
            Id = 1,
            Code = "ST01",
            Tags =
            [
                new TagDefinition { Id = 1, Name = "压力", Address = "D100", DataType = PlcDataType.Float, LowerLimit = 10, UpperLimit = 20, Enabled = true }
            ]
        };

        SimulatorScenario.TickStrategySignals(driver, conn, station, 0.2, new Random(1));
        var first = driver.GetWord("D100");
        SimulatorScenario.TickStrategySignals(driver, conn, station, 1.8, new Random(1));
        var second = driver.GetWord("D100");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Mes_simulation_handler_intercepts_sim_uri_and_tracks_idempotency()
    {
        var controller = new MesSimulationController();
        var handler = new SimulatedMesHttpMessageHandler(controller)
        {
            InnerHandler = new HttpClientHandler()
        };
        using var client = new HttpClient(handler);

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "http://sim.local/api/mes/report");
        req1.Headers.TryAddWithoutValidation("Idempotency-Key", "KEY-001");
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "http://sim.local/api/mes/report");
        req2.Headers.TryAddWithoutValidation("Idempotency-Key", "KEY-001");
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);

        Assert.Equal(2, controller.RecentDeliveries.Count);
        Assert.False(controller.RecentDeliveries[1].Duplicate);
        Assert.True(controller.RecentDeliveries[0].Duplicate);

        controller.Mode = MesSimulationMode.ServerError500;
        using var req3 = new HttpRequestMessage(HttpMethod.Post, "http://sim.local/api/mes/report");
        var resp3 = await client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.InternalServerError, resp3.StatusCode);
    }

    [Fact]
    public async Task Historical_simulation_service_generates_records_curves_and_dead_tag()
    {
        var saved = new List<CollectSaveRequest>();
        var snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 1,
                    Code = "OP10",
                    Enabled = true,
                    Sequence = 1,
                    Tags =
                    [
                        new TagDefinition { Id = 1, Name = "死值点", Address = "D100", DataType = PlcDataType.Float, LowerLimit = 10, UpperLimit = 20, Enabled = true },
                        new TagDefinition { Id = 2, Name = "漂移点", Address = "D102", DataType = PlcDataType.Float, LowerLimit = 10, UpperLimit = 20, Enabled = true }
                    ],
                    Curves =
                    [
                        new CurveDefinition
                        {
                            Id = 1,
                            Code = "C1",
                            Name = "曲线",
                            PointCount = 6,
                            Enabled = true,
                            Series = [new CurveSeries { Id = 1, Name = "Y", Role = SeriesRole.Y }]
                        }
                    ]
                }
            ]
        };

        var services = new ServiceCollection();
        services.AddSingleton(StubConfigProxy.Create(snapshot));
        services.AddSingleton<ICollectWriter>(new RecordingCollectWriter(saved));
        await using var sp = services.BuildServiceProvider();

        var sut = new HistoricalSimulationService(sp.GetRequiredService<IServiceScopeFactory>());
        var result = await sut.GenerateAsync(new HistoricalSimulationRequest
        {
            SampleCount = 10,
            SpanHours = 4,
            IncludeSpcDrift = true,
            IncludeDeadTag = true,
            NgPercent = 10
        });

        Assert.Equal(10, result.GeneratedPallets);
        Assert.Equal(10, result.GeneratedRecords);
        Assert.Equal(10, result.GeneratedCurves);
        Assert.Equal(10, saved.Count);
        Assert.All(saved, req => Assert.False(req.RequiresWriteBack));

        var deadValues = saved.Select(r => r.Record.TagValues.First(t => t.TagId == 1).NumericValue).Distinct().ToList();
        Assert.Single(deadValues);
    }

    [Fact]
    public async Task Modbus_tcp_server_handles_fc06_fc10_and_fc03_over_loopback_socket()
    {
        await using var server = new SimulatedModbusTcpServer();
        await server.StartAsync(0);

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
        await using var stream = tcp.GetStream();

        // FC06: Write D10 = 1234
        byte[] fc06 = [0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x01, 0x06, 0x00, 0x0A, 0x04, 0xD2];
        await stream.WriteAsync(fc06);
        var ack06 = new byte[12];
        await stream.ReadExactlyAsync(ack06);
        Assert.Equal((ushort)1234, server.Driver.GetWord("D10"));

        // FC10: Write D20..D21 = [100, 200]
        byte[] fc10 = [0x00, 0x02, 0x00, 0x00, 0x00, 0x0B, 0x01, 0x10, 0x00, 0x14, 0x00, 0x02, 0x04, 0x00, 0x64, 0x00, 0xC8];
        await stream.WriteAsync(fc10);
        var ack10 = new byte[12];
        await stream.ReadExactlyAsync(ack10);
        Assert.Equal((ushort)100, server.Driver.GetWord("D20"));
        Assert.Equal((ushort)200, server.Driver.GetWord("D21"));

        // FC03: Read D20..D21
        byte[] fc03 = [0x00, 0x03, 0x00, 0x00, 0x00, 0x06, 0x01, 0x03, 0x00, 0x14, 0x00, 0x02];
        await stream.WriteAsync(fc03);
        var resp03 = new byte[13];
        await stream.ReadExactlyAsync(resp03);
        Assert.Equal((ushort)100, BinaryPrimitives.ReadUInt16BigEndian(resp03.AsSpan(9, 2)));
        Assert.Equal((ushort)200, BinaryPrimitives.ReadUInt16BigEndian(resp03.AsSpan(11, 2)));
    }

    private class StubConfigProxy : DispatchProxy
    {
        private AppConfigurationSnapshot _snapshot = null!;

        public static IConfigRepository Create(AppConfigurationSnapshot snapshot)
        {
            var proxy = Create<IConfigRepository, StubConfigProxy>();
            ((StubConfigProxy)(object)proxy)._snapshot = snapshot;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == nameof(IConfigRepository.GetSnapshotAsync)
                ? Task.FromResult(_snapshot)
                : null;
    }

    private sealed class RecordingCollectWriter(List<CollectSaveRequest> list) : ICollectWriter
    {
        public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        {
            list.Add(request);
            return Task.CompletedTask;
        }

        public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkSessionAbnormalAsync(string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
