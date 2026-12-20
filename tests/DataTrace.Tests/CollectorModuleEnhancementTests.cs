using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataTrace.Tests;

public class StationIsolationEnhancementTests
{
    [Fact]
    public async Task Station_timeout_and_circuit_breaker_are_isolated_per_station()
    {
        long now = 0;
        var policy = new StationIsolationPolicy(
            Timeout: TimeSpan.FromMilliseconds(40),
            CircuitFailureThreshold: 2,
            CircuitCooldown: TimeSpan.FromSeconds(10),
            QueueCapacity: 8);
        var governor = new StationIsolationGovernor(policy, () => new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc).AddMilliseconds(now));

        // 工站 1 卡死超时
        await Assert.ThrowsAsync<TimeoutException>(() => governor.RunAsync<int>(1, async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return 1;
        }, CancellationToken.None));

        var snap1 = governor.Snapshot(1);
        Assert.Equal(1, snap1.TimeoutCount);
        Assert.Equal(1, snap1.FailureStreak);
        Assert.Contains("超时", snap1.LastFailureReason);
        Assert.Equal(StationCircuitState.Closed, snap1.CircuitState);

        // 工站 2 在同一时刻正常完成，不受工站 1 拖累
        var value = await governor.RunAsync(2, _ => Task.FromResult(42), CancellationToken.None);
        Assert.Equal(42, value);
        var snap2 = governor.Snapshot(2);
        Assert.NotNull(snap2.LastSuccessAtUtc);
        Assert.Equal(0, snap2.FailureStreak);
        Assert.Equal(StationCircuitState.Closed, snap2.CircuitState);

        // 工站 1 再次失败达到阈值 → 熔断打开，直接拒绝
        await Assert.ThrowsAsync<TimeoutException>(() => governor.RunAsync<int>(1, async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return 1;
        }, CancellationToken.None));
        Assert.Equal(StationCircuitState.Open, governor.Snapshot(1).CircuitState);
        Assert.False(governor.TryAcquire(1, CancellationToken.None, out _, out var reason));
        Assert.Contains("熔断", reason);

        // 冷却后进入半开，成功一次恢复关闭
        now += 10_000;
        Assert.Equal(StationCircuitState.HalfOpen, governor.Snapshot(1).CircuitState);
        Assert.Equal(7, await governor.RunAsync(1, _ => Task.FromResult(7), CancellationToken.None));
        Assert.Equal(StationCircuitState.Closed, governor.Snapshot(1).CircuitState);
        Assert.Equal(0, governor.Snapshot(1).FailureStreak);
    }

    [Fact]
    public async Task Station_concurrency_queue_capacity_and_retry_are_enforced()
    {
        var governor = new StationIsolationGovernor(new StationIsolationPolicy(MaxConcurrency: 1, QueueCapacity: 1));
        Assert.True(governor.TryAcquire(5, CancellationToken.None, out var first, out _));
        Assert.False(governor.TryAcquire(5, CancellationToken.None, out _, out var reason));
        Assert.Contains("并发", reason);
        first.Complete(true);
        first.Dispose();

        Assert.True(governor.TryAcquire(5, CancellationToken.None, out var second, out _));
        second.Complete(true);
        second.Dispose();

        var retryGovernor = new StationIsolationGovernor(new StationIsolationPolicy(MaxRetries: 2, RetryDelay: TimeSpan.FromMilliseconds(1)));
        var attempts = 0;
        var result = await retryGovernor.RunAsync(9, _ =>
        {
            attempts++;
            if (attempts < 3)
            {
                throw new InvalidOperationException("transient");
            }

            return Task.FromResult("ok");
        }, CancellationToken.None);
        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
        Assert.Equal(2, retryGovernor.Snapshot(9).RetryCount);
    }

    [Fact]
    public void Station_governor_tracks_last_success_and_failure_reason()
    {
        var governor = new StationIsolationGovernor(new StationIsolationPolicy(CircuitFailureThreshold: 10));
        Assert.True(governor.TryAcquire(3, CancellationToken.None, out var lease, out _));
        lease.Complete(false, "PLC 读取失败");
        lease.Dispose();
        var failed = governor.Snapshot(3);
        Assert.Equal("PLC 读取失败", failed.LastFailureReason);
        Assert.NotNull(failed.LastFailureAtUtc);
        Assert.Null(failed.LastSuccessAtUtc);

        Assert.True(governor.TryAcquire(3, CancellationToken.None, out var ok, out _));
        ok.Complete(true);
        ok.Dispose();
        var recovered = governor.Snapshot(3);
        Assert.NotNull(recovered.LastSuccessAtUtc);
        Assert.Equal(0, recovered.FailureStreak);
    }
}

