using System.Diagnostics;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Simulator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// Q11：一台 PLC 读延迟或卡住时，其他 PLC 的扫描、心跳和握手采集不被串行拖慢。
/// </summary>
public sealed class CollectionScanIsolationTests
{
    private readonly ITestOutputHelper _output;

    public CollectionScanIsolationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Delayed_plc_does_not_slow_other_plc_scans_heartbeats_or_handshake()
    {
        var measurement = await MeasureAsync(delayMs: 400, repeats: 5, windowMs: 2000);
        _output.WriteLine(measurement.Report);
        Assert.True(measurement.HealthyP95Ms < 200, measurement.Report);
        Assert.True(measurement.HealthySamples >= 8, measurement.Report);
        Assert.True(measurement.HealthyHeartbeats >= 1, measurement.Report);
        Assert.True(measurement.HealthyCollected, measurement.Report);
        Assert.True(measurement.SlowP95Ms >= 300, measurement.Report);
    }

    [Fact]
    public async Task Hung_plc_read_does_not_block_other_plc_scans()
    {
        var measurement = await MeasureAsync(delayMs: 1500, repeats: 3, windowMs: 2000);
        _output.WriteLine(measurement.Report);
        Assert.True(measurement.HealthyP95Ms < 200, measurement.Report);
        Assert.True(measurement.HealthySamples >= 6, measurement.Report);
        Assert.True(measurement.SlowP95Ms >= 1000, measurement.Report);
        Assert.True(measurement.HealthyHeartbeats >= 1, measurement.Report);
        Assert.True(measurement.HealthyCollected, measurement.Report);
    }

    private static async Task<IsolationMeasurement> MeasureAsync(int delayMs, int repeats, int windowMs)
    {
        var healthyP95 = new List<double>();
        var slowP95 = new List<double>();
        var healthySamples = new List<int>();
        var healthyHeartbeats = new List<int>();
        var collected = 0;

        for (var i = 0; i < repeats; i++)
        {
            var run = await RunOnceAsync(delayMs, windowMs);
            healthyP95.Add(run.HealthyP95Ms);
            slowP95.Add(run.SlowP95Ms);
            healthySamples.Add(run.HealthySamples);
            healthyHeartbeats.Add(run.HealthyHeartbeats);
            if (run.HealthyCollected)
            {
                collected++;
            }
        }

        static double Median(List<double> values)
        {
            var sorted = values.OrderBy(x => x).ToList();
            return sorted[sorted.Count / 2];
        }

        var healthySampleMedian = healthySamples.OrderBy(x => x).ElementAt(healthySamples.Count / 2);
        var heartbeatMedian = healthyHeartbeats.OrderBy(x => x).ElementAt(healthyHeartbeats.Count / 2);
        var report =
            $"plc=3 inject=delay delayMs={delayMs} repeats={repeats} windowMs={windowMs} scanIntervalMs=50 " +
            $"healthyP95Ms median={Median(healthyP95):F1} min={healthyP95.Min():F1} max={healthyP95.Max():F1} " +
            $"slowP95Ms median={Median(slowP95):F1} min={slowP95.Min():F1} max={slowP95.Max():F1} " +
            $"healthySamples median={healthySampleMedian} healthyHeartbeats median={heartbeatMedian} " +
            $"healthyCollected={collected}/{repeats}";

        return new IsolationMeasurement(
            Median(healthyP95),
            Median(slowP95),
            healthySampleMedian,
            heartbeatMedian,
            collected == repeats,
            report);
    }

    private static async Task<IsolationRun> RunOnceAsync(int delayMs, int windowMs)
    {
        await using var harness = await CollectHarness.CreateAsync();
        using (var scope = harness.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
            var settings = await db.SystemSettings.FirstAsync();
            settings.ScanIntervalMs = 50;
            settings.CollectEnabled = true;
            await db.SaveChangesAsync();
        }

        var slowPlc = harness.Plc;
        var healthyPlc = await AddPlcAsync(harness, "健康 PLC", 6101, heartbeat: true);
        var thirdPlc = await AddPlcAsync(harness, "第三 PLC", 6102, heartbeat: false);
        await AddStationAsync(harness, healthyPlc, "HB01", "D3000", "D3010", "D3100");
        await AddStationAsync(harness, thirdPlc, "HC01", "D3300", "D3310", "D3400");
        await harness.ConfigRepository.BumpVersionAsync();
        var snapshot = await harness.ConfigRepository.GetSnapshotAsync();

        var drivers = new IsolationDrivers(slowPlc.Id, delayMs);
        var healthyStation = snapshot.Stations.Single(s => s.Code == "HB01");
        var healthyDriver = drivers.Get(healthyPlc.Id);
        await healthyDriver.ConnectAsync();

        var scheduler = new CollectionScheduler();
        var service = new CollectionHostedService(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            drivers,
            harness.Pipeline,
            harness.Provider.GetRequiredService<IPendingWriteBackStore>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            harness.StatusHub,
            harness.Provider.GetRequiredService<ICollectorDiagnostics>(),
            harness.Provider.GetRequiredService<ILogger<CollectionHostedService>>(),
            scheduler: scheduler);

        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            var started = Stopwatch.StartNew();
            await WaitUntilAsync(() =>
            {
                var metrics = scheduler.Snapshot().PlcScanMetrics;
                return metrics is not null
                       && metrics.TryGetValue(healthyPlc.Id, out var healthy) && healthy.SampleCount >= 4
                       && metrics.TryGetValue(slowPlc.Id, out var slow) && slow.SampleCount >= 1;
            }, TimeSpan.FromSeconds(20));

            // 启动时若触发已有效会被启动门闩拦住；先扫到非触发，再装载本轮握手数据。
            SimulatorScenario.LoadStationCycle(
                healthyDriver,
                healthyPlc,
                healthyStation,
                "P-ISO",
                new SimulatedCycleOptions { Random = new Random(7) });

            var remain = windowMs - (int)started.ElapsedMilliseconds;
            if (remain > 0)
            {
                await Task.Delay(remain);
            }

            await WaitUntilAsync(() =>
                harness.StatusHub.Stations.Any(s => s.StationId == healthyStation.Id && s.LastResultCode is not null),
                TimeSpan.FromSeconds(8));

            var scanMetrics = scheduler.Snapshot().PlcScanMetrics!;
            var healthyMetrics = scanMetrics[healthyPlc.Id];
            var slowMetrics = scanMetrics[slowPlc.Id];
            var healthyCollected = harness.StatusHub.Stations.Any(s =>
                s.StationId == healthyStation.Id && s.LastResultCode is not null);
            return new IsolationRun(
                healthyMetrics.P95Ms,
                slowMetrics.P95Ms,
                healthyMetrics.SampleCount,
                drivers.HealthyHeartbeatWrites,
                healthyCollected);
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }

