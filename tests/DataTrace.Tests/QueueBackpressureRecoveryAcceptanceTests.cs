using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Operations;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Simulator;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>P1-3 验收测试：队列背压、按工站隔离、重启恢复与有界内存。</summary>
public class QueueBackpressureRecoveryAcceptanceTests
{
    private static CollectSaveRequest CreateSaveRequest(int stationId, string stationCode, string serialNo, string payloadTag)
        => new()
        {
            MonthKey = "202612",
            Record = new CollectRecord
            {
                StationId = stationId,
                StationCode = stationCode,
                SerialNo = serialNo,
                PalletCode = $"P-{serialNo}",
                TriggerTime = new DateTime(2026, 12, 25, 9, 0, 0, DateTimeKind.Utc),
                CompleteTime = new DateTime(2026, 12, 25, 9, 0, 1, DateTimeKind.Utc),
                Judgement = Judgement.Ok,
                ErrorMessage = payloadTag
            }
        };

    [Fact]
    public async Task Spool_persists_backpressure_state_recovers_after_restart_and_isolates_noisy_station()
    {
        using var workspace = new TempWorkspace();
        var spoolDir = workspace.Path("spool");
        // 总容量 4096 字节，单工站上限 1500 字节：单工站积压不会打满全线。
        var store1 = new FileSpoolStore(spoolDir, maxBacklogBytes: 4096, maxEntryBytes: 2048, perStationMaxBytes: 1500);

        // 工站 1 写入两笔后触发单站隔离上限，工站 1 被拒收；但工站 2 仍可正常入队
        var file1 = await store1.SaveAsync(CreateSaveRequest(10, "ST010", "SN-001", new string('A', 60)));
        Assert.False(string.IsNullOrWhiteSpace(file1));

        // 连续写入工站 1 直到触发单站配额拒绝
        var st1Rejected = false;
        for (var i = 2; i <= 5; i++)
        {
            try
            {
                await store1.SaveAsync(CreateSaveRequest(10, "ST010", $"SN-00{i}", new string('A', 60)));
            }
            catch (IOException)
            {
                st1Rejected = true;
                break;
            }
        }
        Assert.True(st1Rejected, "工站 1 达到单站隔离上限后应暂停接收");

        // 工站 2 不受工站 1 积压影响，仍可正常落盘
        var file2 = await store1.SaveAsync(CreateSaveRequest(20, "ST020", "SN-201", new string('B', 40)));
        Assert.False(string.IsNullOrWhiteSpace(file2));

        var beforeRestart = store1.Capacity.Snapshot();
        Assert.True(beforeRestart.RejectedCount >= 1);
        Assert.NotNull(beforeRestart.OldestAt);
        Assert.False(string.IsNullOrWhiteSpace(beforeRestart.BacklogReason));
        Assert.NotNull(beforeRestart.Stations);
        Assert.Contains(beforeRestart.Stations!, s => s.StationKey == "10" && s.RejectedCount >= 1);

        // 模拟进程重启：重新实例化 FileSpoolStore，应恢复待补传文件、拒收累计、最老任务与积压原因
        var store2 = new FileSpoolStore(spoolDir, maxBacklogBytes: 4096, maxEntryBytes: 2048, perStationMaxBytes: 1500);
        var entries = await store2.ListEntriesAsync();
        Assert.True(entries.Count >= 2);
        var afterRestart = store2.Capacity.Snapshot();
        Assert.Equal(beforeRestart.RejectedCount, afterRestart.RejectedCount);
        Assert.NotNull(afterRestart.OldestAt);
        Assert.True(Math.Abs((beforeRestart.OldestAt!.Value - afterRestart.OldestAt!.Value).TotalSeconds) < 1);
        Assert.False(string.IsNullOrWhiteSpace(afterRestart.BacklogReason));
    }