public class CollectionBoundaryEnhancementTests
{
    [Fact]
    public async Task Stage_trace_records_timestamps_summaries_retryable_and_compensatable()
    {
        var runner = new CollectStageRunner(NullLogger.Instance);
        var trace = new CollectExecutionTrace("ST010");
        var result = await runner.RunAsync(CollectStage.PlcRead, _ => Task.FromResult("read-ok"), CancellationToken.None, trace, "ST010");
        Assert.Equal("read-ok", result);
        var entry = Assert.Single(trace.Entries);
        Assert.True(entry.StartedAtUtc <= entry.EndedAtUtc);
        Assert.Contains("plc_read", entry.InputSummary);
        Assert.Contains("ST010", entry.InputSummary);
        Assert.Equal("read-ok", entry.OutputSummary);
        Assert.True(entry.Retryable);
        Assert.False(entry.Compensatable);

        var failedTrace = new CollectExecutionTrace("ST010");
        await Assert.ThrowsAsync<CollectStageFailedException>(() =>
            runner.RunAsync<int>(CollectStage.RuntimeDbWrite, _ => throw new InvalidOperationException("db down"),
                CancellationToken.None, failedTrace, "ST010"));
        var failed = Assert.Single(failedTrace.Entries);
        Assert.False(failed.Retryable);
        Assert.True(failed.Compensatable);
        Assert.Contains("db down", failed.Error);
    }

    [Fact]
    public void Idempotency_boundary_catalog_covers_all_stages_and_audits_trace()
    {
        Assert.Empty(CollectionBoundaryCatalog.Validate());
        Assert.Equal(11, CollectionBoundaryCatalog.All.Count);
        Assert.Empty(CollectionStrategyResolver.ValidateAll());

        var trace = new CollectExecutionTrace("ST010");
        foreach (var policy in CollectStageCatalog.All)
        {
            var runner = new CollectStageRunner(NullLogger.Instance);
            if (policy.Stage is CollectStage.EventIdentityLock or CollectStage.FileSourceRead
                or CollectStage.MesIntentBuild or CollectStage.PlcWriteBack or CollectStage.SessionIndexWrite
                or CollectStage.RealtimePublish)
            {
                runner.Skip(policy.Stage, trace, "ST010", "未启用");
            }
            else if (policy.Stage == CollectStage.RuntimeDbWrite)
            {
                runner.Skip(policy.Stage, trace, "ST010", "跳过演示");
            }
            else
            {
                var t = runner.RunAsync(policy.Stage, _ => Task.FromResult(policy.Key), CancellationToken.None, trace, "ST010");
                Assert.True(t.IsCompletedSuccessfully);
            }
        }

        var audit = CollectionBoundaryAuditor.Build(trace);
        Assert.Empty(audit.MissingBoundaries);
        Assert.Equal(13, audit.Records.Count);
        Assert.All(audit.Records, r => Assert.True(r.EndedAtUtc >= r.StartedAtUtc));
    }
}

