using DataTrace.Application.Alarms;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Infrastructure.Storage;
using DataTrace.Plc.Simulator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// 任务 13：失败缓存、补传、启动对账与断电恢复验收。
/// 覆盖五类状态汇总、独立故障缓存路径与容量/备份、破损缓存索引隔离、
/// 事件维度补传修复与吞吐限制、双存储失效掉电后的无法证明设备事件阻塞。
/// </summary>
public sealed class CollectionRecoveryTask13Tests
{
    private static CollectSaveRequest BuildRequest(string serial, string pallet, int stationId, string stationCode, DateTime triggerTime, string monthKey = "202610")
        => new()
        {
            MonthKey = monthKey,
            UpsertSession = new PalletSession
            {
                SerialNo = serial,
                PalletCode = pallet,
                StartTime = triggerTime,
                Status = SessionStatus.Open
            },
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = pallet,
                SerialNo = serial,
                MonthKey = monthKey,
                StartTime = triggerTime,
                LastActivityAt = triggerTime
            },
            Record = new CollectRecord
            {
                SerialNo = serial,
                PalletCode = pallet,
                StationId = stationId,
                StationCode = stationCode,
                TriggerTime = triggerTime,
                CompleteTime = triggerTime.AddSeconds(1),
                DurationMs = 1000,
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                RecipeCode = "TASK13"
            },
            RequiresWriteBack = true
        };

    [Fact]
    public async Task Five_state_overview_and_quarantine_index_keep_association_and_memory_alarm()
    {
        using var workspace = new TempWorkspace();
        var spoolRoot = workspace.Path("spool");
        var store = new FileSpoolStore(spoolRoot);
        var triggerTime = new DateTime(2026, 10, 12, 12, 0, 0);

        await store.SaveAsync(BuildRequest("SN-SPOOLED", "P1", 10, "ST010", triggerTime));
        var repair = BuildRequest("SN-REPAIR", "P2", 20, "ST020", triggerTime);
        repair.PostCommitRepairPending = true;
        await store.SaveAsync(repair);
        var manual = BuildRequest("SN-MANUAL-SPOOL", "P3", 30, "ST030", triggerTime);
        manual.RequiresManualReviewOnPersistence = true;
        await store.SaveAsync(manual);

        // 破损缓存：内容不可解析，只能从文件名关联流水与工站；隔离区必须保留文件、原因、关联号与索引。
        var corruptName = "20261012120000000_SN-CORRUPT_40_deadbeef.spool.json";
        File.WriteAllText(Path.Combine(spoolRoot, corruptName), "{not-valid-json");
        var maintenance = new SpoolQueueMaintenanceService(spoolRoot, store, new SpoolMaintenancePolicy(MaxFailureCount: 3));
        var scan = await maintenance.ScanAndQuarantineAsync();
        Assert.Equal(1, scan.QuarantinedThisRun);

        var indexPath = Path.Combine(maintenance.QuarantineDirectory, "quarantine.index.jsonl");
        Assert.True(File.Exists(indexPath));
        var quarantined = Assert.Single(maintenance.ListQuarantined());
        Assert.Equal("SN-CORRUPT", quarantined.SerialNo);
        Assert.Equal(40, quarantined.StationId);
        Assert.Contains("损坏", quarantined.Reason);
        Assert.False(File.Exists(Path.Combine(spoolRoot, corruptName)));
        Assert.True(File.Exists(Path.Combine(maintenance.QuarantineDirectory, quarantined.QuarantinedFileName)));
        Assert.NotNull(quarantined.IndexEntryId);

        var pendingStore = new FakePendingStore(
        [
            new PendingWriteBack
            {
                CollectRecordId = 101,
                SerialNo = "SN-ACK",
                PalletCode = "P4",
                StationId = 50,
                StationCode = "ST050",
                MonthKey = "202610",
                ResultCode = ResultCodes.Success,
                CreatedAt = triggerTime.AddMinutes(-2),
                NextAttemptAt = triggerTime
            },
            new PendingWriteBack
            {
                CollectRecordId = 102,
                SerialNo = "SN-MANUAL-ACK",
                PalletCode = "P5",
                StationId = 50,
                StationCode = "ST050",
                MonthKey = "202610",
                ResultCode = ResultCodes.Success,
                CreatedAt = triggerTime.AddMinutes(-3),
                NextAttemptAt = triggerTime,
                ManualReviewRequired = true,
                ManualReviewReason = "设备事件身份未确认"
            }
        ]);
        var memory = new FakeMemoryHoldSource([
            new MemoryHoldSnapshot(60, "ST060", "SN-MEMORY", "P6", "202610", triggerTime, triggerTime.AddSeconds(5), "dual_storage_unavailable", 2, true)
        ]);
        var dataPaths = new DataRootPaths(workspace.Path("data"));
        var unprovenStore = new FileUnprovenDeviceEventStore(dataPaths);
        await unprovenStore.RecordAsync(new UnprovenDeviceEvent(
            "evt-1",
            70,
            "ST070",
            "SN-UNPROVEN",
            "P7",
            "202610",
            null,
            PlcRetainsUnconfirmedEvent: true,
            "月库与本地故障缓存同时失败",
            triggerTime,
            triggerTime.AddSeconds(1)));

        var service = new CollectionBacklogService(store, pendingStore, memory, unprovenStore, maintenance);
        var overview = await service.BuildAsync();

        Assert.True(overview.HasMemoryHold);
        Assert.Equal(1, overview.CountOf(CollectionBacklogState.MemoryOnly));
        Assert.Equal(1, overview.CountOf(CollectionBacklogState.Spooled));
        Assert.Equal(1, overview.CountOf(CollectionBacklogState.CommittedRepair));
        Assert.Equal(1, overview.CountOf(CollectionBacklogState.PendingDeviceAck));
        Assert.Equal(4, overview.CountOf(CollectionBacklogState.ManualReview));

        var spooledSummary = Assert.Single(overview.Stations,
            x => x.StationCode == "ST010" && x.State == CollectionBacklogState.Spooled);
        Assert.Equal("SN-SPOOLED", spooledSummary.OldestSerial);
        Assert.Equal("database_write", spooledSummary.FailureStage);
        Assert.Contains("等待补传", spooledSummary.LastRepairResult);

        var repairSummary = Assert.Single(overview.Stations,
            x => x.StationCode == "ST020" && x.State == CollectionBacklogState.CommittedRepair);
        Assert.Equal("post_commit_index", repairSummary.FailureStage);
        Assert.Contains("已入库待修复", repairSummary.LastRepairResult);

        var unprovenItem = Assert.Single(overview.Items,
            x => x.FailureStage == "dual_storage_power_loss" && x.SerialNo == "SN-UNPROVEN");
        Assert.Equal(CollectionBacklogState.ManualReview, unprovenItem.State);
        Assert.Contains("PLC 可保留未确认事件", unprovenItem.RepairResult);

        var quarantineItem = Assert.Single(overview.Items,
            x => x.FailureStage == "spool_quarantine" && x.SerialNo == "SN-CORRUPT");
        Assert.Equal(CollectionBacklogState.ManualReview, quarantineItem.State);
        Assert.Equal(corruptName, quarantineItem.SpoolFile);
        Assert.Contains(quarantined.QuarantinedFileName, quarantineItem.RepairResult);

        // 内存保护独立报警：不与其他报警合并，单独带工站与流水。
        var alarmSnapshot = LineAlarmRules.Evaluate(
            collectEnabled: true,
            lastCollectorAt: triggerTime,
            mesEnabled: false,
            mesPendingCount: 0,
            mesOldestPendingAt: null,
            ngStreaks: [],
            now: triggerTime.AddSeconds(10),
            memoryHolds: [new StationMemoryHoldNotice(60, "ST060", "SN-MEMORY", triggerTime.AddSeconds(5), 2, "dual_storage_unavailable")]);
        var alarm = Assert.Single(alarmSnapshot.Alarms, x => x.Kind == LineAlarmKind.MemoryHold);
        Assert.Equal("memory-hold:60", alarm.Key);
        Assert.Equal(60, alarm.StationId);
        Assert.Contains("SN-MEMORY", alarm.Message);
    }

    [Fact]
    public async Task Independent_spool_path_is_used_for_spool_capacity_and_backup()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("data");
        var externalSpool = workspace.Path("external-spool");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:SpoolPath"] = externalSpool
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataTraceInfrastructure(root, configuration);
        await using var provider = services.BuildServiceProvider();

        await using (var seedScope = provider.CreateAsyncScope())
        {
            await seedScope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
        }

        var paths = provider.GetRequiredService<DataRootPaths>();
        Assert.Equal(Path.GetFullPath(externalSpool), paths.SpoolDirectory);
        Assert.True(paths.IsSpoolExternal);
        Assert.False(Directory.Exists(Path.Combine(root, "spool")));

        var store = provider.GetRequiredService<ISpoolStore>();
        var saved = await store.SaveAsync(BuildRequest("SN-EXT", "P-EXT", 10, "ST010", DateTime.Now));
        Assert.True(File.Exists(Path.Combine(externalSpool, saved)));
        Assert.False(Directory.Exists(Path.Combine(root, "spool")));

        var usageMonitor = provider.GetRequiredService<IStorageUsageMonitor>();
        var usage = await usageMonitor.GetUsageAsync(StorageFileKind.Spool);
        Assert.Equal(StorageFileKind.Spool, usage.Kind);
        Assert.True(usage.CommittedBytes > 0);

        var backup = await provider.GetRequiredService<IDatabaseBackupService>().RunBackupAsync();
        Assert.True(backup.Success, backup.Error);
        var spoolFile = Assert.Single(backup.Files, x => x.FileName == $"spool/{saved}");
        Assert.Equal("spool", spoolFile.Category);
    }

    [Fact]
    public async Task Replay_repairs_post_commit_index_pending_confirmation_and_respects_throughput_limit()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var spool = context.Provider.GetRequiredService<ISpoolStore>();
        var factory = context.Provider.GetRequiredService<RuntimeDbFactory>();
        var curves = context.Provider.GetRequiredService<ICurveFileStore>();
        var sessions = context.Provider.GetRequiredService<IActiveSessionStore>();
        var pendingStore = context.Provider.GetRequiredService<IPendingWriteBackStore>();

        var triggerTime = new DateTime(2026, 10, 12, 13, 0, 0);
        var request = BuildRequest("SN-REPAIR-REPLAY", "P-REPAIR", 17, "ST017", triggerTime);
        var failingStore = new RuntimeStore(factory, curves, new FailingActiveSessionStore());
        await Assert.ThrowsAsync<PostCommitStateUpdateException>(() => failingStore.SaveAsync(request));

        // 月库已提交、索引更新失败：模拟转入“已入库待修复”缓存。
        request.PostCommitRepairPending = true;
        await spool.SaveAsync(request);
        Assert.Null(await sessions.FindByPalletAsync("P-REPAIR"));

        var runner = new SpoolReplayRunner(
            context.ScopeFactory,
            spool,
            NullLogger<SpoolReplayRunner>.Instance,
            new SpoolReplayOptions { MaxEntriesPerRun = 10, DelayBetweenEntriesMs = 0, YieldToRealtime = false });
        Assert.Equal(1, await runner.ReplayAllAsync());

        var query = context.Scope.ServiceProvider.GetRequiredService<ICollectQuery>();
        var result = await query.QueryAsync(new CollectQueryRequest
        {
            From = triggerTime.AddSeconds(-1),
            To = triggerTime.AddSeconds(2),
            SerialNo = "SN-REPAIR-REPLAY",
            Take = 10
        });
        Assert.Equal(1, result.Total);
        var active = await sessions.FindByPalletAsync("P-REPAIR");
        Assert.NotNull(active);
        Assert.Equal("SN-REPAIR-REPLAY", active!.SerialNo);
        var recordId = result.Items.Single().Record.Id;
        var pending = await pendingStore.FindByRecordIdAsync("202610", recordId);
        Assert.NotNull(pending);
        Assert.Empty(await spool.ListAsync());

        // 吞吐限制：两条待补传只处理一条，下一轮继续；同时验证已入库缓存被幂等去重。
        var first = BuildRequest("SN-LIMIT-1", "P-LIMIT-1", 17, "ST017", triggerTime.AddMinutes(1));
        var second = BuildRequest("SN-LIMIT-2", "P-LIMIT-2", 17, "ST017", triggerTime.AddMinutes(2));
        var writer = context.Scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        await writer.SaveAsync(first);
        await writer.SaveAsync(second);
        await spool.SaveAsync(first);
        await spool.SaveAsync(second);

        var limited = new SpoolReplayRunner(
            context.ScopeFactory,
            spool,
            NullLogger<SpoolReplayRunner>.Instance,
            new SpoolReplayOptions { MaxEntriesPerRun = 1, DelayBetweenEntriesMs = 0, YieldToRealtime = false });
        Assert.Equal(1, await limited.ReplayAllAsync());
        Assert.Single(await spool.ListAsync());
        Assert.Equal(1, await limited.ReplayAllAsync());
        Assert.Empty(await spool.ListAsync());
    }

    [Fact]
    public async Task Dual_storage_failure_marks_unproven_device_event_and_blocks_recovery_until_manual_review()
    {
        var writer = new AlwaysFailingWriter();
        var spool = new QuotaFullSpool();
        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<ICollectWriter>();
            services.AddSingleton<ICollectWriter>(writer);
            services.RemoveAll<ISpoolStore>();
            services.AddSingleton<ISpoolStore>(spool);
            services.AddSingleton<IMemoryHoldSource>(sp => sp.GetRequiredService<StationCollectPipeline>());
        });
        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-TASK13", new SimulatedCycleOptions { Random = new Random(7) });

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, harness.Queue, CancellationToken.None);

        Assert.True(harness.Pipeline.HasHeldPersistence(station.Id));
        var unprovenStore = harness.Provider.GetRequiredService<IUnprovenDeviceEventStore>();
        var unproven = Assert.Single(await unprovenStore.ListAsync());
        Assert.Equal("P-TASK13", unproven.PalletCode);
        Assert.False(unproven.Resolved);

        var backlogService = harness.Provider.GetRequiredService<ICollectionBacklogService>();
        var overview = await backlogService.BuildAsync();
        Assert.True(overview.HasMemoryHold);
        var manual = Assert.Single(overview.Items, x => x.FailureStage == "dual_storage_power_loss");
        Assert.Equal(CollectionBacklogState.ManualReview, manual.State);
        Assert.Contains("PLC 无法保留未确认事件", manual.RepairResult);

        var reconciler = StartupReconciler.Analyze(new StartupReconciliationInput(
            [], [], [], [], [], [],
            UnprovenEvents:
            [
                new ReconciliationUnprovenEvent(
                    unproven.Id,
                    unproven.StationId,
                    unproven.StationCode,
                    unproven.SerialNo,
                    unproven.PlcRetainsUnconfirmedEvent,
                    unproven.Reason)
            ]));
        var issue = Assert.Single(reconciler.Issues, x => x.Kind == ReconciliationIssueKind.UnprovenDeviceEvent);
        Assert.True(issue.BlocksCollection);
        Assert.Contains("PLC 无法保留未确认事件", issue.Description);

        var status = new RuntimeStatusHub();
        var barrier = new CollectionRecoveryBarrier(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            status,
            NullLogger.Instance);
        var report = await barrier.RunAsync(new AlwaysOkProbe());
        Assert.False(report.IsReady);
        Assert.Contains("无法证明的设备事件", report.Summary);
        Assert.Contains(report.Steps, x => x.Step == RecoveryStep.LoadPendingConfirmations && !x.Ok);

        // 人工核对销账后不再阻塞。
        Assert.True(await unprovenStore.ResolveAsync(unproven.Id, "operator", "已现场核对托盘与设备状态", "托盘为空，无待采件", DateTime.Now));
        Assert.Empty(await unprovenStore.ListAsync());
    }

    private sealed class FakePendingStore(IReadOnlyList<PendingWriteBack> items) : IPendingWriteBackStore
    {
        private readonly List<PendingWriteBack> _items = items.ToList();

        public Task SaveAsync(PendingWriteBack pending, CancellationToken cancellationToken = default)
        {
            _items.Add(pending);
            return Task.CompletedTask;
        }

        public Task<PendingWriteBack?> FindOldestUnconfirmedAsync(int stationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.Where(x => x.StationId == stationId && x.ConfirmedAt is null).OrderBy(x => x.CreatedAt).FirstOrDefault());

        public Task<IReadOnlyList<PendingWriteBack>> ListManualReviewAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PendingWriteBack>>(_items.Where(x => x.ManualReviewRequired && x.ConfirmedAt is null).ToList());

        public Task<IReadOnlyList<PendingWriteBack>> ListUnconfirmedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PendingWriteBack>>(_items.Where(x => x.ConfirmedAt is null).ToList());

        public Task DeleteAsync(string monthKey, long id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteByRecordIdAsync(string monthKey, long collectRecordId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordFailedAttemptAsync(string monthKey, long id, int attempts, DateTime nextAttemptAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequireManualReviewAsync(string monthKey, long id, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RequireManualReviewByRecordIdAsync(string monthKey, long collectRecordId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<PendingWriteBack?> FindByRecordIdAsync(string monthKey, long collectRecordId, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.FirstOrDefault(x => x.MonthKey == monthKey && x.CollectRecordId == collectRecordId));
        public Task<bool> ResolveManualReviewAsync(string monthKey, long id, string operatorName, string reason, string deviceStateEvidence, DateTime resolvedAt, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FakeMemoryHoldSource(IReadOnlyList<MemoryHoldSnapshot> items) : IMemoryHoldSource
    {
        public IReadOnlyList<MemoryHoldSnapshot> SnapshotHeldPersistence() => items;
    }

    private sealed class AlwaysFailingWriter : ICollectWriter
    {
        public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new IOException("runtime database unavailable");

        public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new IOException("runtime database unavailable");

        public Task MarkSessionAbnormalAsync(string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
            => throw new IOException("runtime database unavailable");
    }

    private sealed class QuotaFullSpool : ISpoolStore
    {
        public Task<string> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new IOException("spool quota exceeded");

        public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);

        public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListPageAsync(int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);

        public Task<bool> HasMonthEntriesAsync(string monthKey, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> HasPendingForStationAsync(int stationId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task DeleteAsync(string fileName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<CollectSaveRequest?> ReadOneAsync(string fileName, CancellationToken cancellationToken = default) => Task.FromResult<CollectSaveRequest?>(null);
        public Task<SpoolBacklog> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SpoolBacklog(0, null));
        public Task<IReadOnlyList<SpoolEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SpoolEntry>>([]);
        public Task NoteFailureAsync(string fileName, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FailingActiveSessionStore : IActiveSessionStore
    {
        public Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => throw new IOException("active session index unavailable");
        public Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default)
            => throw new IOException("active session index unavailable");
        public Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => throw new IOException("active session index unavailable");
        public Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default)
            => throw new IOException("active session index unavailable");
    }

    private sealed class AlwaysOkProbe : IRecoveryPlcProbe
    {
        public Task<RecoveryStepResult> ConfirmCurrentStateAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default)
            => Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "PLC 状态正常"));
    }
}
