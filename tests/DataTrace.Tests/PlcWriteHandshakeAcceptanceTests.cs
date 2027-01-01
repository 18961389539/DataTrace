using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Plc;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Security;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

public sealed class PlcWriteHandshakeAcceptanceTests
{
    private static Station EventStation(int id = 7) => new()
    {
        Id = id,
        Code = "ST1",
        PlcConnectionId = 1,
        TriggerAddress = "D10",
        TriggerValue = 1,
        EventIdAddress = "D9000",
        ConfirmationRequestAddress = "D9010",
        ConfirmationAckAddress = "D9020"
    };

    private static PlcConnection SimulatorConnection(string? extra = null) => new()
    {
        Id = 1,
        Name = "PLC1",
        Brand = PlcBrand.Simulator,
        Host = "127.0.0.1",
        Port = 5000,
        Extra = extra
    };

    [Fact]
    public async Task Unified_guard_rejects_wrong_purpose_target_address_length_value_and_read_only_with_reasons()
    {
        var connection = SimulatorConnection();
        var station = EventStation();
        var fingerprint = ConfirmationTargetFingerprint.Of(connection);
        var targetFingerprint = DeviceTargetFingerprint.Of(connection, station);
        var registry = new PlcWriteGuardRegistry();
        var guard = registry.GetOrCreate(connection, station, PlcWritePurpose.ResultConfirmation, fingerprint);
        var executor = new PlcWriteExecutor(guard);

        var valid = new PlcWriteRequest(
            "collector", connection.Name, station.TriggerAddress, [(ushort)ResultCodes.Success],
            Purpose: PlcWritePurpose.ResultConfirmation,
            ConnectionFingerprint: fingerprint,
            StationId: station.Id,
            StationCode: station.Code,
            Brand: connection.Brand,
            TargetFingerprint: targetFingerprint);
        Assert.True(guard.Validate(valid).Allowed);

        var invalidRequests = new[]
        {
            valid with { ConnectionFingerprint = null },
            valid with { ConnectionFingerprint = "other-fingerprint" },
            valid with { StationId = 99 },
            valid with { StationCode = "OTHER" },
            valid with { Address = "D11" },
            valid with { Words = [(ushort)ResultCodes.Success, (ushort)ResultCodes.Success] },
            valid with { Words = [(ushort)ResultCodes.Trigger] },
            valid with { Actor = "" }
        };

        foreach (var request in invalidRequests)
        {
            var writeCalled = false;
            var result = await executor.ExecuteAsync(request, _ => { writeCalled = true; return Task.CompletedTask; });
            Assert.False(writeCalled);
            Assert.False(result.Success);
            Assert.False(result.Validation.Allowed);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
            var audit = Assert.Single(guard.Audit.Snapshot(), entry => entry.FailureReason == result.Error);
            Assert.Equal(PlcWritePurpose.ResultConfirmation, audit.Purpose);
            Assert.Equal(request.StationId, audit.StationId);
            Assert.NotEmpty(audit.Violations!);
        }

        // 只读连接：即使地址/值都正确也拒绝，并留下可定位原因。
        var readOnlyConnection = SimulatorConnection("""{"writeMode":"readonly"}""");
        var readOnlyGuard = registry.GetOrCreate(readOnlyConnection, station, PlcWritePurpose.ResultConfirmation,
            ConfirmationTargetFingerprint.Of(readOnlyConnection));
        var readOnlyResult = await new PlcWriteExecutor(readOnlyGuard).ExecuteAsync(valid, _ => Task.CompletedTask);
        Assert.False(readOnlyResult.Success);
        Assert.Contains("只读", readOnlyResult.Error);
        Assert.Contains("未授权", readOnlyResult.Error);
        Assert.Contains(readOnlyGuard.Audit.Snapshot(), entry =>
            entry.Purpose == PlcWritePurpose.ResultConfirmation && entry.FailureReason == readOnlyResult.Error);

        // 真实连接默认记录模式：记录本应拒绝但不拦截；显式 enforce 才拦截。
        var realConnection = new PlcConnection
        {
            Id = 2,
            Name = "PLC2",
            Brand = PlcBrand.MitsubishiMc3E,
            Host = "192.168.1.10",
            Port = 5000
        };
        var realFingerprint = ConfirmationTargetFingerprint.Of(realConnection);
        var realGuard = registry.GetOrCreate(realConnection, station, PlcWritePurpose.ResultConfirmation, realFingerprint);
        var realRequest = valid with
        {
            ConnectionName = realConnection.Name,
            ConnectionFingerprint = realFingerprint,
            Brand = realConnection.Brand,
            TargetFingerprint = DeviceTargetFingerprint.Of(realConnection, station)
        };
        var recorded = realGuard.Validate(realRequest with { Words = [(ushort)ResultCodes.Trigger] });
        Assert.True(recorded.Allowed);
        Assert.True(recorded.WouldReject);
        Assert.Equal(PlcWriteEnforcementMode.RecordOnly, recorded.Enforcement);

        var enforcedConnection = new PlcConnection
        {
            Id = 2,
            Name = "PLC2",
            Brand = PlcBrand.MitsubishiMc3E,
            Host = "192.168.1.10",
            Port = 5000,
            Extra = """{"writeMode":"enforce"}"""
        };
        var enforcedGuard = registry.GetOrCreate(enforcedConnection, station, PlcWritePurpose.ResultConfirmation,
            ConfirmationTargetFingerprint.Of(enforcedConnection));
        var enforced = enforcedGuard.Validate(realRequest with
        {
            Words = [(ushort)ResultCodes.Trigger],
            ConnectionFingerprint = ConfirmationTargetFingerprint.Of(enforcedConnection),
            TargetFingerprint = DeviceTargetFingerprint.Of(enforcedConnection, station)
        });
        Assert.False(enforced.Allowed);
    }

