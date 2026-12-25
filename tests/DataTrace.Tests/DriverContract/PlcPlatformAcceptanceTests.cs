using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Drivers.IoTClient;
using DataTrace.Plc.Queue;
using Xunit;

namespace DataTrace.Tests.DriverContract;

/// <summary>P1-2 验收测试：全品牌能力矩阵、单台 PLC 异常/卡顿隔离、读写耗时与失败原因遥测。</summary>
public class PlcPlatformAcceptanceTests
{
    [Fact]
    public void Every_plc_brand_has_max_read_length_and_compatibility_matrix_entry()
    {
        var brands = Enum.GetValues<PlcBrand>();
        var matrixByBrand = PlcDriverCompatibilityMatrix.All.ToDictionary(x => x.Brand);

        foreach (var brand in brands)
        {
            var cap = PlcCapabilities.For(brand);
            Assert.True(cap.MaxWordsPerRead > 0, $"{brand} 缺少 MaxWordsPerRead");
            Assert.True(cap.MaxWordsPerWrite > 0, $"{brand} 缺少 MaxWordsPerWrite");
            Assert.True(cap.MaxBatchLength > 0, $"{brand} 缺少 MaxBatchLength");
            Assert.NotEqual(PlcCapability.None, cap.Supported);

            Assert.True(matrixByBrand.TryGetValue(brand, out var entry), $"{brand} 未登记在 PlcDriverCompatibilityMatrix");
            Assert.False(string.IsNullOrWhiteSpace(entry!.AddressSyntax));
            Assert.NotEmpty(entry.SupportedDataTypes);
        }
    }

    [Fact]
    public async Task Connection_failure_on_one_plc_does_not_affect_other_plcs()
    {
        await using var healthyServer = new FakeModbusTcpServer();
        healthyServer.SetHolding(0, [0x55AA]);

        var healthyDriver = new IoTClientPlcDriver(new PlcConnection
        {
            Id = 1,
            Name = "healthy-plc",
            Brand = PlcBrand.ModbusTcp,
            Host = "127.0.0.1",
            Port = healthyServer.Port,
            TimeoutMs = 500
        });
        var brokenDriver = new IoTClientPlcDriver(new PlcConnection
        {
            Id = 2,
            Name = "broken-plc",
            Brand = PlcBrand.ModbusTcp,
            Host = "127.0.0.1",
            Port = FakeModbusTcpServer.GetClosedPort(),
            TimeoutMs = 200
        });

        await using var healthyQueue = new PlcRequestQueue(healthyDriver, ownsDriver: true);
        await using var brokenQueue = new PlcRequestQueue(brokenDriver, new PlcQueueOptions
        {
            DefaultTimeout = TimeSpan.FromMilliseconds(300),
            ReconnectDelay = TimeSpan.Zero
        }, ownsDriver: true);

        Assert.True(AddressParsers.For(PlcBrand.ModbusTcp).TryParse("40001", out var addr));

        // 故障 PLC 连续失败触发熔断
        await Assert.ThrowsAnyAsync<Exception>(() => brokenQueue.ReadWordsAsync(addr, 1));
        Assert.Equal(PlcCircuitState.Open, brokenQueue.Breaker.State);

        // 健康 PLC 熔断器保持 Closed 且读写完全不受影响
        Assert.Equal(PlcCircuitState.Closed, healthyQueue.Breaker.State);
        var words = await healthyQueue.ReadWordsAsync(addr, 1);
        Assert.Equal((ushort)0x55AA, words[0]);
        Assert.Equal(PlcCircuitState.Closed, healthyQueue.Breaker.State);
    }

    [Fact]
    public async Task Stalled_plc_does_not_block_other_plcs_on_the_line()
    {
        await using var slowServer = new FakeModbusTcpServer { ResponseDelay = TimeSpan.FromMilliseconds(1500) };
        await using var fastServer = new FakeModbusTcpServer();
        fastServer.SetHolding(0, [0x1234]);

        var slowDriver = new IoTClientPlcDriver(new PlcConnection
        {
            Id = 10,
            Name = "slow-plc",
            Brand = PlcBrand.ModbusTcp,
            Host = "127.0.0.1",
            Port = slowServer.Port,
            TimeoutMs = 2500
        });
        var fastDriver = new IoTClientPlcDriver(new PlcConnection
        {
            Id = 11,
            Name = "fast-plc",
            Brand = PlcBrand.ModbusTcp,
            Host = "127.0.0.1",
            Port = fastServer.Port,
            TimeoutMs = 500
        });

        await using var slowQueue = new PlcRequestQueue(slowDriver, new PlcQueueOptions
        {
            DefaultTimeout = TimeSpan.FromMilliseconds(2500)
        }, ownsDriver: true);
        await using var fastQueue = new PlcRequestQueue(fastDriver, ownsDriver: true);

        Assert.True(AddressParsers.For(PlcBrand.ModbusTcp).TryParse("40001", out var addr));
        await slowDriver.ConnectAsync();
        await fastDriver.ConnectAsync();

        var slowTask = slowQueue.ReadWordsAsync(addr, 1);

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
        {
            var words = await fastQueue.ReadWordsAsync(addr, 1);
            Assert.Equal((ushort)0x1234, words[0]);
        }
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"快 PLC 不应被慢 PLC 阻塞，实际耗时 {sw.ElapsedMilliseconds} ms");
        Assert.False(slowTask.IsCompleted);
        await slowTask;
    }

    [Fact]
    public async Task Read_write_latency_and_failure_reason_are_recorded_for_diagnostics()
    {
        await using var server = new FakeModbusTcpServer();
        var driver = new IoTClientPlcDriver(new PlcConnection
        {
            Id = 20,
            Name = "diag-plc",
            Brand = PlcBrand.ModbusTcp,
            Host = "127.0.0.1",
            Port = server.Port,
            TimeoutMs = 500
        });
        await using var queue = new PlcRequestQueue(driver, ownsDriver: true);
        Assert.True(AddressParsers.For(PlcBrand.ModbusTcp).TryParse("40001", out var addr));

        await queue.WriteWordsAsync(addr, [0x0042]);
        var read = await queue.ReadWordsAsync(addr, 1);
        Assert.Equal((ushort)0x0042, read[0]);

        server.ForcedExceptionCode = 0x02;
        await Assert.ThrowsAsync<PlcDriverException>(() => queue.ReadWordsAsync(addr, 1));

        var stats = queue.Telemetry.Stats();
        Assert.Equal(3, stats.Total);
        Assert.Equal(1, stats.Failures);
        Assert.True(stats.AvgIoMs >= 0);

        var recent = queue.Telemetry.Recent();
        Assert.Contains(recent, r => !r.Ok && !string.IsNullOrWhiteSpace(r.Error));
        Assert.Contains(recent, r => r.Ok && r.IoMs >= 0);
        Assert.True(driver.LastReadElapsedMs >= 0);
        Assert.True(driver.LastWriteElapsedMs >= 0);
    }
}
