using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Plc;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Tests;

public sealed class CollectionSchedulingDiagnosticsTests
{
    [Fact]
    public async Task Slow_plc_does_not_pollute_healthy_plc_scan_latency_missed_or_skip_reasons()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var fastPlc = new PlcConnection
        {
            Name = "健康 PLC",
            Brand = PlcBrand.Simulator,
            Enabled = true,
            Host = "127.0.0.1",
            Port = 5002,
            TimeoutMs = 1000
        };
        await harness.ConfigRepository.SavePlcConnectionAsync(fastPlc);

        using (var scope = harness.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
            var settings = await db.SystemSettings.FirstAsync();
            settings.ScanIntervalMs = 50;
            settings.CollectEnabled = true;
            for (var i = 0; i < 5; i++)
            {
                db.Stations.Add(new Station
                {
                    PlcConnectionId = fastPlc.Id,
                    Code = $"H{i + 1:00}",
                    Name = $"健康工站{i + 1}",
                    Sequence = 100 + i,
                    Enabled = true,
                    TriggerAddress = $"D{3000 + i * 10}",
                    TriggerValue = 1,
                    PalletCodeAddress = $"D{3100 + i * 10}",
                    PalletCodeLength = 16,
                    PalletCodeDataType = PlcDataType.String
                });
            }

            await db.SaveChangesAsync();
        }

        await harness.ConfigRepository.BumpVersionAsync();

        var drivers = new TwoPlcDrivers(harness.Plc.Id, fastPlc.Id, slowDelayMs: 80);
        var sharedIsolation = new StationIsolationGovernor();
        var sharedScheduler = new CollectionScheduler();
        var service = new CollectionHostedService(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            drivers,
            harness.Pipeline,
            harness.Provider.GetRequiredService<IPendingWriteBackStore>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            harness.StatusHub,
            harness.Provider.GetRequiredService<ICollectorDiagnostics>(),
            harness.Provider.GetRequiredService<ILogger<CollectionHostedService>>(),
            stationIsolation: sharedIsolation,
            scheduler: sharedScheduler);

        Assert.Same(sharedIsolation, service.StationIsolation);
        Assert.Same(sharedScheduler, service.Scheduler);

        using var cts = new CancellationTokenSource();
        await ((IHostedService)service).StartAsync(cts.Token);
        try
        {
            await WaitUntilAsync(() =>
            {
                var metrics = sharedScheduler.Snapshot().PlcScanMetrics;
                return metrics is not null
                       && metrics.TryGetValue(fastPlc.Id, out var fast) && fast.SampleCount >= 6
                       && metrics.TryGetValue(harness.Plc.Id, out var slow) && slow.SampleCount >= 6 && slow.MissedCount >= 3;
            }, TimeSpan.FromSeconds(20));
        }
        finally
        {
            cts.Cancel();
            await ((IHostedService)service).StopAsync(CancellationToken.None);
            service.Dispose();
        }

        var schedule = sharedScheduler.Snapshot();
        Assert.False(schedule.PolicyAppliedToExecution);
        Assert.NotNull(schedule.Shadow);
        Assert.False(schedule.Shadow!.PolicyAppliedToExecution);

        var plcMetrics = schedule.PlcScanMetrics!;
        var healthy = plcMetrics[fastPlc.Id];
        var slow = plcMetrics[harness.Plc.Id];

        Assert.Equal(0, healthy.MissedCount);
        Assert.Empty(healthy.SkipReasons);
        Assert.True(healthy.P95Ms < 200, $"健康 PLC P95 应为正常扫描耗时，实际 {healthy.P95Ms:F1}ms");
        Assert.True(healthy.P99Ms < 200, $"健康 PLC P99 应为正常扫描耗时，实际 {healthy.P99Ms:F1}ms");

        Assert.True(slow.MissedCount >= 3, $"持续超时 PLC 应累计漏采，实际 {slow.MissedCount}");
        Assert.True(slow.SkipReasons.TryGetValue("scan_error", out var scanErrors) && scanErrors >= 3,
            "持续超时 PLC 应记录 scan_error 跳过原因");
        Assert.True(slow.P95Ms >= 50, $"持续超时 PLC 的 P95 应反映超时扫描，实际 {slow.P95Ms:F1}ms");
        Assert.True(slow.P99Ms >= 50, $"持续超时 PLC 的 P99 应反映超时扫描，实际 {slow.P99Ms:F1}ms");
        Assert.True(slow.P95Ms > healthy.P95Ms, "慢 PLC 的 P95 不应低于健康 PLC");