    private static async Task<PlcConnection> AddPlcAsync(CollectHarness harness, string name, int port, bool heartbeat)
    {
        var plc = new PlcConnection
        {
            Name = name,
            Brand = PlcBrand.Simulator,
            Enabled = true,
            Host = "127.0.0.1",
            Port = port,
            TimeoutMs = 3000,
            FloatWordOrder = FloatWordOrder.CDAB,
            Heartbeat = heartbeat
                ? new HeartbeatSettings { Address = "D20", IntervalMs = 200, Mode = HeartbeatMode.Increment, Enabled = true }
                : new HeartbeatSettings { Enabled = false }
        };
        await harness.ConfigRepository.SavePlcConnectionAsync(plc);
        return (await harness.ConfigRepository.GetSnapshotAsync()).PlcConnections.Single(x => x.Name == name);
    }

    private static async Task AddStationAsync(
        CollectHarness harness,
        PlcConnection plc,
        string code,
        string trigger,
        string pallet,
        string pressure)
    {
        using var scope = harness.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        db.Stations.Add(new Station
        {
            PlcConnectionId = plc.Id,
            Code = code,
            Name = code,
            Sequence = 200 + plc.Id,
            Enabled = true,
            IsFirstStation = true,
            IsLastStation = true,
            TriggerAddress = trigger,
            TriggerValue = 1,
            PalletCodeAddress = pallet,
            PalletCodeLength = 16,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
            Tags =
            [
                new TagDefinition
                {
                    Name = "压力",
                    Address = pressure,
                    DataType = PlcDataType.Float,
                    LowerLimit = 5,
                    UpperLimit = 20,
                    PositionIndex = 1,
                    Enabled = true
                }
            ]
        });
        await db.SaveChangesAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("等待采集隔离测量条件超时");
            }

            await Task.Delay(20);
        }
    }

    private sealed record IsolationRun(
        double HealthyP95Ms,
        double SlowP95Ms,
        int HealthySamples,
        int HealthyHeartbeats,
        bool HealthyCollected);

    private sealed record IsolationMeasurement(
        double HealthyP95Ms,
        double SlowP95Ms,
        int HealthySamples,
        int HealthyHeartbeats,
        bool HealthyCollected,
        string Report);

    private sealed class IsolationDrivers : IPlcDriverFactory
    {
        private readonly int _slowPlcId;
        private readonly int _delayMs;
        private readonly Dictionary<int, CountingDriver> _drivers = [];

        public IsolationDrivers(int slowPlcId, int delayMs)
        {
            _slowPlcId = slowPlcId;
            _delayMs = delayMs;
        }

        public int HealthyHeartbeatWrites => _drivers.Values.Sum(x => x.HeartbeatWrites);

        public InMemoryPlcDriver Get(int plcId) => Ensure(plcId).Inner;

        public IPlcDriver Create(PlcConnection connection) => Ensure(connection.Id);

        private CountingDriver Ensure(int plcId)
        {
            if (_drivers.TryGetValue(plcId, out var existing))
            {
                return existing;
            }

            var inner = new InMemoryPlcDriver();
            if (plcId == _slowPlcId)
            {
                inner.SetLatency(TimeSpan.FromMilliseconds(_delayMs));
            }

            var created = new CountingDriver(inner);
            _drivers[plcId] = created;
            return created;
        }
    }

    private sealed class CountingDriver(InMemoryPlcDriver inner) : IPlcDriver
    {
        public InMemoryPlcDriver Inner => inner;
        public int HeartbeatWrites;

        public PlcBrand Brand => inner.Brand;
        public PlcCapabilities Capabilities => inner.Capabilities;
        public bool IsConnected => inner.IsConnected;
        public bool TryParseAddress(string text, out DataTrace.Plc.Addresses.PlcAddress address)
            => inner.TryParseAddress(text, out address);
        public Task ConnectAsync(CancellationToken cancellationToken = default) => inner.ConnectAsync(cancellationToken);
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => inner.DisconnectAsync(cancellationToken);
        public Task<ushort[]> ReadWordsAsync(DataTrace.Plc.Addresses.PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
            => inner.ReadWordsAsync(start, wordCount, cancellationToken);

        public async Task WriteWordsAsync(DataTrace.Plc.Addresses.PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        {
            await inner.WriteWordsAsync(start, words, cancellationToken);
            if (string.Equals(start.Original, "D20", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref HeartbeatWrites);
            }
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