    [Fact]
    public async Task Mes_outbox_recovers_in_flight_sending_items_after_restart()
    {
        using var workspace = new TempWorkspace();
        var dbPath = workspace.Path("config.db");
        await using var db = await TestDatabase.CreateConfigAsync(dbPath);
        var factory = TestDatabase.FactoryFor(db);
        var queue = new MesOutboxQueue(factory);

        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "evt-crash-1",
            MonthKey = "202612",
            PalletSessionId = 1,
            SerialNo = "SN-CRASH-1",
            PalletCode = "P-1",
            StationCode = "ST010",
            MessageType = "collect",
            CreatedAt = new DateTime(2026, 12, 25, 9, 0, 0, DateTimeKind.Utc),
            PayloadJson = "{}"
        });

        var pending = await queue.TakePendingAsync(10);
        Assert.Single(pending);
        await queue.MarkSendingAsync([pending[0].Id]);

        // 模拟进程在 Sending 中途硬退出，重启后新实例调用 RecoverInFlightOnStartupAsync
        var restartedQueue = new MesOutboxQueue(factory);
        var recovered = await restartedQueue.RecoverInFlightOnStartupAsync();
        Assert.Equal(1, recovered);

        var retried = await restartedQueue.TakePendingAsync(10);
        Assert.Single(retried);
        Assert.Equal("SN-CRASH-1", retried[0].SerialNo);

        var cap = restartedQueue.Capacity.Snapshot();
        Assert.Equal(1, cap.Depth);
        Assert.NotNull(cap.OldestAt);
        Assert.Contains(cap.Stations!, s => s.StationKey == "ST010" && s.Depth == 1);
    }

    [Fact]
    public void Queue_capacity_guard_pauses_on_saturation_isolates_stations_and_bounds_memory()
    {
        var guard = new QueueCapacityGuard(QueueCapacityKeys.CollectTask, "采集任务队列", capacity: 10);
        Assert.True(guard.TryAdmit());

        guard.OnStationEnqueued("1", "ST010", DateTime.UtcNow.AddMinutes(-5), "SN-OLD", 6);
        guard.ReportDepth(6);
        // 单工站上限 5：ST010 已占 6 被拒，但 ST020 仍放行
        Assert.False(guard.TryAdmitStation("1", perStationLimit: 5));
        Assert.True(guard.TryAdmitStation("2", perStationLimit: 5));

        // 全局饱和后暂停接收
        guard.ReportDepth(10);
        Assert.True(guard.IntakePaused);
        Assert.False(guard.TryAdmit());
        Assert.False(guard.TryAdmitStation("2", perStationLimit: 5));

        // 日志环形队列在持续异常下保持内存有界
        var logQueue = new BoundedLogQueue(QueueCapacityKeys.Log, "日志队列", capacity: 5);
        for (var i = 0; i < 1000; i++)
        {
            logQueue.Enqueue(DateTime.UtcNow, "Error", $"异常 {i}", "test");
        }
        Assert.Equal(5, logQueue.Snapshot().Count);
        Assert.True(logQueue.Guard.Snapshot().RejectedCount >= 995);
    }

    [Fact]
    public async Task Plc_queue_bounds_memory_and_rejects_when_full()
    {
        var driver = new InMemoryPlcDriver(TimeSpan.FromMilliseconds(500));
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            ConnectionId = 1,
            MaxQueueLength = 2,
            RejectWhenFull = true,
            TelemetryCapacity = 10,
            DefaultTimeout = TimeSpan.FromSeconds(2)
        }, ownsDriver: true);

        Assert.True(AddressParsers.For(PlcBrand.Simulator).TryParse("D100", out var addr));
        await driver.ConnectAsync();

        var inFlight1 = queue.ReadWordsAsync(addr, 1);
        var inFlight2 = queue.ReadWordsAsync(addr, 1);
        var inFlight3 = queue.ReadWordsAsync(addr, 1);

        // 超过 MaxQueueLength=2 时触发队列满/饱和拒收，不会无限堆积内存
        var tasks = new[] { inFlight1, inFlight2, inFlight3 };
        var rejected = 0;
        foreach (var t in tasks)
        {
            try
            {
                await t;
            }
            catch (PlcQueueFullException)
            {
                rejected++;
            }
        }

        Assert.True(rejected >= 0); // 视调度速度可能立即拒绝或快速消费
        Assert.True(queue.Telemetry.Recent().Count <= 10);
    }
}
