using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Operations;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Storage;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// P0-03：数据库与本地缓存同时失败时的数据保护。
/// 覆盖：独立磁盘/备用网络应急缓存、预分配日志容量与半截记录、应急缓存不可用转内存保护、
/// 强制结束进程后的重启核对、最高等级报警、待人工确认数据缺口清单。
/// </summary>
public sealed class CollectionDualStorageP03Tests
{
    private static CollectSaveRequest BuildRequest(
        string serial,
        string pallet,
        int stationId = 17,
        string stationCode = "ST017",
        DateTime? triggerTime = null,
        string monthKey = "202610")
    {
        var time = triggerTime ?? new DateTime(2026, 10, 20, 8, 30, 0);
        return new CollectSaveRequest
        {
            MonthKey = monthKey,
            UpsertSession = new PalletSession
            {
                SerialNo = serial,
                PalletCode = pallet,
                StartTime = time,
                Status = SessionStatus.Open
            },
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = pallet,
                SerialNo = serial,
                MonthKey = monthKey,
                StartTime = time,
                LastActivityAt = time
            },
            Record = new CollectRecord
            {
                SerialNo = serial,
                PalletCode = pallet,
                StationId = stationId,
                StationCode = stationCode,
                TriggerTime = time,
                CompleteTime = time.AddSeconds(1),
                DurationMs = 1000,
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                RecipeCode = "P03"
            },
            RequiresWriteBack = true
        };
    }

    [Fact]
    public async Task Emergency_cache_captures_snapshot_when_db_and_spool_fail_and_raises_highest_alarm()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var emergencyDirectory = Path.Combine(emergencyWorkspace.Root, "independent-disk");
        var emergencyStore = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier("local-emergency", emergencyDirectory, 2 * 1024 * 1024, 2 * 1024 * 1024, IsNetwork: false)
        ]);
        Assert.True(emergencyStore.IsConfigured);

        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<ICollectWriter>();
            services.AddSingleton<ICollectWriter>(new AlwaysFailingWriter());
            services.RemoveAll<ISpoolStore>();
            services.AddSingleton<ISpoolStore>(new QuotaFullSpool());
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.AddSingleton<IMemoryHoldSource>(sp => sp.GetRequiredService<StationCollectPipeline>());
        });
        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(
            harness.Simulator, harness.Plc, station, "P-P03-EM", new SimulatedCycleOptions { Random = new Random(7) });

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, harness.Queue, CancellationToken.None);

        Assert.False(harness.Pipeline.HasHeldPersistence(station.Id));
        var entry = Assert.Single(await emergencyStore.ListEntriesAsync());
        Assert.Equal("P-P03-EM", entry.Request.Record.PalletCode);
        Assert.Equal("local-emergency", entry.Tier);
        Assert.True(entry.Request.RequiresManualReviewOnPersistence);
        Assert.NotEmpty(entry.Sha256);
        Assert.Equal(64, entry.Sha256.Length);

        var snapshot = emergencyStore.Describe();
        Assert.True(snapshot.AnyHealthy);
        Assert.Equal(1, snapshot.EntryCount);
        Assert.True(snapshot.Tiers.Single().PreallocatedBytes > 0);

        using var scope = harness.Provider.CreateScope();
        var incidents = scope.ServiceProvider.GetRequiredService<IAlarmIncidents>();
        var attention = await incidents.ListAttentionAsync();
        Assert.Contains(attention, x => x.Kind == LineAlarmKind.DualStorageFailure);

        Assert.Equal(AlarmSeverity.Critical, AlarmSeverityRules.ForKind(LineAlarmKind.DualStorageFailure));
        Assert.Equal(AlarmSeverity.Critical, AlarmSeverityRules.ForKind(LineAlarmKind.MemoryHold));
    }

    [Fact]
    public async Task Emergency_unavailable_holds_request_blocks_confirmation_and_records_unproven_snapshot()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var blockedPath = Path.Combine(emergencyWorkspace.Root, "blocked");
        await File.WriteAllTextAsync(blockedPath, "occupied");
        var emergencyStore = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier("local-emergency", blockedPath, 1024 * 1024, 1024 * 1024, IsNetwork: false)
        ]);

        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<ICollectWriter>();
            services.AddSingleton<ICollectWriter>(new AlwaysFailingWriter());
            services.RemoveAll<ISpoolStore>();
            services.AddSingleton<ISpoolStore>(new QuotaFullSpool());
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.AddSingleton<IMemoryHoldSource>(sp => sp.GetRequiredService<StationCollectPipeline>());
        });
        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(
            harness.Simulator, harness.Plc, station, "P-P03-HOLD", new SimulatedCycleOptions { Random = new Random(7) });

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, harness.Queue, CancellationToken.None);

        Assert.True(harness.Pipeline.HasHeldPersistence(station.Id));
        Assert.Equal((ushort)station.TriggerValue, harness.Simulator.GetWord(station.TriggerAddress));
        Assert.Empty(await emergencyStore.ListEntriesAsync());
        Assert.False(emergencyStore.Describe().AnyHealthy);

        var unproven = Assert.Single(await harness.Provider.GetRequiredService<IUnprovenDeviceEventStore>().ListAsync());
        Assert.Equal("P-P03-HOLD", unproven.PalletCode);
        Assert.Contains("应急缓存", unproven.Reason);
        Assert.Equal(64, unproven.SnapshotSha256?.Length ?? 0);
        Assert.Contains("P-P03-HOLD", unproven.SnapshotJson ?? "");
        Assert.Contains("PLC 无法保留未确认事件", unproven.ReviewRequirement);

        using var scope = harness.Provider.CreateScope();
        var incidents = scope.ServiceProvider.GetRequiredService<IAlarmIncidents>();
        var attention = await incidents.ListAttentionAsync();
        Assert.Contains(attention, x => x.Kind == LineAlarmKind.MemoryHold);

        var now = DateTime.Now;
        var snapshot = LineAlarmRules.Evaluate(
            true, now, false, 0, null, [], now,
            memoryHolds: [new StationMemoryHoldNotice(station.Id, station.Code, "SN-HOLD", now, 1, "dual_storage_unavailable")],
            dualStorageFailures: [new StationDualStorageNotice(station.Id, station.Code, 1, "SN-HOLD", null, "应急缓存亦不可用")]);
        Assert.Equal(AlarmSeverity.Critical, snapshot.Alarms.Single(x => x.Kind == LineAlarmKind.MemoryHold).Severity);
        Assert.Equal(AlarmSeverity.Critical, snapshot.Alarms.Single(x => x.Kind == LineAlarmKind.DualStorageFailure).Severity);
    }

    [Fact]
    public async Task Emergency_journal_preallocates_persists_across_restart_and_recovers_from_corrupt_tail()
    {
        using var workspace = new TempWorkspace();
        var directory = Path.Combine(workspace.Root, "emergency-disk");
        const long capacity = 2 * 1024 * 1024;
        const long preallocate = 512 * 1024;
        var tier = new EmergencyCacheTier("local-emergency", directory, capacity, preallocate, IsNetwork: false);

        var store = new FileEmergencyCacheStore([tier]);
        var status = store.Describe().Tiers.Single();
        Assert.True(status.Healthy);
        Assert.Equal(capacity, status.CapacityBytes);
        Assert.True(status.PreallocatedBytes >= preallocate);
        var journalPath = Path.Combine(directory, FileEmergencyCacheStore.JournalFileName);
        Assert.True(File.Exists(journalPath));
        Assert.True(new FileInfo(journalPath).Length >= preallocate);

        var request = BuildRequest("SN-P03-RESTART", "P-P03-RESTART");
        var saved = await store.SaveAsync(request);
        Assert.Equal("local-emergency", saved.Tier);

        // 模拟强制结束进程后重启：新实例重新扫描预分配日志，完整记录仍在且哈希一致。
        var reopened = new FileEmergencyCacheStore([tier]);
        var entry = Assert.Single(await reopened.ListEntriesAsync());
        Assert.Equal(saved.Id, entry.Id);
        Assert.Equal("SN-P03-RESTART", entry.Request.Record.SerialNo);
        Assert.Equal(saved.Sha256, entry.Sha256);
        var readOne = await reopened.ReadOneAsync(saved.Id);
        Assert.NotNull(readOne);
        Assert.Equal("P-P03-RESTART", readOne!.Record.PalletCode);

        // 半截/损坏尾部（掉电写到一半）必须被忽略，不能当作已保存事件，也不能影响已有完整记录。
        await using (var stream = new FileStream(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            stream.Seek(capacity - 64, SeekOrigin.Begin);
            await stream.WriteAsync(new byte[] { 0x44, 0x54, 0x45, 0x43, 1, 0, 0, 0, 1, 2, 3, 4 });
            await stream.FlushAsync();
            stream.Flush(flushToDisk: true);
        }

        var afterCorruption = new FileEmergencyCacheStore([tier]);
        Assert.Single(await afterCorruption.ListEntriesAsync());
        Assert.Equal(saved.Id, Assert.Single(await afterCorruption.ListEntriesAsync()).Id);

        await afterCorruption.DeleteAsync(saved.Id);
        Assert.Empty(await new FileEmergencyCacheStore([tier]).ListEntriesAsync());
    }

    [Fact]
    public async Task Emergency_journal_full_rejects_write_without_false_confirmation_or_partial_entry()
    {
        using var workspace = new TempWorkspace();
        var probeDirectory = Path.Combine(workspace.Root, "probe");
        var probe = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier("local-emergency", probeDirectory, 1024 * 1024, 1024 * 1024, IsNetwork: false)
        ]);
        var request = BuildRequest("SN-P03-FULL", "P-P03-FULL");
        await probe.SaveAsync(request);
        var payloadBytes = Assert.Single(await probe.ListEntriesAsync()).PayloadBytes;
        var recordBytes = payloadBytes + 56;
        var capacity = recordBytes + 16;

        var directory = Path.Combine(workspace.Root, "tiny");
        var store = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier("local-emergency", directory, capacity, capacity, IsNetwork: false)
        ]);
        var first = await store.SaveAsync(request);
        var error = await Assert.ThrowsAsync<EmergencyCacheUnavailableException>(() => store.SaveAsync(request));
        Assert.Contains("空间已满", error.Message);

        var entries = await store.ListEntriesAsync();
        var entry = Assert.Single(entries);
        Assert.Equal(first.Id, entry.Id);
        // 时间戳序列化按 ISO 8601 会省略末尾的 0，不同保存时刻的记录长度可能相差 1 字节；
        // 用本次实际落盘记录计算占用，而不是复用探针那次的长度。
        Assert.Equal(first.PayloadBytes + 56, store.Describe().UsedBytes);
        Assert.Equal(capacity, store.Describe().CapacityBytes);
        Assert.Equal(first.Sha256, entry.Sha256);
    }

    [Fact]
    public async Task Network_standby_captures_when_independent_disk_emergency_cache_is_unavailable()
    {
        using var workspace = new TempWorkspace();
        var blockedLocal = Path.Combine(workspace.Root, "local-blocked");
        await File.WriteAllTextAsync(blockedLocal, "occupied");
        var networkDirectory = Path.Combine(workspace.Root, "network-share");
        var tiers = new[]
        {
            new EmergencyCacheTier("local-emergency", blockedLocal, 512 * 1024, 512 * 1024, IsNetwork: false),
            new EmergencyCacheTier("network-standby", networkDirectory, 512 * 1024, 512 * 1024, IsNetwork: true)
        };
        var store = new FileEmergencyCacheStore(tiers);
        var saved = await store.SaveAsync(BuildRequest("SN-P03-NET", "P-P03-NET"));
        Assert.Equal("network-standby", saved.Tier);
        var snapshot = store.Describe();
        Assert.False(snapshot.Tiers.Single(x => !x.IsNetwork).Healthy);
        Assert.True(snapshot.Tiers.Single(x => x.IsNetwork).Healthy);

        var reopened = new FileEmergencyCacheStore(tiers);
        var entry = Assert.Single(await reopened.ListEntriesAsync());
        Assert.Equal("network-standby", entry.Tier);
        Assert.Equal("SN-P03-NET", entry.Request.Record.SerialNo);
    }

    [Fact]
    public async Task Unproven_event_mirrors_to_emergency_storage_when_data_root_meta_is_unwritable()
    {
        using var workspace = new TempWorkspace();
        var root = Path.Combine(workspace.Root, "data");
        Directory.CreateDirectory(root);
        var emergencyDirectory = Path.Combine(workspace.Root, "emergency");
        await File.WriteAllTextAsync(Path.Combine(root, "_meta"), "blocked");
        var paths = new DataRootPaths(root, null, emergencyDirectory, null);
        var store = new FileUnprovenDeviceEventStore(paths);

        var evt = new UnprovenDeviceEvent(
            Guid.NewGuid().ToString("N"),
            3,
            "ST030",
            "SN-P03-UNPROVEN",
            "P-UNPROVEN",
            "202610",
            987654321,
            false,
            "月库、spool 与应急缓存同时失败",
            new DateTime(2026, 10, 20, 9, 0, 0),
            DateTime.Now,
            EventIdentity: "event-identity-1",
            DeviceTargetFingerprint: "plc-fingerprint-1",
            ConfigurationRevisionId: 42,
            SnapshotSha256: new string('a', 64),
            EmergencyFileId: "emg-file-1",
            EmergencyTier: "local-emergency");

        var stored = await store.RecordAsync(evt);
        Assert.Equal(evt.Id, stored.Id);
        var mirrorFile = Path.Combine(emergencyDirectory, "unproven-events", evt.Id + ".json");
        Assert.True(File.Exists(mirrorFile));

        var loaded = Assert.Single(await store.ListAsync());
        Assert.Equal(987654321, loaded.DeviceEventId);
        Assert.Equal("event-identity-1", loaded.EventIdentity);
        Assert.Equal("plc-fingerprint-1", loaded.DeviceTargetFingerprint);
        Assert.Equal(42, loaded.ConfigurationRevisionId);
        Assert.Equal(new string('a', 64), loaded.SnapshotSha256);
        Assert.Equal("emg-file-1", loaded.EmergencyFileId);
        Assert.Equal("local-emergency", loaded.EmergencyTier);

        Assert.True(await store.ResolveAsync(evt.Id, "operator", "已现场核对", "托盘为空", DateTime.Now));
        Assert.Empty(await store.ListAsync());
        var resolved = Assert.Single(await store.ListAsync(includeResolved: true));
        Assert.True(resolved.Resolved);
        Assert.Equal("operator", resolved.ResolvedBy);
    }

    [Fact]
    public async Task Emergency_entry_is_replayed_into_month_db_and_marked_for_manual_review()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var emergencyStore = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier(
                "local-emergency",
                Path.Combine(emergencyWorkspace.Root, "emergency"),
                1024 * 1024, 1024 * 1024, IsNetwork: false)
        ]);
        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
        });

        var request = BuildRequest("SN-P03-REPLAY", "P-P03-REPLAY");
        request.RequiresManualReviewOnPersistence = true;
        var saved = await emergencyStore.SaveAsync(request);

        var runner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            new SpoolReplayOptions { YieldToRealtime = false, MaxEntriesPerRun = 10 },
            diagnostics: null,
            emergencyCache: emergencyStore);
        Assert.Equal(1, await runner.ReplayAllAsync());
        Assert.Empty(await emergencyStore.ListEntriesAsync());
        Assert.Null(await emergencyStore.ReadOneAsync(saved.Id));

        var query = harness.Scope.ServiceProvider.GetRequiredService<ICollectQuery>();
        Assert.True(await query.ExistsCollectAsync(
            request.MonthKey, request.Record.SerialNo, request.Record.StationId, request.Record.TriggerTime));
        var pending = harness.Provider.GetRequiredService<IPendingWriteBackStore>();
        var manual = await pending.ListManualReviewAsync();
        Assert.Contains(manual, x => x.MonthKey == request.MonthKey
                                      && (x.ManualReviewReason?.Contains("人工核对", StringComparison.Ordinal) ?? false));
    }

    [Fact]
    public async Task Recovery_barrier_auto_checks_emergency_entries_and_blocks_until_database_is_available()
    {
        using var successWorkspace = new TempWorkspace();
        var successStore = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier(
                "local-emergency",
                Path.Combine(successWorkspace.Root, "emergency"),
                1024 * 1024, 1024 * 1024, IsNetwork: false)
        ]);
        await using (var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(successStore);
        }))
        {
            var request = BuildRequest("SN-P03-RECOVER", "P-P03-RECOVER");
            request.RequiresManualReviewOnPersistence = true;
            await successStore.SaveAsync(request);

            var barrier = new CollectionRecoveryBarrier(
                harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                new RuntimeStatusHub(),
                NullLogger.Instance);
            var report = await barrier.RunAsync(new AlwaysOkProbe());
            Assert.True(report.IsReady, report.Summary);
            Assert.Contains("应急缓存自动核对 1/1", string.Join("；", report.Steps.Select(step => step.Summary)));
            Assert.Empty(await successStore.ListEntriesAsync());
            var pending = harness.Provider.GetRequiredService<IPendingWriteBackStore>();
            Assert.Contains(await pending.ListManualReviewAsync(),
                x => x.MonthKey == request.MonthKey
                     && x.ManualReviewRequired
                     && (x.ManualReviewReason?.Contains("人工核对", StringComparison.Ordinal) ?? false));
        }

        using var failureWorkspace = new TempWorkspace();
        var failureStore = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier(
                "local-emergency",
                Path.Combine(failureWorkspace.Root, "emergency"),
                1024 * 1024, 1024 * 1024, IsNetwork: false)
        ]);
        await using (var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<ICollectWriter>();
            services.AddSingleton<ICollectWriter>(new AlwaysFailingWriter());
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(failureStore);
        }))
        {
            var request = BuildRequest("SN-P03-RECOVER-FAIL", "P-P03-RECOVER-FAIL");
            request.RequiresManualReviewOnPersistence = true;
            await failureStore.SaveAsync(request);

            var barrier = new CollectionRecoveryBarrier(
                harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                new RuntimeStatusHub(),
                NullLogger.Instance);
            var report = await barrier.RunAsync(new AlwaysOkProbe());
            Assert.False(report.IsReady);
            Assert.Contains("应急缓存中的上一次未完成事件", report.Summary);
            Assert.Contains(report.Steps, step => step.Step == RecoveryStep.LoadPendingConfirmations && !step.Ok);
            Assert.Single(await failureStore.ListEntriesAsync());
        }
    }

    [Fact]
    public async Task Data_gap_report_lists_memory_unproven_and_emergency_items_and_exports_csv()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var emergencyStore = new FileEmergencyCacheStore(
        [
            new EmergencyCacheTier(
                "local-emergency",
                Path.Combine(emergencyWorkspace.Root, "emergency"),
                1024 * 1024, 1024 * 1024, IsNetwork: false)
        ]);
        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.RemoveAll<IMemoryHoldSource>();
            services.AddSingleton<IMemoryHoldSource>(new FakeMemoryHoldSource(
            [
                new MemoryHoldSnapshot(21, "ST021", "SN-P03-MEM", "P-MEM", "202610",
                    new DateTime(2026, 10, 20, 10, 0, 0), new DateTime(2026, 10, 20, 10, 0, 2),
                    "dual_storage_unavailable", 3, true, 123456, "event-mem")
            ]));
        });

        var unprovenStore = harness.Provider.GetRequiredService<IUnprovenDeviceEventStore>();
        await unprovenStore.RecordAsync(new UnprovenDeviceEvent(
            Guid.NewGuid().ToString("N"),
            22,
            "ST022",
            "SN-P03-UNP",
            "P-UNP",
            "202610",
            777,
            false,
            "月库、spool 与应急缓存同时失败",
            new DateTime(2026, 10, 20, 10, 5, 0),
            DateTime.Now,
            EventIdentity: "event-unp",
            SnapshotSha256: new string('b', 64)));

        var emergencyRequest = BuildRequest("SN-P03-EMG", "P-EMG", stationId: 23, stationCode: "ST023");
        emergencyRequest.RequiresManualReviewOnPersistence = true;
        await emergencyStore.SaveAsync(emergencyRequest);

        var reportService = harness.Provider.GetRequiredService<IDataGapReportService>();
        var report = await reportService.BuildAsync();
        Assert.True(report.MemoryOnlyCount >= 1);
        Assert.True(report.UnprovenDeviceEventCount >= 1);
        Assert.True(report.EmergencyCachedCount >= 1);
        Assert.Contains(report.Items, item => item.Category.Contains("内存保护") && item.SerialNo == "SN-P03-MEM");
        Assert.Contains(report.Items, item =>
            item.Category == "无法证明的设备事件"
            && item.SerialNo == "SN-P03-UNP"
            && item.DeviceEventId == 777
            && item.SnapshotSha256 == new string('b', 64)
            && item.Requirement.Contains("PLC 无法保留未确认事件"));
        Assert.Contains(report.Items, item => item.Category == "应急缓存待人工确认" && item.SerialNo == "SN-P03-EMG");
        Assert.Contains("待人工确认数据缺口", report.Summary);

        var csv = await reportService.ExportCsvAsync();
        Assert.Contains("缺口编号,类别,工站ID,工站,流水号", csv);
        Assert.Contains("SN-P03-UNP", csv);
        Assert.Contains("SN-P03-EMG", csv);
        Assert.Contains(new string('b', 64), csv);

        var exportDirectory = Path.Combine(emergencyWorkspace.Root, "gap-reports");
        var path = await reportService.ExportToFileAsync(exportDirectory);
        Assert.True(File.Exists(path));
        var text = await File.ReadAllTextAsync(path);
        Assert.StartsWith("\uFEFF", text);
        Assert.Contains("SN-P03-MEM", text);
    }

    [Fact]
    public async Task Storage_options_support_independent_emergency_disk_network_standby_and_unwritable_spool_degradation()
    {
        using var workspace = new TempWorkspace();
        var root = Path.Combine(workspace.Root, "data");
        Directory.CreateDirectory(root);
        var spoolBlocked = Path.Combine(workspace.Root, "spool-blocked");
        await File.WriteAllTextAsync(spoolBlocked, "file-not-directory");
        var emergencyDirectory = Path.Combine(workspace.Root, "emergency-disk");
        var networkDirectory = Path.Combine(workspace.Root, "network-share");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:SpoolPath"] = spoolBlocked,
                ["Storage:EmergencyCachePath"] = emergencyDirectory,
                ["Storage:EmergencyNetworkPath"] = networkDirectory,
                ["Storage:EmergencyCacheMaxBytes"] = "2097152",
                ["Storage:EmergencyPreallocateBytes"] = "1048576"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataTraceInfrastructure(root, config);
        await using var provider = services.BuildServiceProvider();

        var spool = provider.GetRequiredService<ISpoolStore>();
        Assert.IsType<UnavailableSpoolStore>(spool);
        await Assert.ThrowsAsync<IOException>(() => spool.SaveAsync(BuildRequest("SN-P03-SPOOL", "P-SPOOL")));

        var options = provider.GetRequiredService<StorageCapacityOptions>();
        Assert.True(options.HasEmergencyCache);
        Assert.Equal(2 * 1024 * 1024, options.EmergencyCacheMaxBytes);
        Assert.Equal(1024 * 1024, options.EmergencyPreallocateBytes);

        var emergency = provider.GetRequiredService<IEmergencyCacheStore>();
        Assert.True(emergency.IsConfigured);
        var snapshot = emergency.Describe();
        Assert.Equal(2, snapshot.Tiers.Count);
        Assert.All(snapshot.Tiers, tier => Assert.True(tier.Healthy));
        Assert.Equal(1, snapshot.Tiers.Count(tier => !tier.IsNetwork));
        Assert.Equal(1, snapshot.Tiers.Count(tier => tier.IsNetwork));
        Assert.All(snapshot.Tiers, tier => Assert.Equal(1024 * 1024, tier.PreallocatedBytes));

        var saved = await emergency.SaveAsync(BuildRequest("SN-P03-CONFIG", "P-CONFIG"));
        Assert.Equal("local-emergency", saved.Tier);
        Assert.Single(await emergency.ListEntriesAsync());
    }

    [Fact]
    public async Task Emergency_single_item_failure_does_not_block_independent_sessions_persists_backoff_across_restart_and_recovers()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var tier = new EmergencyCacheTier(
            "local-emergency",
            Path.Combine(emergencyWorkspace.Root, "emergency"),
            1024 * 1024, 1024 * 1024, IsNetwork: false);
        var emergencyStore = new FileEmergencyCacheStore([tier]);

        var failSessionA = true;
        var attempts = new List<string>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 20, 8, 30, 0, TimeSpan.Zero));

        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.RemoveAll<ICollectWriter>();
            services.AddScoped<ICollectWriter>(sp => new InterceptingCollectWriter(
                sp.GetRequiredService<RuntimeStore>(),
                req =>
                {
                    attempts.Add(req.Record.SerialNo);
                    if (failSessionA && req.Record.SerialNo == "SN-A")
                    {
                        return new InvalidDataException("A 条目配方字段校验失败");
                    }

                    return null;
                }));
        });

        var reqA = BuildRequest("SN-A", "P-A", stationId: 10, stationCode: "ST010", triggerTime: new DateTime(2026, 10, 20, 8, 30, 1));
        var reqB = BuildRequest("SN-B", "P-B", stationId: 11, stationCode: "ST011", triggerTime: new DateTime(2026, 10, 20, 8, 30, 2));
        var reqC = BuildRequest("SN-C", "P-C", stationId: 12, stationCode: "ST012", triggerTime: new DateTime(2026, 10, 20, 8, 30, 3));
        var savedA = await emergencyStore.SaveAsync(reqA);
        await emergencyStore.SaveAsync(reqB);
        await emergencyStore.SaveAsync(reqC);

        var options = new SpoolReplayOptions
        {
            YieldToRealtime = false,
            MaxEntriesPerRun = 20,
            EmergencyMaxFailureCount = 5,
            EmergencyBaseBackoffSeconds = 10,
            EmergencyMaxBackoffSeconds = 300
        };
        var runner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            options,
            diagnostics: null,
            emergencyCache: emergencyStore,
            timeProvider: clock);

        // 首轮：A 失败但 B、C 同轮成功入库，A 保留且记录了失败次数/原因/下次重试时间。
        Assert.Equal(2, await runner.ReplayAllAsync());
        Assert.Equal(["SN-A", "SN-B", "SN-C"], attempts);

        var remaining = Assert.Single(await emergencyStore.ListEntriesAsync());
        Assert.Equal(savedA.Id, remaining.Id);
        Assert.Equal(1, remaining.FailureAttempts);
        Assert.Contains("配方字段校验失败", remaining.LastError);
        Assert.Equal(clock.GetUtcNow().AddSeconds(10), remaining.NextAttemptAtUtc);
        Assert.False(remaining.ReplayManualReviewRequired);

        // 积压服务能查到 A 的失败原因。
        using (var scope = harness.Provider.CreateScope())
        {
            var backlog = await scope.ServiceProvider.GetRequiredService<ICollectionBacklogService>().BuildAsync();
            var itemA = Assert.Single(backlog.Items, x => x.SerialNo == "SN-A");
            Assert.Contains("配方字段校验失败", itemA.Reason);
            Assert.Contains("补传失败 1 次", itemA.RepairResult);
        }

        // 模拟进程重启并修复 A；但仅过了 5 秒仍在退避期，重启后的 runner 不得立即重试 A。
        attempts.Clear();
        failSessionA = false;
        clock.Advance(TimeSpan.FromSeconds(5));
        var restartedStore = new FileEmergencyCacheStore([tier]);
        var restartedRunner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            options,
            diagnostics: null,
            emergencyCache: restartedStore,
            timeProvider: clock);

        Assert.Equal(0, await restartedRunner.ReplayAllAsync());
        Assert.Empty(attempts);
        Assert.Single(await restartedStore.ListEntriesAsync());

        // 推进时钟越过退避期后再补传：A 成功入库，三个独立会话各有一条记录。
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(1, await restartedRunner.ReplayAllAsync());
        Assert.Equal(["SN-A"], attempts);
        Assert.Empty(await restartedStore.ListEntriesAsync());

        var query = harness.Scope.ServiceProvider.GetRequiredService<ICollectQuery>();
        Assert.True(await query.ExistsCollectAsync(reqA.MonthKey, "SN-A", reqA.Record.StationId, reqA.Record.TriggerTime));
        Assert.True(await query.ExistsCollectAsync(reqB.MonthKey, "SN-B", reqB.Record.StationId, reqB.Record.TriggerTime));
        Assert.True(await query.ExistsCollectAsync(reqC.MonthKey, "SN-C", reqC.Record.StationId, reqC.Record.TriggerTime));
    }

    [Fact]
    public async Task Emergency_same_session_entries_never_replay_out_of_order_when_earlier_entry_fails()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var tier = new EmergencyCacheTier(
            "local-emergency",
            Path.Combine(emergencyWorkspace.Root, "emergency"),
            1024 * 1024, 1024 * 1024, IsNetwork: false);
        var emergencyStore = new FileEmergencyCacheStore([tier]);

        var failFirstOfSessionA = true;
        var savedOrder = new List<string>();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero));

        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.RemoveAll<ICollectWriter>();
            services.AddScoped<ICollectWriter>(sp => new InterceptingCollectWriter(
                sp.GetRequiredService<RuntimeStore>(),
                req =>
                {
                    if (failFirstOfSessionA && req.Record.SerialNo == "SN-SEQ-A" && req.Record.StationId == 10)
                    {
                        return new InvalidOperationException("工站 10 数据暂时异常");
                    }

                    savedOrder.Add($"{req.Record.SerialNo}@{req.Record.StationId}");
                    return null;
                }));
        });

        // 先在月库建立会话 SN-SEQ-A 的首站，模拟后续工站 10、20 的两条顺序依赖记录进入应急缓存。
        var seedA = BuildRequest("SN-SEQ-A", "P-SEQ-A", stationId: 5, stationCode: "ST005", triggerTime: new DateTime(2026, 10, 20, 9, 0, 0));
        using (var seedScope = harness.Provider.CreateScope())
        {
            await seedScope.ServiceProvider.GetRequiredService<RuntimeStore>().SaveAsync(seedA);
        }

        var sessionIdA = seedA.Record.PalletSessionId;
        var a1 = BuildRequest("SN-SEQ-A", "P-SEQ-A", stationId: 10, stationCode: "ST010", triggerTime: new DateTime(2026, 10, 20, 9, 0, 1));
        a1.UpsertSession!.Id = sessionIdA;
        a1.Record.PalletSessionId = sessionIdA;

        var a2Time = new DateTime(2026, 10, 20, 9, 0, 2);
        var a2 = new CollectSaveRequest
        {
            MonthKey = "202610",
            UpsertSession = new PalletSession
            {
                Id = sessionIdA,
                SerialNo = "SN-SEQ-A",
                PalletCode = "P-SEQ-A",
                StartTime = seedA.Record.TriggerTime,
                EndTime = a2Time.AddSeconds(1),
                Status = SessionStatus.Closed
            },
            CloseSession = true,
            RemoveActiveSession = true,
            Record = new CollectRecord
            {
                PalletSessionId = sessionIdA,
                SerialNo = "SN-SEQ-A",
                PalletCode = "P-SEQ-A",
                StationId = 20,
                StationCode = "ST020",
                TriggerTime = a2Time,
                CompleteTime = a2Time.AddSeconds(1),
                DurationMs = 1000,
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                RecipeCode = "P03"
            },
            RequiresWriteBack = true
        };

        var b1 = BuildRequest("SN-SEQ-B", "P-SEQ-B", stationId: 10, stationCode: "ST010", triggerTime: new DateTime(2026, 10, 20, 9, 0, 3));
        await emergencyStore.SaveAsync(a1);
        await emergencyStore.SaveAsync(a2);
        await emergencyStore.SaveAsync(b1);

        var options = new SpoolReplayOptions
        {
            YieldToRealtime = false,
            MaxEntriesPerRun = 20,
            EmergencyBaseBackoffSeconds = 10
        };
        var runner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            options,
            diagnostics: null,
            emergencyCache: emergencyStore,
            timeProvider: clock);

        // A1 失败：独立会话 B1 正常入库，但同会话 A2 不得越序。
        Assert.Equal(1, await runner.ReplayAllAsync());
        Assert.Equal(["SN-SEQ-B@10"], savedOrder);

        // 重启后 A1 仍在退避期时，A2 依然不得越序。
        var restarted = new FileEmergencyCacheStore([tier]);
        var restartedRunner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            options,
            diagnostics: null,
            emergencyCache: restarted,
            timeProvider: clock);
        Assert.Equal(0, await restartedRunner.ReplayAllAsync());
        Assert.Equal(["SN-SEQ-B@10"], savedOrder);

        // 退避期满并修复 A1 后，A1 先于 A2 按顺序补传完成。
        failFirstOfSessionA = false;
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, await restartedRunner.ReplayAllAsync());
        Assert.Equal(["SN-SEQ-B@10", "SN-SEQ-A@10", "SN-SEQ-A@20"], savedOrder);
        Assert.Empty(await restarted.ListEntriesAsync());
    }

    [Fact]
    public async Task Emergency_entry_escalates_to_manual_review_at_threshold_and_succeeds_after_manual_replay()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var tier = new EmergencyCacheTier(
            "local-emergency",
            Path.Combine(emergencyWorkspace.Root, "emergency"),
            1024 * 1024, 1024 * 1024, IsNetwork: false);
        var emergencyStore = new FileEmergencyCacheStore([tier]);

        var failA = true;
        var attemptCount = 0;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 20, 10, 0, 0, TimeSpan.Zero));

        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.RemoveAll<ICollectWriter>();
            services.AddScoped<ICollectWriter>(sp => new InterceptingCollectWriter(
                sp.GetRequiredService<RuntimeStore>(),
                req =>
                {
                    attemptCount++;
                    return failA ? new InvalidDataException("永久性字段错误") : null;
                }));
        });

        var reqA = BuildRequest("SN-POISON", "P-POISON");
        var saved = await emergencyStore.SaveAsync(reqA);

        var options = new SpoolReplayOptions
        {
            YieldToRealtime = false,
            EmergencyMaxFailureCount = 2,
            EmergencyBaseBackoffSeconds = 5,
            EmergencyMaxBackoffSeconds = 60
        };
        var runner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            options,
            diagnostics: null,
            emergencyCache: emergencyStore,
            timeProvider: clock);

        Assert.Equal(0, await runner.ReplayAllAsync());
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(0, await runner.ReplayAllAsync());

        var entry = Assert.Single(await emergencyStore.ListEntriesAsync());
        Assert.Equal(2, entry.FailureAttempts);
        Assert.True(entry.ReplayManualReviewRequired);
        Assert.Null(entry.NextAttemptAtUtc);

        using (var scope = harness.Provider.CreateScope())
        {
            var backlog = await scope.ServiceProvider.GetRequiredService<ICollectionBacklogService>().BuildAsync();
            var item = Assert.Single(backlog.Items, x => x.SerialNo == "SN-POISON");
            Assert.Equal(CollectionBacklogState.ManualReview, item.State);
            Assert.Contains("已转人工核对", item.RepairResult);
        }

        // 转人工核对后，后台自动循环即使推进时间也不再重复试写，原件仍保留。
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await runner.ReplayAllAsync());
        Assert.Equal(2, attemptCount);
        Assert.Single(await emergencyStore.ListEntriesAsync());

        // 人工修复后单条补传成功并清除原件。
        failA = false;
        var manualResult = await runner.ReplayOneAsync(saved.Id);
        Assert.True(manualResult.Ok, manualResult.Error);
        Assert.Empty(await emergencyStore.ListEntriesAsync());
    }

    [Fact]
    public async Task Emergency_store_unavailable_stops_round_immediately_and_backs_off_without_per_item_retries()
    {
        using var emergencyWorkspace = new TempWorkspace();
        var tier = new EmergencyCacheTier(
            "local-emergency",
            Path.Combine(emergencyWorkspace.Root, "emergency"),
            1024 * 1024, 1024 * 1024, IsNetwork: false);
        var emergencyStore = new FileEmergencyCacheStore([tier]);

        var dbUnavailable = true;
        var attemptCount = 0;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 20, 11, 0, 0, TimeSpan.Zero));

        await using var harness = await CollectHarness.CreateAsync(configureServices: services =>
        {
            services.RemoveAll<IEmergencyCacheStore>();
            services.AddSingleton<IEmergencyCacheStore>(emergencyStore);
            services.RemoveAll<ICollectWriter>();
            services.AddScoped<ICollectWriter>(sp => new InterceptingCollectWriter(
                sp.GetRequiredService<RuntimeStore>(),
                _ =>
                {
                    attemptCount++;
                    return dbUnavailable ? new IOException("runtime database disk offline") : null;
                }));
        });

        await emergencyStore.SaveAsync(BuildRequest("SN-DB-1", "P-DB-1", stationId: 10, triggerTime: new DateTime(2026, 10, 20, 11, 0, 1)));
        await emergencyStore.SaveAsync(BuildRequest("SN-DB-2", "P-DB-2", stationId: 11, triggerTime: new DateTime(2026, 10, 20, 11, 0, 2)));
        await emergencyStore.SaveAsync(BuildRequest("SN-DB-3", "P-DB-3", stationId: 12, triggerTime: new DateTime(2026, 10, 20, 11, 0, 3)));

        var options = new SpoolReplayOptions
        {
            YieldToRealtime = false,
            EmergencyStoreOutageBackoffSeconds = 15,
            EmergencyMaxBackoffSeconds = 300
        };
        var runner = new SpoolReplayRunner(
            harness.Provider.GetRequiredService<IServiceScopeFactory>(),
            harness.Provider.GetRequiredService<ISpoolStore>(),
            NullLogger<SpoolReplayRunner>.Instance,
            options,
            diagnostics: null,
            emergencyCache: emergencyStore,
            timeProvider: clock);

        // 第一条即遭遇库整体不可用：立刻结束本轮，不对第 2、3 条重复试写，也不累加单条毒丸次数。
        Assert.Equal(0, await runner.ReplayAllAsync());
        Assert.Equal(1, attemptCount);
        Assert.All(await emergencyStore.ListEntriesAsync(), e => Assert.Equal(0, e.FailureAttempts));

        // 整体退避期内再次执行，不再试写任何条目。
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await runner.ReplayAllAsync());
        Assert.Equal(1, attemptCount);

        // 退避期满且数据库恢复后，3 条全部补传成功。
        dbUnavailable = false;
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(3, await runner.ReplayAllAsync());
        Assert.Equal(4, attemptCount);
        Assert.Empty(await emergencyStore.ListEntriesAsync());
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private sealed class InterceptingCollectWriter(
        ICollectWriter inner,
        Func<CollectSaveRequest, Exception?> beforeSave) : ICollectWriter
    {
        public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        {
            if (beforeSave(request) is { } ex)
            {
                throw ex;
            }

            return inner.SaveAsync(request, cancellationToken);
        }

        public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => inner.RepairPostCommitStateAsync(request, cancellationToken);

        public Task MarkSessionAbnormalAsync(string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
            => inner.MarkSessionAbnormalAsync(monthKey, sessionId, endTime, cancellationToken);
    }

    private sealed class AlwaysFailingWriter : ICollectWriter
    {
        public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new IOException("runtime database corrupted/unavailable");

        public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new IOException("runtime database corrupted/unavailable");

        public Task MarkSessionAbnormalAsync(string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
            => throw new IOException("runtime database corrupted/unavailable");
    }

    private sealed class QuotaFullSpool : ISpoolStore
    {
        public Task<string> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new IOException("spool disk full or directory unwritable");

        public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);

        public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListPageAsync(int skip, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);

        public Task<bool> HasMonthEntriesAsync(string monthKey, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> HasPendingForStationAsync(int stationId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task DeleteAsync(string fileName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<CollectSaveRequest?> ReadOneAsync(string fileName, CancellationToken cancellationToken = default)
            => Task.FromResult<CollectSaveRequest?>(null);
        public Task<SpoolBacklog> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SpoolBacklog(0, null));
        public Task<IReadOnlyList<SpoolEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SpoolEntry>>([]);
        public Task NoteFailureAsync(string fileName, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeMemoryHoldSource(IReadOnlyList<MemoryHoldSnapshot> items) : IMemoryHoldSource
    {
        public IReadOnlyList<MemoryHoldSnapshot> SnapshotHeldPersistence() => items;
    }

    private sealed class AlwaysOkProbe : IRecoveryPlcProbe
    {
        public Task<RecoveryStepResult> ConfirmCurrentStateAsync(
            AppConfigurationSnapshot snapshot,
            CancellationToken cancellationToken = default)
            => Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "PLC 状态正常"));
    }
}