public class CollectionSchedulingEnhancementTests
{
    [Fact]
    public void Scheduler_balances_plcs_priorities_drift_backlog_and_degrade()
    {
        var t0 = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);
        var scheduler = new CollectionScheduler(new CollectionSchedulePolicy(
            MaxPlcBacklog: 5,
            SlowStationThresholdMs: 1000,
            SlowStationDegradeFactor: 2,
            SlowStationSampleWindow: 2));
        scheduler.Register(1, plcConnectionId: 10, intervalMs: 1000, priority: 1, stationCode: "ST010", now: t0);
        scheduler.Register(2, plcConnectionId: 20, intervalMs: 1000, priority: 0, stationCode: "ST020", now: t0);

        var first = scheduler.PlanRound(t0);
        Assert.Equal(2, first.Turns.Count);
        Assert.Equal(1, first.Turns[0].StationId);
        Assert.Equal(2, first.Turns[1].StationId);

        var second = scheduler.PlanRound(t0.AddSeconds(1));
        Assert.Equal(2, second.Turns.Count);
        Assert.Equal(2, second.Turns[0].StationId);
        Assert.Equal(1, second.Turns[1].StationId);

        var backlog = scheduler.PlanRound(t0.AddSeconds(2), new Dictionary<int, int> { [10] = 9 });
        Assert.Equal(1, backlog.SkippedByBacklog);
        Assert.DoesNotContain(backlog.Turns, x => x.PlcConnectionId == 10);

        var drift = scheduler.PlanRound(t0.AddSeconds(30));
        Assert.Equal(2, drift.SkippedByDrift);
        Assert.Empty(drift.Turns);

        // 慢工站降级：连续两次超过阈值后进入降级名单
        scheduler.RecordCompletion(1, 1500);
        scheduler.RecordCompletion(1, 2500);
        scheduler.RecordCompletion(2, 100, timedOut: true);
        var metrics = scheduler.Snapshot();
        Assert.Contains(1, metrics.DegradedStations);
        Assert.Equal(1, metrics.TimeoutCount);
        Assert.Equal(3, metrics.ActualCount);
        Assert.True(metrics.AverageLatencyMs > 0);
        Assert.True(metrics.P95LatencyMs >= metrics.AverageLatencyMs / 2);
        Assert.True(metrics.P99LatencyMs >= metrics.P95LatencyMs);
        Assert.Equal(4000, metrics.PlcOccupancyMs[10]);
        Assert.Equal(100, metrics.PlcOccupancyMs[20]);
        Assert.Equal(2, metrics.LongTaskExecutions);
    }
}

public class CollectorFaultInjectionEnhancementTests
{
    [Fact]
    public async Task Simulator_supports_new_plc_fault_scenarios()
    {
        // 连接超时
        var connectFaults = new SimulatorFaultProfile { ConnectTimeout = TimeSpan.FromMilliseconds(10) };
        await using (var slow = new InMemoryPlcDriver(null, null, connectFaults))
        {
            var error = await Assert.ThrowsAsync<PlcDriverException>(() => slow.ConnectAsync());
            Assert.Contains("连接超时", error.Message);
        }

        // 单点读取失败 & 读取乱码 & 地址不存在
        var faults = new SimulatorFaultProfile { SinglePointFailureAddress = "D110" };
        await using var driver = new InMemoryPlcDriver(null, null, faults);
        await driver.ConnectAsync();
        driver.SetWord("D110", 1);
        driver.SetWord("D200", 2);
        driver.TryParseAddress("D110", out var badPoint);
        driver.TryParseAddress("D200", out var goodPoint);
        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(badPoint, 1));
        Assert.Equal((ushort)2, (await driver.ReadWordsAsync(goodPoint, 1))[0]);

        faults.SinglePointFailureAddress = null;
        faults.InvalidDataMode = SimulatorInvalidDataMode.Garbage;
        var garbage = await driver.ReadWordsAsync(goodPoint, 1);
        Assert.NotEqual((ushort)2, garbage[0]);