    [Fact]
    public async Task Confirmation_timeout_reports_device_result_unknown_and_retains_request_and_readback()
    {
        var station = EventStation();
        await using var memory = new InMemoryPlcDriver();
        await memory.ConnectAsync();
        var driver = new TestProtocolDriver(memory, station) { HangAckReadAfterWrite = true };
        driver.SetEvent(100, ack: null);
        await using var queue = new PlcRequestQueue(driver);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        var result = await DeviceEventProtocol.ConfirmDetailedAsync(
            queue, station, 100, ResultCodes.Success, timeout.Token);

        Assert.Equal(DeviceConfirmationOutcomeKind.ResultUnknown, result.Kind);
        Assert.False(result.Ok);
        Assert.Contains("设备结果未知", result.Error);
        Assert.Equal(DeviceEventProtocol.Request(100, ResultCodes.Success), result.RequestWords);
        Assert.NotNull(result.AckWords);
        Assert.Contains("原请求", result.Error);
        Assert.Contains("读回", result.Error);
        Assert.Equal(1, driver.RequestWrites);
    }

    [Fact]
    public async Task Write_success_with_lost_ack_keeps_pending_and_next_event_registers_are_not_overwritten()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        ConfigureEventProtocol(station);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-LOST", new SimulatedCycleOptions { Random = new Random(7) });
        var driver = new TestProtocolDriver(harness.Simulator, station) { HideNextAckRead = true };
        driver.SetEvent(55);
        await using var queue = new PlcRequestQueue(driver, ownsDriver: false);

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, queue, CancellationToken.None);

        Assert.Equal(1, driver.RequestWrites);
        var pendingStore = harness.Provider.GetRequiredService<IPendingWriteBackStore>();
        var pending = await pendingStore.FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(pending);
        Assert.Equal(55, pending!.DeviceEventId);
        Assert.False(pending.ManualReviewRequired);
        var status = harness.StatusHub.Stations.Single(x => x.StationId == station.Id);
        Assert.False(status.LastWriteBackOk);

        // PLC 已处理 A 的请求并持久回执；设备随后进入 B，B 的触发/请求块不得被 A 的旧结果覆盖。
        var bTrigger = (ushort)ResultCodes.Trigger;
        var bRequestMarker = new ushort[] { 0xBEEF, 0, 0, 0, 0 };
        driver.SetEvent(56);
        harness.Simulator.SetWord(station.TriggerAddress, bTrigger);
        harness.Simulator.SetWords(station.ConfirmationRequestAddress, bRequestMarker);

        var retried = await harness.Pipeline.RetryPendingConfirmationAsync(
            station, harness.Plc, harness.Snapshot, queue, pending, CancellationToken.None);

        Assert.True(retried);
        Assert.Equal(1, driver.RequestWrites);
        Assert.Equal(bTrigger, harness.Simulator.GetWord(station.TriggerAddress));
        Assert.Equal(bRequestMarker, await harness.Simulator.ReadWordsAsync(
            Parse(harness.Simulator, station.ConfirmationRequestAddress), 5));
        Assert.Null(await pendingStore.FindOldestUnconfirmedAsync(station.Id));
    }

    [Fact]
    public async Task Event_jump_from_A_to_B_stops_old_request_before_write_and_keeps_B_registers()
    {
        var station = EventStation();
        await using var memory = new InMemoryPlcDriver();
        await memory.ConnectAsync();
        var driver = new TestProtocolDriver(memory, station)
        {
            SwitchEventOnIdentityRead = 2,
            SwitchToEvent = 200
        };
        driver.SetEvent(100);
        var bTrigger = (ushort)ResultCodes.Trigger;
        memory.SetWord(station.TriggerAddress, bTrigger);
        var bAck = DeviceEventProtocol.Request(200, ResultCodes.QualityRejected);
        memory.SetWords(station.ConfirmationAckAddress, bAck);
        await using var queue = new PlcRequestQueue(driver);

        var result = await DeviceEventProtocol.ConfirmDetailedAsync(
            queue, station, 100, ResultCodes.Success, CancellationToken.None);

        Assert.Equal(DeviceConfirmationOutcomeKind.EventChanged, result.Kind);
        Assert.False(result.Ok);
        Assert.Contains("事件号", result.Error);
        Assert.Contains("停止旧请求", result.Error);
        Assert.Equal(0, driver.RequestWrites);
        Assert.Equal(bTrigger, memory.GetWord(station.TriggerAddress));
        Assert.Equal(bAck, await memory.ReadWordsAsync(Parse(memory, station.ConfirmationAckAddress), 5));
        Assert.Equal(DeviceEventProtocol.Request(100, ResultCodes.Success), result.RequestWords);
    }

    [Fact]
    public async Task Pipeline_event_jump_marks_pending_for_manual_review_and_never_writes_B()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        ConfigureEventProtocol(station);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-JUMP", new SimulatedCycleOptions { Random = new Random(7) });
        var driver = new TestProtocolDriver(harness.Simulator, station)
        {
            SwitchEventOnIdentityRead = 3,
            SwitchToEvent = 201
        };
        driver.SetEvent(101);
        await using var queue = new PlcRequestQueue(driver, ownsDriver: false);

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, queue, CancellationToken.None);

        Assert.Equal(0, driver.RequestWrites);
        Assert.Equal((ushort)ResultCodes.Trigger, harness.Simulator.GetWord(station.TriggerAddress));
        var pending = await harness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(pending);
        Assert.True(pending!.ManualReviewRequired);
        Assert.Contains("事件号已变化", pending.ManualReviewReason);
        Assert.Contains("原请求", pending.ManualReviewReason);
        Assert.Contains("读回", pending.ManualReviewReason);
        var status = harness.StatusHub.Stations.Single(x => x.StationId == station.Id);
        Assert.False(status.LastWriteBackOk);
        Assert.Contains("事件号", status.LastError);
    }

    [Fact]
    public async Task Ack_code_mismatch_is_reported_with_request_and_readback_and_not_retried()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        ConfigureEventProtocol(station);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-ACKMISMATCH", new SimulatedCycleOptions { Random = new Random(7) });
        var driver = new TestProtocolDriver(harness.Simulator, station) { AckWithWrongResultCode = true };
        driver.SetEvent(300);
        await using var queue = new PlcRequestQueue(driver, ownsDriver: false);

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, queue, CancellationToken.None);

        Assert.Equal(1, driver.RequestWrites);
        var pending = await harness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(pending);
        Assert.True(pending!.ManualReviewRequired);
        Assert.Contains("回执码不一致", pending.ManualReviewReason);
        Assert.Contains("原请求", pending.ManualReviewReason);
        Assert.Contains("读回", pending.ManualReviewReason);
        var status = harness.StatusHub.Stations.Single(x => x.StationId == station.Id);
        Assert.False(status.LastWriteBackOk);
        Assert.Contains("回执码不一致", status.LastError);
    }

    [Fact]
    public async Task Modified_plc_target_is_rejected_before_any_write_and_reason_is_located()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        ConfigureEventProtocol(station);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-TARGET", new SimulatedCycleOptions { Random = new Random(7) });
        var driver = new TestProtocolDriver(harness.Simulator, station) { AcceptRequests = false };
        driver.SetEvent(400);
        await using var queue = new PlcRequestQueue(driver, ownsDriver: false);
        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, queue, CancellationToken.None);
        var pending = await harness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(pending);
        var writesBefore = driver.RequestWrites;

        harness.Plc.Host = "changed.example";
        var retried = await harness.Pipeline.RetryPendingConfirmationAsync(
            station, harness.Plc, harness.Snapshot, queue, pending!, CancellationToken.None);

        Assert.False(retried);
        Assert.Equal(writesBefore, driver.RequestWrites);
        var blocked = await harness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(blocked);
        Assert.True(blocked!.ManualReviewRequired);
        Assert.Contains("目标", blocked.ManualReviewReason);
        Assert.Contains("指纹", blocked.ManualReviewReason);
    }

    [Fact]
    public async Task Guard_rejects_modified_connection_fingerprint_in_conditional_confirmation_with_audit()
    {
        var connection = SimulatorConnection();
        var station = EventStation();
        var fingerprint = ConfirmationTargetFingerprint.Of(connection);
        var guard = new PlcWriteGuardRegistry().GetOrCreate(connection, station, PlcWritePurpose.ConditionalConfirmation, fingerprint);
        await using var memory = new InMemoryPlcDriver();
        await memory.ConnectAsync();
        var driver = new TestProtocolDriver(memory, station);
        driver.SetEvent(500);
        await using var queue = new PlcRequestQueue(driver);

        var result = await DeviceEventProtocol.ConfirmDetailedAsync(
            queue, station, 500, ResultCodes.Success, CancellationToken.None,
            guard: guard,
            connectionFingerprint: "modified-fingerprint",
            stationId: station.Id,
            stationCode: station.Code,
            brand: connection.Brand,
            purpose: PlcWritePurpose.ConditionalConfirmation,
            targetFingerprint: DeviceTargetFingerprint.Of(connection, station));

        Assert.Equal(DeviceConfirmationOutcomeKind.Rejected, result.Kind);
        Assert.Contains("写入被拒绝", result.Error);
        Assert.Contains("连接指纹", result.Error);
        Assert.Equal(0, driver.RequestWrites);
        var audit = Assert.Single(guard.Audit.Snapshot());
        Assert.Equal(PlcWritePurpose.ConditionalConfirmation, audit.Purpose);
        Assert.Contains(audit.Violations!, violation => violation.Contains("连接指纹"));
    }

    [Fact]
    public async Task Read_only_connection_blocks_pipeline_write_heartbeat_and_manual_recovery()
    {
        // 采集结果确认：只读连接不写触发字，留证进入人工核对并留下拒绝原因。
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        harness.Plc.Extra = """{"writeMode":"readonly"}""";
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-RO", new SimulatedCycleOptions { Random = new Random(7) });
        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, harness.Queue, CancellationToken.None);

        Assert.Equal((ushort)ResultCodes.Trigger, harness.Simulator.GetWord(station.TriggerAddress));
        var pending = await harness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(pending);
        Assert.True(pending!.ManualReviewRequired);
        Assert.Contains("只读", pending.ManualReviewReason);
        Assert.Contains(harness.Pipeline.WriteAudit.Snapshot(),
            entry => entry.Purpose == PlcWritePurpose.ResultConfirmation && entry.FailureReason!.Contains("只读"));

        // 心跳：同一个只读策略拒绝写入并给出原因。
        var heartbeatConnection = SimulatorConnection("""{"writeMode":"readonly"}""");
        heartbeatConnection.Heartbeat = new HeartbeatSettings { Address = "D500", Enabled = true };
        var heartbeatGuard = new PlcWriteGuardRegistry().GetOrCreate(
            heartbeatConnection, null, PlcWritePurpose.Heartbeat, ConfirmationTargetFingerprint.Of(heartbeatConnection), "D500");
        var heartbeatRequest = new PlcWriteRequest(
            "collector", heartbeatConnection.Name, "D500", [1],
            Purpose: PlcWritePurpose.Heartbeat,
            ConnectionFingerprint: ConfirmationTargetFingerprint.Of(heartbeatConnection),
            Brand: heartbeatConnection.Brand);
        var heartbeatValidation = heartbeatGuard.Validate(heartbeatRequest);
        Assert.False(heartbeatValidation.Allowed);
        Assert.Contains("只读", heartbeatValidation.FirstViolation);

        // 人工恢复：只读连接拒绝人工恢复写入，留证保持阻塞。
        await using var recoveryHarness = await CollectHarness.CreateAsync();
        var recoveryStation = recoveryHarness.Station(0);
        recoveryHarness.Plc.Extra = """{"writeMode":"readonly"}""";
        await recoveryHarness.ConfigRepository.SavePlcConnectionAsync(recoveryHarness.Plc);
        await recoveryHarness.RefreshSnapshotAsync();
        SimulatorScenario.LoadStationCycle(recoveryHarness.Simulator, recoveryHarness.Plc, recoveryStation, "P-RO2", new SimulatedCycleOptions { Random = new Random(7) });
        await recoveryHarness.Pipeline.ExecuteAsync(recoveryStation, recoveryHarness.Plc, recoveryHarness.Snapshot, recoveryHarness.Queue, CancellationToken.None);
        var recoveryPending = await recoveryHarness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(recoveryStation.Id);
        Assert.NotNull(recoveryPending);
        var service = new ConfirmationRecoveryService(
            recoveryHarness.Provider.GetRequiredService<IPendingWriteBackStore>(),
            new AllowAllAuthorizer(),
            recoveryHarness.ConfigRepository,
            new FixedQueues(recoveryHarness.Plc.Id, recoveryHarness.Queue),
            recoveryHarness.Provider.GetRequiredService<IDataMaintenanceBarrier>(),
            recoveryHarness.StatusHub);
        var resolution = await service.ResolveAsync(
            recoveryPending!.MonthKey, recoveryPending.Id, "engineer", "核对", "现场记录",
            PendingConfirmationResolutionMode.SameEventConfirmed);
        Assert.False(resolution.Resolved);
        Assert.Contains("只读", resolution.Error);
        Assert.Contains(service.WriteAudit.Snapshot(),
            entry => entry.Purpose == PlcWritePurpose.ManualRecovery && entry.FailureReason!.Contains("只读"));
        Assert.Equal((ushort)ResultCodes.Trigger, recoveryHarness.Simulator.GetWord(recoveryStation.TriggerAddress));
    }

    [Fact]
    public async Task Plc_target_change_during_acquisition_blocks_result_write_and_audits_reason()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "P-MUTATE", new SimulatedCycleOptions { Random = new Random(7) });
        var mutated = false;
        var driver = new MutatingDriver(harness.Simulator, () =>
        {
            if (mutated)
            {
                return;
            }

            mutated = true;
            harness.Plc.Host = "changed.example";
        });
        await using var queue = new PlcRequestQueue(driver, ownsDriver: false);

        await harness.Pipeline.ExecuteAsync(station, harness.Plc, harness.Snapshot, queue, CancellationToken.None);

        Assert.True(mutated);
        Assert.Equal((ushort)ResultCodes.Trigger, harness.Simulator.GetWord(station.TriggerAddress));
        var pending = await harness.Provider.GetRequiredService<IPendingWriteBackStore>()
            .FindOldestUnconfirmedAsync(station.Id);
        Assert.NotNull(pending);
        Assert.True(pending!.ManualReviewRequired);
        Assert.Contains("连接指纹", pending.ManualReviewReason);
        Assert.Contains(harness.Pipeline.WriteAudit.Snapshot(), entry =>
            entry.Purpose == PlcWritePurpose.ResultConfirmation
            && entry.Violations is not null
            && entry.Violations.Any(violation => violation.Contains("连接指纹")));
    }

    [Fact]
    public void Handshake_contract_table_declares_latch_clear_increment_restart_and_spool_confirmation()
    {
        var station = EventStation();
        foreach (var brand in Enum.GetValues<PlcBrand>())
        {
            foreach (var protocol in Enum.GetValues<PlcHandshakeProtocol>())
            {
                var contract = PlcHandshakeContractTable.For(brand, protocol);
                Assert.Equal(brand, contract.Brand);
                Assert.Equal(protocol, contract.Protocol);
                Assert.True(contract.LatchesTrigger);
                Assert.False(contract.RestartResetsEventId);
                Assert.NotEmpty(contract.TriggerClearRule);
                Assert.NotEmpty(contract.EventIdIncrementRule);
                Assert.Empty(PlcHandshakeContractTable.Validate(contract));
                Assert.Contains("锁存触发", PlcHandshakeContractTable.Describe(brand, station));
                Assert.Contains("补传允许响应码", PlcHandshakeContractTable.Describe(brand, station));
            }
        }

        Assert.Equal(ResultCodes.Success, PlcHandshakeContractTable.ResolveSpoolResultCode(PlcBrand.Simulator, station, ResultCodes.Success));
        var hardware = PlcHandshakeContractTable.For(PlcBrand.MitsubishiMc3E, station);
        Assert.False(hardware.ProcessConfirmed);
        Assert.Equal(ResultCodes.DatabaseWriteFailed,
            PlcHandshakeContractTable.ResolveSpoolResultCode(PlcBrand.MitsubishiMc3E, station, ResultCodes.Success));

        var confirmed = hardware with
        {
            ProcessConfirmed = true,
            SpoolAllowedResultCodes = new HashSet<short> { ResultCodes.Success, ResultCodes.QualityRejected }
        };
        Assert.Equal(ResultCodes.Success, PlcHandshakeContractTable.ResolveSpoolResultCode(confirmed, ResultCodes.Success));
        Assert.Equal(ResultCodes.DatabaseWriteFailed, confirmed.SpoolFallbackResultCode);
        Assert.Equal(ResultCodes.DatabaseWriteFailed,
            PlcHandshakeContractTable.ResolveSpoolResultCode(confirmed, ResultCodes.PlcReadFailed));
    }

    private static void ConfigureEventProtocol(Station station)
    {
        station.EventIdAddress = "D9000";
        station.ConfirmationRequestAddress = "D9010";
        station.ConfirmationAckAddress = "D9020";
    }

    private static PlcAddress Parse(IPlcDriver driver, string text)
    {
        Assert.True(driver.TryParseAddress(text, out var address));
        return address;
    }

    private sealed class TestProtocolDriver : IPlcDriver
    {
        private readonly InMemoryPlcDriver memory;
        private readonly Station station;
        private int _identityReads;

        public TestProtocolDriver(InMemoryPlcDriver memory, Station station)
        {
            this.memory = memory;
            this.station = station;
            memory.AutomaticConfirmation = false;
        }

        public bool AcceptRequests { get; set; } = true;
        public bool HideNextAckRead { get; set; }
        public bool AckWithWrongResultCode { get; set; }
        public bool HangAckReadAfterWrite { get; set; }
        public int? SwitchEventOnIdentityRead { get; set; }
        public long? SwitchToEvent { get; set; }
        public int RequestWrites { get; private set; }
        public int AcceptedCount { get; private set; }

        public PlcBrand Brand => memory.Brand;
        public PlcCapabilities Capabilities => memory.Capabilities;
        public bool IsConnected => memory.IsConnected;

        public void SetEvent(long eventId, ushort[]? ack = null)
        {
            memory.SetWords(station.EventIdAddress, DeviceEventProtocol.Request(eventId, 0)[..4]);
            memory.SetWord(station.TriggerAddress, (ushort)station.TriggerValue);
            if (ack is not null)
            {
                memory.SetWords(station.ConfirmationAckAddress, ack);
            }
        }

        public bool TryParseAddress(string text, out PlcAddress address) => memory.TryParseAddress(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => memory.ConnectAsync(cancellationToken);

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => memory.DisconnectAsync(cancellationToken);

        public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            if (string.Equals(start.Original, station.EventIdAddress, StringComparison.OrdinalIgnoreCase))
            {
                _identityReads++;
                if (SwitchEventOnIdentityRead == _identityReads && SwitchToEvent is { } next)
                {
                    memory.SetWords(station.EventIdAddress, DeviceEventProtocol.Request(next, 0)[..4]);
                }
            }

            if (string.Equals(start.Original, station.ConfirmationAckAddress, StringComparison.OrdinalIgnoreCase))
            {
                if (HangAckReadAfterWrite && RequestWrites > 0)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }

                if (HideNextAckRead && RequestWrites > 0)
                {
                    HideNextAckRead = false;
                    return new ushort[wordCount];
                }
            }

            return await memory.ReadWordsAsync(start, wordCount, cancellationToken).ConfigureAwait(false);
        }

        public async Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        {
            await memory.WriteWordsAsync(start, words, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(start.Original, station.ConfirmationRequestAddress, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            RequestWrites++;
            var currentEvent = await memory.ReadWordsAsync(Parse(memory, station.EventIdAddress), 4).ConfigureAwait(false);
            if (!AcceptRequests || !words.Take(4).SequenceEqual(currentEvent))
            {
                return;
            }

            var ack = (ushort[])words.Clone();
            if (AckWithWrongResultCode)
            {
                ack[4] = unchecked((ushort)ResultCodes.QualityRejected);
            }

            memory.SetWords(station.ConfirmationAckAddress, ack);
            memory.SetWord(station.TriggerAddress, ack[4]);
            AcceptedCount++;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MutatingDriver(IPlcDriver inner, Action onFirstRead) : IPlcDriver
    {
        private bool _mutated;

        public PlcBrand Brand => inner.Brand;
        public PlcCapabilities Capabilities => inner.Capabilities;
        public bool IsConnected => inner.IsConnected;
        public bool TryParseAddress(string text, out PlcAddress address) => inner.TryParseAddress(text, out address);
        public Task ConnectAsync(CancellationToken cancellationToken = default) => inner.ConnectAsync(cancellationToken);
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => inner.DisconnectAsync(cancellationToken);

        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            if (!_mutated)
            {
                _mutated = true;
                onFirstRead();
            }

            return inner.ReadWordsAsync(start, wordCount, cancellationToken);
        }

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
            => inner.WriteWordsAsync(start, words, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AllowAllAuthorizer : IConfigurationAuthorizer
    {
        public Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthorizeRoleAsync(string actor, IReadOnlyCollection<string> allowedRoles, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AuthorizeCurrentRoleAsync(IReadOnlyCollection<string> allowedRoles, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FixedQueues(int id, PlcRequestQueue queue) : IPlcQueueAccess
    {
        public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue result, out string? reason)
        {
            result = queue;
            reason = plcConnectionId == id ? null : "Unavailable";
            return plcConnectionId == id;
        }
    }
}
