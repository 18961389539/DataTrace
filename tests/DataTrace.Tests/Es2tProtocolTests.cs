using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataTrace.Tests;

/// <summary>ES2T 协议：心跳由 MES 清 0，握手写回 0，质量结果仍入库。</summary>
public sealed class Es2tProtocolTests
{
    [Fact]
    public async Task Heartbeat_PlcPulseMesClear_writes_zero_instead_of_incrementing()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var plc = harness.Plc;
        plc.Heartbeat!.Mode = HeartbeatMode.PlcPulseMesClear;
        plc.Heartbeat.IntervalMs = 200;
        plc.Heartbeat.Enabled = true;
        await harness.ConfigRepository.SavePlcConnectionAsync(plc);
        await harness.RefreshSnapshotAsync();

        harness.Simulator.SetWord(plc.Heartbeat.Address, 1);
        Assert.Equal((ushort)1, harness.Simulator.GetWord(plc.Heartbeat.Address));

        await using var ctx = new CollectionHostedServiceTests.HarnessServiceContext(harness);
        using var stopping = new CancellationTokenSource();
        await ctx.Service.StartAsync(stopping.Token);
        try
        {
            await CollectionHostedServiceTests.WaitUntilAsync(
                () => harness.Simulator.GetWord(plc.Heartbeat!.Address) == 0,
                timeoutMs: 8000);
            Assert.Equal((ushort)0, harness.Simulator.GetWord(plc.Heartbeat.Address));
        }
        finally
        {
            stopping.Cancel();
            await ctx.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Handshake_ClearToZero_writes_zero_and_keeps_quality_result()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var plc = harness.Plc;
        plc.HandshakeAckMode = HandshakeAckMode.ClearToZero;
        await harness.ConfigRepository.SavePlcConnectionAsync(plc);
        await harness.RefreshSnapshotAsync();

        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(
            harness.Simulator, harness.Plc, station, "P-ES2T-ACK0",
            new SimulatedCycleOptions { Random = new Random(11) });

        var written = await harness.RunAsync(station);
        Assert.Equal((short)0, written);
        Assert.Equal((ushort)0, harness.Simulator.GetWord(station.TriggerAddress));

        var records = (await harness.QueryAsync("P-ES2T-ACK0")).Items;
        Assert.Single(records, x => x.Record.StationId == station.Id && x.Record.ResultCode == ResultCodes.Success);
    }

    [Fact]
    public async Task Handshake_default_still_writes_result_code()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(
            harness.Simulator, harness.Plc, station, "P-ES2T-ACK2",
            new SimulatedCycleOptions { Random = new Random(13) });

        Assert.Equal(ResultCodes.Success, await harness.RunAsync(station));
    }
}