        faults.InvalidDataMode = SimulatorInvalidDataMode.None;
        faults.FailUnknownAddress = true;
        driver.TryParseAddress("D999", out var unknown);
        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(unknown, 1));
        Assert.Equal((ushort)2, (await driver.ReadWordsAsync(goodPoint, 1))[0]);

        // 写入成功但读回失败
        faults.FailUnknownAddress = false;
        faults.WriteSucceedsButReadBackFails = true;
        await driver.WriteWordsAsync(goodPoint, [(ushort)9]);
        Assert.Equal((ushort)2, (await driver.ReadWordsAsync(goodPoint, 1))[0]);
    }

    [Fact]
    public async Task Collector_fault_scenarios_cover_storage_file_and_mes_boundaries()
    {
        Assert.Equal(11, FaultInjectionScenarios.All.Count);
        Assert.All(FaultInjectionScenarios.All, s =>
        {
            var profile = FaultInjectionScenarios.Create(s.Kind);
            Assert.False(profile.IsClean);
        });

        var locked = new CollectorFaultInjector(FaultInjectionScenarios.Create(CollectorFaultKind.SqliteLocked));
        var lockedError = Assert.Throws<CollectorFaultException>(() => locked.ThrowIfPersistenceBlocked());
        Assert.Equal(CollectorFaultKind.SqliteLocked, lockedError.Kind);

        var diskFull = new CollectorFaultInjector(FaultInjectionScenarios.Create(CollectorFaultKind.DiskFull));
        Assert.Throws<CollectorFaultException>(() => diskFull.ThrowIfPersistenceBlocked());

        var corrupt = new CollectorFaultInjector(FaultInjectionScenarios.Create(CollectorFaultKind.CurveFileCorrupt));
        var original = CurveBinaryCodec_Encode([1f, 2f, 3f]);
        var damaged = corrupt.ProcessCurveFile(original);
        Assert.NotEqual(original, damaged);
        Assert.True(damaged.Length < original.Length);

        var mes = new CollectorFaultInjector(FaultInjectionScenarios.Create(CollectorFaultKind.MesResponseTimeout));
        using var handler = mes.CreateMesHandler(new NoopHandler());
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<TaskCanceledException>(() => client.GetAsync("http://mes/outbox"));
    }

    [Fact]
    public void Strategy_templates_resolve_by_device_type_and_station_config()
    {
        Assert.Equal(6, CollectionStrategyResolver.All.Count);
        Assert.Equal(CollectionStrategyKind.FileSource, CollectionStrategyResolver.ForDeviceType("视觉检测")!.Kind);
        Assert.Equal(CollectionStrategyKind.Triggered, CollectionStrategyResolver.ForDeviceType("压装机")!.Kind);
        Assert.Equal(CollectionStrategyKind.Cyclic, CollectionStrategyResolver.ForDeviceType("未知")!.Kind);

        var station = new Station { Id = 1, Code = "ST010", TriggerAddress = "D100", EventIdAddress = "D101" };
        Assert.Equal(CollectionStrategyKind.EventId, CollectionStrategyResolver.Resolve(station).Kind);
        Assert.Equal(CollectionStrategyKind.MultiPlcLinked, CollectionStrategyResolver.Resolve(station, linkedPlcCount: 2).Kind);

        station.EventIdAddress = "";
        station.Tags =
        [
            new TagDefinition { Id = 1, Name = "结果", Address = "result", Source = TagDataSource.JsonFile, Enabled = true }
        ];
        var fileTemplate = CollectionStrategyResolver.Resolve(station);
        Assert.Equal(CollectionStrategyKind.FileSource, fileTemplate.Kind);
        Assert.True(fileTemplate.ToIsolationPolicy().EffectiveTimeout > TimeSpan.Zero);
        Assert.Empty(fileTemplate.Validate());
    }

    private static byte[] CurveBinaryCodec_Encode(IReadOnlyList<float> values)
    {
        using var output = new MemoryStream();
        output.Write("RAW1"u8);
        foreach (var v in values)
        {
            output.Write(BitConverter.GetBytes(v));
        }

        return output.ToArray();
    }

    private sealed class NoopHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }
}
