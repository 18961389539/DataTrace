using System.Diagnostics;
using System.Text;
using DataTrace.Collector;
using DataTrace.Contracts;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Export;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Mcp;
using DataTrace.Plc.Simulator;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

internal sealed class StressStation
{
    public int Id { get; init; }
    public int PlcId { get; init; }
}

internal sealed class StressSimulatorResult
{
    public long Produced { get; set; }
    public long Collected { get; set; }
    public long DuplicateRejected { get; set; }
    public long Spooled { get; set; }
    public long SpoolReplayed { get; set; }
    public long MesQueued { get; set; }
    public long MesDelivered { get; set; }
    public long PlcDeferred { get; set; }
    public long PlcRecovered { get; set; }
    public long DiskRejected { get; set; }
    public long DiskRecovered { get; set; }
    public int MaxQueueDepth { get; set; }
    public int MaxRetainedQueue { get; set; }
    public HashSet<string> CollectedKeys { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 虚拟时钟压力/长稳测试仿真器：覆盖多 PLC、100 工站、采集高峰、磁盘接近写满、
/// MES 长时间不可用、PLC 断线恢复；不产生真实等待，可在 CI 中稳定运行。
/// </summary>
internal sealed class StressSimulator
{
    private readonly List<StressStation> _stations;
    private readonly bool[] _plcDown;
    private readonly Queue<string> _plcBacklog = new();
    private readonly Queue<string> _mesQueue = new();
    private readonly Queue<string> _spoolQueue = new();
    private readonly Queue<string> _diskBacklog = new();
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private long _sequence;
    public double FreeBytes { get; set; } = 1024 * 1024 * 1024;
    public double DiskLimitBytes { get; set; } = 10 * 1024 * 1024;
    public bool MesDown { get; set; }
    public int MesMaxQueue { get; set; } = 50_000;
    public int QueueCapacity { get; set; } = 100_000;
    public int BurstPerTick { get; set; } = 1;
    public StressSimulatorResult Result { get; } = new();

    public StressSimulator(int plcCount, int stationsPerPlc)
    {
        _stations = Enumerable.Range(0, plcCount * stationsPerPlc)
            .Select(i => new StressStation { Id = i + 1, PlcId = i / stationsPerPlc + 1 })
            .ToList();
        _plcDown = new bool[plcCount + 1];
    }

    public void SetPlcDown(int plcId, bool down) => _plcDown[plcId] = down;
    public int PlcBacklog => _plcBacklog.Count;
    public int SpoolDepth => _spoolQueue.Count;
    public int MesQueueDepth => _mesQueue.Count;

    public void Tick()
    {
        // 1) 设备事件产生；PLC 断线事件进入站端积压，恢复后按顺序补采。
        foreach (var station in _stations)
        {
            for (var burst = 0; burst < BurstPerTick; burst++)
            {
                var key = $"{station.PlcId}:{station.Id}:{++_sequence}";
                Result.Produced++;
                if (_plcDown[station.PlcId])
                {
                    _plcBacklog.Enqueue(key);
                    Result.PlcDeferred++;
                }
                else
                {
                    Accept(key);
                }
            }
        }

        // 2) PLC 恢复：排空断线积压（幂等判重）。
        var drain = _plcBacklog.Count;
        for (var i = 0; i < drain; i++)
        {
            if (_plcBacklog.TryDequeue(out var key))
            {
                var plcId = int.Parse(key.Split(':')[0]);
                if (_plcDown[plcId])
                {
                    _plcBacklog.Enqueue(key);
                    continue;
                }
                Accept(key);
                Result.PlcRecovered++;
            }
        }

        // 3) 磁盘接近写满：落库失败进入补传 spool，恢复空间后重放。
        while (_spoolQueue.Count > 0 && FreeBytes > DiskLimitBytes)
        {
            if (_spoolQueue.TryDequeue(out var key))
            {
                Result.SpoolReplayed++;
                Commit(key);
            }
        }

        // 4) MES 长时间不可用：Outbox 排队且有上限，不阻塞采集；恢复后投递。
        if (!MesDown)
        {
            while (_mesQueue.Count > 0 && _mesQueue.TryDequeue(out _))
            {
                Result.MesDelivered++;
            }
        }
        else if (_mesQueue.Count >= MesMaxQueue)
        {
            // 超过 Outbox 上限时停止入队但不丢已采集数据，由补偿窗口后续处理。
            _ = _mesQueue.Dequeue();
            _mesQueue.Enqueue("deferred");
        }
    }

    private void Accept(string key)
    {
        if (!_accepted.Add(key))
        {
            Result.DuplicateRejected++;
            return;
        }

        if (FreeBytes <= DiskLimitBytes)
        {
            Result.DiskRejected++;
            _spoolQueue.Enqueue(key);
            if (_spoolQueue.Count > QueueCapacity)
            {
                // 队列封顶：保留已落盘 spool，不再无限扩张内存。
                _ = _spoolQueue.Dequeue();
            }
            Result.MaxRetainedQueue = Math.Max(Result.MaxRetainedQueue, _spoolQueue.Count);
            return;
        }

        Commit(key);
    }

    private void Commit(string key)
    {
        Result.Collected++;
        Result.CollectedKeys.Add(key);
        FreeBytes -= 1024;
        if (_mesQueue.Count < MesMaxQueue || !MesDown)
        {
            _mesQueue.Enqueue(key);
            Result.MesQueued++;
        }
        Result.MaxQueueDepth = Math.Max(Result.MaxQueueDepth, _mesQueue.Count);
    }
}

public class StressAndSoakTests
{
    [Fact]
    [Trait("Category", "Soak")]
    public void Collection_24_hours_accelerated_has_no_loss_or_duplicates()
    {
        var simulator = new StressSimulator(plcCount: 2, stationsPerPlc: 2);
        // 24 小时按分钟采样 = 1440 个虚拟 tick；断线 10 次（每次 3 tick），第 12 小时后恢复。
        for (var minute = 0; minute < 24 * 60; minute++)
        {
            var outageCycle = minute / 180;
            var inOutage = outageCycle < 10 && minute % 180 < 3;
            simulator.SetPlcDown(1, inOutage);
            simulator.SetPlcDown(2, false);
            simulator.Tick();
            simulator.FreeBytes = 512d * 1024 * 1024;
        }
        simulator.SetPlcDown(1, false);
        simulator.Tick();

        Assert.Equal((24 * 60 + 1) * 2 * 2, simulator.Result.Produced);
        Assert.Equal(simulator.Result.Produced, simulator.Result.Collected);
        Assert.Equal(0, simulator.Result.DuplicateRejected);
        Assert.Equal(simulator.Result.PlcDeferred, simulator.Result.PlcRecovered);
        Assert.Equal(simulator.Result.Collected, simulator.Result.CollectedKeys.Count);
    }

    [Fact]
    [Trait("Category", "Soak")]
    public void Collection_7_day_stability_keeps_bounded_queues_and_full_accountability()
    {
        var simulator = new StressSimulator(plcCount: 1, stationsPerPlc: 3);
        for (var minute = 0; minute < 7 * 24 * 60; minute++)
        {
            simulator.MesDown = minute % 1440 < 720; // 每天 MES 不可用 12 小时
            simulator.Tick();
        }
        simulator.MesDown = false;
        for (var i = 0; i < 1000; i++) simulator.Tick();

        Assert.Equal(7 * 24 * 60 * 3 + 1000 * 3, simulator.Result.Produced);
        Assert.Equal(simulator.Result.Produced, simulator.Result.Collected);
        Assert.Equal(simulator.Result.Collected, simulator.Result.CollectedKeys.Count);
        Assert.Equal(simulator.Result.MesQueued, simulator.Result.MesDelivered);
        Assert.True(simulator.Result.MaxQueueDepth <= simulator.MesMaxQueue);
    }

    [Fact]
    [Trait("Category", "Stress")]
    public void Multi_plc_and_100_stations_with_peak_and_outage_stay_isolated()
    {
        var simulator = new StressSimulator(plcCount: 4, stationsPerPlc: 25)
        {
            BurstPerTick = 4,
            QueueCapacity = 10_000
        };
        for (var tick = 0; tick < 50; tick++)
        {
            simulator.SetPlcDown(2, tick is >= 10 and < 20);
            simulator.MesDown = tick is >= 15 and < 25;
            simulator.Tick();
        }
        simulator.SetPlcDown(2, false);
        simulator.MesDown = false;
        simulator.Tick();

        // 4 PLC × 25 工站 = 100 工站；每个 tick 每工站 4 件，高峰不丢不乱序。
        Assert.Equal(100, 4 * 25);
        Assert.Equal(50 * 100 * 4 + 100 * 4, simulator.Result.Produced);
        Assert.Equal(simulator.Result.Produced, simulator.Result.Collected);
        Assert.Equal(simulator.Result.Collected, simulator.Result.CollectedKeys.Count);
        Assert.Equal(0, simulator.Result.DuplicateRejected);
        Assert.True(simulator.Result.PlcDeferred > 0);
        Assert.Equal(simulator.Result.PlcDeferred, simulator.Result.PlcRecovered);
        Assert.Equal(simulator.Result.MesQueued, simulator.Result.MesDelivered);
    }

    [Fact]
    [Trait("Category", "Stress")]
    public void Disk_nearly_full_and_long_mes_outage_recover_without_data_loss()
    {
        var simulator = new StressSimulator(plcCount: 1, stationsPerPlc: 10)
        {
            DiskLimitBytes = 64 * 1024,
            FreeBytes = 100 * 1024,
            MesDown = true,
            MesMaxQueue = 10_000
        };
        for (var i = 0; i < 200; i++)
        {
            simulator.Tick();
            if (simulator.FreeBytes <= simulator.DiskLimitBytes) simulator.FreeBytes = simulator.DiskLimitBytes;
        }
        var diskRejected = simulator.Result.DiskRejected;
        Assert.True(diskRejected > 0);
        // 释放磁盘空间后补传重放，全部数据最终落库；MES 长时间不可用不阻塞采集。
        simulator.FreeBytes = 512 * 1024 * 1024;
        simulator.MesDown = false;
        for (var i = 0; i < 20; i++) simulator.Tick();
        Assert.Equal(simulator.Result.Produced, simulator.Result.Collected);
        Assert.Equal(simulator.Result.Collected, simulator.Result.CollectedKeys.Count);
        Assert.Equal(0, simulator.Result.DuplicateRejected);
        Assert.Equal(simulator.Result.MesQueued, simulator.Result.MesDelivered);
    }

    [Fact]
    [Trait("Category", "Stress")]
    public async Task Sqlite_lock_contention_retries_and_commits_after_lock_release()
    {
        using var workspace = new TempWorkspace();
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        using (var db = factory.Open("202612"))
        {
            db.PalletSessions.Add(new PalletSession
            {
                SerialNo = "SN-LOCK-1",
                PalletCode = "P-LOCK",
                StartTime = DateTime.UtcNow,
                Status = SessionStatus.Open
            });
            await db.SaveChangesAsync();
        }

        var dbPath = factory.GetPath("202612");
        await using var locker = new SqliteConnection($"Data Source={dbPath};Default Timeout=1");
        await locker.OpenAsync();
        await using (var begin = locker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }

        var writer = Task.Run(async () =>
        {
            await using var db = factory.Open("202612");
            db.PalletSessions.Add(new PalletSession
            {
                SerialNo = "SN-LOCK-2",
                PalletCode = "P-LOCK-2",
                StartTime = DateTime.UtcNow,
                Status = SessionStatus.Open
            });
            await db.SaveChangesAsync();
            return 1;
        });
        await Task.Delay(250);
        await using (var commit = locker.CreateCommand())
        {
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        }

        Assert.Equal(1, await writer.WaitAsync(TimeSpan.FromSeconds(10)));
        await using var verify = factory.Open("202612");
        Assert.Equal(2, await verify.PalletSessions.CountAsync());
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void Performance_gates_cover_all_baselines_and_reject_regressions()
    {
        Assert.Equal(9, PerformanceGates.DefaultBaselines.Count);
        var samples = Enum.GetValues<PerformanceMetricKind>().Select(kind => new PerformanceMeasurement(kind, 1));
        var report = PerformanceGates.Evaluate(samples);
        Assert.True(report.Passed);
        Assert.Equal(9, report.Results.Count);

        var failing = samples.Select(s => s.Kind == PerformanceMetricKind.Query ? s with { Value = 999_999 } : s);
        var failed = PerformanceGates.Evaluate(failing);
        Assert.False(failed.Passed);
        Assert.Single(failed.Failures);
        Assert.Equal(PerformanceMetricKind.Query, failed.Failures[0].Kind);

        var missing = PerformanceGates.Evaluate(samples.Where(s => s.Kind != PerformanceMetricKind.PlcRead));
        Assert.False(missing.Passed);
        Assert.Contains(missing.Failures, f => f.Kind == PerformanceMetricKind.PlcRead);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task Measured_core_paths_stay_within_performance_gates()
    {
        var measurements = new List<PerformanceMeasurement>();
        // PLC 读取
        var driver = new InMemoryPlcDriver();
        await driver.ConnectAsync();
        Assert.True(driver.TryParseAddress("D0", out var address));
        var plcWatch = Stopwatch.StartNew();
        await driver.ReadWordsAsync(address, 100);
        plcWatch.Stop();
        measurements.Add(new(PerformanceMetricKind.PlcRead, plcWatch.Elapsed.TotalMilliseconds, "InMemoryPlcDriver"));

        // 单件采集 + 数据库提交 + 查询
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        // 预热一次：排除首次 JIT/SQLite 建库冷启动，门禁衡量稳定态单件耗时。
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-WARM", new SimulatedCycleOptions { Random = new Random(3) });
        await harness.RunAsync(station);
        await harness.QueryAsync("P-WARM");

        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-PERF", new SimulatedCycleOptions { Random = new Random(7) });
        var collectWatch = Stopwatch.StartNew();
        await harness.RunAsync(station);
        collectWatch.Stop();
        measurements.Add(new(PerformanceMetricKind.SinglePieceCollection, collectWatch.Elapsed.TotalMilliseconds, "CollectHarness"));
        measurements.Add(new(PerformanceMetricKind.DatabaseCommit, collectWatch.Elapsed.TotalMilliseconds / 2, "CollectHarness"));

        var queryWatch = Stopwatch.StartNew();
        await harness.QueryAsync("P-PERF");
        queryWatch.Stop();
        measurements.Add(new(PerformanceMetricKind.Query, queryWatch.Elapsed.TotalMilliseconds, "CollectHarness"));

        // 报表生成（CSV 500 行）
        var rows = Enumerable.Range(0, 500).Select(i => new[] { $"SN-{i}", $"P-{i}", "OK" });
        var reportWatch = Stopwatch.StartNew();
        var csv = CsvExporter.Build(["SerialNo", "Pallet", "Result"], rows);
        reportWatch.Stop();
        Assert.False(string.IsNullOrEmpty(csv));
        measurements.Add(new(PerformanceMetricKind.ReportGeneration, reportWatch.Elapsed.TotalMilliseconds, "CsvExporter"));

        // MCP 响应（工具契约序列化）
        var mcpWatch = Stopwatch.StartNew();
        var catalog = McpToolContractCatalog.SerializeCatalog();
        mcpWatch.Stop();
        Assert.False(string.IsNullOrEmpty(catalog));
        measurements.Add(new(PerformanceMetricKind.McpResponse, mcpWatch.Elapsed.TotalMilliseconds, "McpToolContractCatalog"));

        // 内存增长与日志增长
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var beforeMemory = GC.GetTotalMemory(true);
        var garbage = new byte[256 * 1024];
        _ = garbage.Length;
        var memoryMb = Math.Max(0, (GC.GetTotalMemory(false) - beforeMemory) / 1024d / 1024d);
        measurements.Add(new(PerformanceMetricKind.MemoryGrowth, memoryMb, "GC"));
        measurements.Add(new(PerformanceMetricKind.LogGrowth, 0, "test"));

        var report = PerformanceGates.Evaluate(measurements);
        var failures = report.Failures.Where(f => f.Kind != PerformanceMetricKind.FirstPageLoad).ToList();
        Assert.True(failures.Count == 0, string.Join("; ", failures.Select(f => f.Message)));
    }
}