        var diagnostics = harness.Provider.GetRequiredService<ICollectorDiagnostics>();
        Assert.NotNull(diagnostics.ScheduleShadow);
        Assert.False(diagnostics.ScheduleShadow!.PolicyAppliedToExecution);
        Assert.Contains(diagnostics.PlcScanLatencies, item => item.PlcConnectionId == fastPlc.Id && item.MissedCount == 0);
        Assert.Contains(diagnostics.PlcScanLatencies, item => item.PlcConnectionId == harness.Plc.Id && item.MissedCount > 0);
    }

    [Fact]
    public void Container_registers_one_shared_isolation_and_scheduler_instance()
    {
        var services = new ServiceCollection();
        var preRegisteredIsolation = new StationIsolationGovernor();
        services.AddSingleton(preRegisteredIsolation);
        services.AddDataTraceCollector();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(StationIsolationGovernor));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(CollectionScheduler));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(INonProductionWorkGate));

        using var provider = services.BuildServiceProvider();
        Assert.Same(preRegisteredIsolation, provider.GetRequiredService<StationIsolationGovernor>());
        Assert.Same(provider.GetRequiredService<CollectionScheduler>(), provider.GetRequiredService<CollectionScheduler>());
    }

    [Fact]
    public async Task Slow_station_throttles_non_production_work_and_shadow_scheduler_never_changes_execution()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Stations[0];
        var scheduler = new CollectionScheduler(new CollectionSchedulePolicy(
            SlowStationThresholdMs: 100,
            LongTaskThresholdMs: 100));
        scheduler.Register(station.Id, harness.Plc.Id, intervalMs: 100, priority: 10, stationCode: station.Code);
        scheduler.Register(station.Id + 1000, harness.Plc.Id, intervalMs: 100, priority: 0, stationCode: "NORMAL");
        scheduler.RecordCompletion(station.Id, latencyMs: 250);

        Assert.True(scheduler.IsPlcDegraded(harness.Plc.Id, out var degradeReason));
        Assert.Contains("慢工站", degradeReason);

        var sharedIsolation = new StationIsolationGovernor();
        var service = new CollectionHostedService(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            new TwoPlcDrivers(harness.Plc.Id, harness.Plc.Id, slowDelayMs: 0),
            harness.Pipeline,
            harness.Provider.GetRequiredService<IPendingWriteBackStore>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            harness.StatusHub,
            harness.Provider.GetRequiredService<ICollectorDiagnostics>(),
            harness.Provider.GetRequiredService<ILogger<CollectionHostedService>>(),
            stationIsolation: sharedIsolation,
            scheduler: scheduler);

        Assert.True(service.IsThrottled(harness.Plc.Id, NonProductionWorkKind.TrialRead, out var trialReason));
        Assert.Contains("慢工站", trialReason);
        Assert.True(service.IsThrottled(harness.Plc.Id, NonProductionWorkKind.ChartRefresh, out _));

        var plan = scheduler.PlanRound(DateTime.UtcNow);
        Assert.Equal(2, plan.Turns.Count);
        var actualAt = DateTime.UtcNow.AddSeconds(2);
        var shadow = scheduler.RecordShadowRound(
            plan,
            [
                new CollectionActualTurn(station.Id + 1000, harness.Plc.Id, actualAt),
                new CollectionActualTurn(station.Id, harness.Plc.Id, actualAt.AddMilliseconds(10))
            ],
            new Dictionary<string, int> { ["busy"] = 1 },
            queueAgeMs: 35,
            tailLatencyMs: 250);

        Assert.False(shadow.PolicyAppliedToExecution);
        Assert.Equal(1, shadow.ComparedRounds);
        Assert.Equal(1, shadow.CumulativeOrderMismatchCount);
        Assert.Equal(35, shadow.QueueAgeMs);
        Assert.Equal(250, shadow.TailLatencyMs);
        Assert.Equal(1, shadow.ActualSkipReasons["busy"]);
        Assert.False(scheduler.Snapshot().PolicyAppliedToExecution);
    }

    [Fact]
    public void Backlog_state_has_explicit_label_and_does_not_overwrite_fault_evidence()
    {
        Assert.Equal("积压", DataTrace.Globalization.DisplayLabels.StationRuntimeStateText(StationRuntimeState.Backlog));
        Assert.NotEqual(StationRuntimeState.Backlog, StationRuntimeState.Fault);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("等待采集调度验收条件超时");
            }

            await Task.Delay(20);
        }
    }

    private sealed class TwoPlcDrivers(int slowPlcId, int fastPlcId, int slowDelayMs) : IPlcDriverFactory
    {
        public IPlcDriver Create(PlcConnection connection)
            => new Driver(connection.Id == slowPlcId, connection.Id == fastPlcId, slowDelayMs);

        private sealed class Driver(bool slow, bool fast, int slowDelayMs) : IPlcDriver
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

            public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
            {
                if (slow)
                {
                    if (slowDelayMs > 0)
                    {
                        await Task.Delay(slowDelayMs, cancellationToken).ConfigureAwait(false);
                    }

                    // 连接保持“已连接”，模拟设备持续读超时而非断线：扫描必须每轮付出超时代价并记漏采。
                    throw new TimeoutException("模拟 PLC 持续读超时");
                }

                _ = fast;
                return new ushort[wordCount];
            }

            public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
                => Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                IsConnected = false;
                return ValueTask.CompletedTask;
            }
        }
    }
}
