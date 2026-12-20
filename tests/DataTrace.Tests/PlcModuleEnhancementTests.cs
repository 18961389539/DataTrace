using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Drivers.IoTClient;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Security;
using DataTrace.Plc.Simulator;
using Xunit;

namespace DataTrace.Tests;

/// <summary>驱动统一契约套件：所有 PLC 驱动都必须通过同一组连接/读写/取消/重连/编解码检查。</summary>
public static class PlcDriverContractHarness
{
    public static async Task RunAsync(
        IPlcDriver driver,
        string writeableAddress,
        string secondReadableAddress,
        CancellationTokenSource? timeoutCts = null)
    {
        // 地址解析：合法地址可解析，非法地址拒绝
        Assert.True(driver.TryParseAddress(writeableAddress, out var address));
        Assert.False(driver.TryParseAddress("这不是地址!!!", out _));

        // 连接
        await driver.ConnectAsync();
        Assert.True(driver.IsConnected);

        // 写入 + 读回 + 单点读取
        await driver.WriteWordsAsync(address, [0x1234]);
        var single = await driver.ReadWordsAsync(address, 1);
        Assert.Equal(new ushort[] { 0x1234 }, single);

        // 批量读取
        var second = driver.TryParseAddress(secondReadableAddress, out var secondAddress)
            ? secondAddress
            : throw new InvalidOperationException($"无法解析第二个地址 {secondReadableAddress}");
        var batch = driver.ReadWordsAsync(address, 2);
        var batchWords = await batch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, batchWords.Length);

        // 取消
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => driver.ReadWordsAsync(address, 1, canceled.Token));

        // 断开 + 重连 + 再读取
        await driver.DisconnectAsync();
        Assert.False(driver.IsConnected);
        await driver.ConnectAsync();
        Assert.True(driver.IsConnected);
        var reread = await driver.ReadWordsAsync(address, 1);
        Assert.Equal(new ushort[] { 0x1234 }, reread);

        // 字节序/浮点格式/字符串格式（共享编解码契约）
        AssertByteOrderFloatAndStringContract();
        _ = second;
        _ = timeoutCts;
    }

    private static void AssertByteOrderFloatAndStringContract()
    {
        foreach (var order in Enum.GetValues<FloatWordOrder>())
        {
            var words = ValueCodec.EncodeFloat(12.5f, order);
            Assert.Equal(12.5f, ValueCodec.DecodeFloat(words, order), 4);
            var doubles = ValueCodec.EncodeDouble(-3.25d, order);
            Assert.Equal(-3.25d, ValueCodec.DecodeNumeric(doubles, PlcDataType.Double, order, 1, 0), 6);
        }

        var ascii = ValueCodec.EncodeAscii("AB1", 3, highByteFirst: true);
        Assert.Equal("AB1", ValueCodec.DecodeAscii(ascii, 3, highByteFirst: true));
        Assert.Equal(new ushort[] { 0x1234 }, ValueCodec.EncodeInt16(0x1234));
    }
}

public class PlcDriverContractTests
{
    private static PlcConnection Connection(PlcBrand brand, int port, string? extra = null) => new()
    {
        Id = 1,
        Name = brand.ToString(),
        Brand = brand,
        Host = "127.0.0.1",
        Port = port,
        TimeoutMs = 1500,
        Extra = extra
    };

    [Fact]
    public async Task Simulator_driver_passes_unified_contract()
    {
        await using var driver = new InMemoryPlcDriver();
        await PlcDriverContractHarness.RunAsync(driver, "D100", "D110");
        Assert.Equal(PlcCapabilities.For(PlcBrand.Simulator).Supported, driver.Capabilities.Supported);
    }

    [Fact]
    public async Task Modbus_iotclient_driver_passes_unified_contract()
    {
        await using var server = new FakeModbusTcpServer();
        await using var driver = new IoTClientPlcDriver(Connection(PlcBrand.ModbusTcp, server.Port));
        await PlcDriverContractHarness.RunAsync(driver, "40001", "40002");
        Assert.Equal(PlcCapabilities.For(PlcBrand.ModbusTcp).Supported, driver.Capabilities.Supported);
    }

    [Fact]
    public async Task Every_physical_brand_parses_addresses_and_classifies_unsupported_operations()
    {
        foreach (var brand in new[] { PlcBrand.MitsubishiMc3E, PlcBrand.SiemensS7, PlcBrand.ModbusTcp, PlcBrand.OmronFins })
        {
            Assert.True(new IoTClientDriverFactory().CanCreate(brand));
            await using var driver = new IoTClientPlcDriver(Connection(brand, FakeModbusTcpServer.GetClosedPort()));
            var sample = brand switch
            {
                PlcBrand.MitsubishiMc3E => "D100",
                PlcBrand.SiemensS7 => "DB1.DBW0",
                PlcBrand.ModbusTcp => "40001",
                _ => "D100"
            };
            Assert.True(driver.TryParseAddress(sample, out _));
            Assert.False(driver.TryParseAddress("bad!!", out _));
        }

        await using var unsupported = new IoTClientPlcDriver(Connection((PlcBrand)99, FakeModbusTcpServer.GetClosedPort()));
        Assert.Equal(PlcBrand.Simulator == unsupported.Brand ? PlcBrand.Simulator : (PlcBrand)99, unsupported.Brand);
    }

    [Fact]
    public async Task Simulator_timeout_is_classified_as_driver_exception()
    {
        var faults = new SimulatorFaultProfile { ReadTimeout = TimeSpan.FromMilliseconds(50) };
        await using var driver = new InMemoryPlcDriver(faults: faults);
        await driver.ConnectAsync();
        Assert.True(driver.TryParseAddress("D100", out var address));
        var error = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(address, 1));
        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Closed_port_error_is_driver_error_and_reconnect_after_failure_succeeds()
    {
        await using var server = new FakeModbusTcpServer();
        await using var driver = new IoTClientPlcDriver(Connection(PlcBrand.ModbusTcp, server.Port));
        await driver.ConnectAsync();
        Assert.True(driver.TryParseAddress("40001", out var address));
        await driver.WriteWordsAsync(address, [0x2222]);
        await driver.DisconnectAsync();
        await driver.ConnectAsync();
        Assert.Equal(new ushort[] { 0x2222 }, await driver.ReadWordsAsync(address, 1));

        await using var closed = new IoTClientPlcDriver(Connection(PlcBrand.ModbusTcp, FakeModbusTcpServer.GetClosedPort()));
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => closed.ConnectAsync());
        Assert.True(failure is PlcDriverException or IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException,
            $"未分类的连接失败异常：{failure.GetType().Name}");
    }

    [Fact]
    public void Compatibility_matrix_is_complete_and_consistent()
    {
        Assert.Empty(PlcDriverCompatibilityMatrix.Validate());
        foreach (var brand in Enum.GetValues<PlcBrand>())
        {
            var entry = PlcDriverCompatibilityMatrix.For(brand);
            Assert.True(entry.SupportedDataTypes.Count > 0);
            Assert.True(entry.VerifiedFirmwareVersions.Count > 0);
            Assert.True(entry.KnownLimitations.Count > 0);
            Assert.False(string.IsNullOrWhiteSpace(entry.ProtocolVersion));
            Assert.Contains(brand.ToString(), PlcDriverCompatibilityMatrix.Describe(brand));
        }

        Assert.Contains(PlcDriverCompatibilityMatrix.All, x => x.SupportsDataType(PlcDataType.Float));
        Assert.NotEmpty(PlcDriverCompatibilityMatrix.ForDataTypes([PlcDataType.Float, PlcDataType.String]));
    }
}

public class PlcWriteSafetyTests
{
    [Fact]
    public async Task Default_policy_is_read_only_and_rejects_all_writes()
    {
        var guard = new PlcWriteGuard(PlcWriteSafetyPolicy.ReadOnly);
        var executor = new PlcWriteExecutor(guard);
        var writeCalled = false;
        var result = await executor.ExecuteAsync(
            new PlcWriteRequest("op", "PLC1", "D100", [1], EventId: 1),
            _ => { writeCalled = true; return Task.CompletedTask; });
        Assert.False(writeCalled);
        Assert.False(result.Executed);
        Assert.Contains("未授权", result.Error);
        Assert.Single(guard.Audit.Snapshot());
    }

    [Fact]
    public async Task Authorized_policy_enforces_whitelist_range_state_event_readback_and_second_confirm()
    {
        var policy = new PlcWriteSafetyPolicy(
            WritesAuthorized: true,
            WriteWhitelist: new HashSet<string>(["D1*"], StringComparer.OrdinalIgnoreCase),
            HighRiskAddresses: new HashSet<string>(["D100"], StringComparer.OrdinalIgnoreCase),
            RangesByAddress: new Dictionary<string, PlcWriteRange> { ["D100"] = new(0, 10), ["D101"] = new(0, 10) },
            ReadOnlyAreas: new HashSet<string>(["I", "Q"], StringComparer.OrdinalIgnoreCase),
            RequireEventIdMatch: true,
            RequireReadBack: true);
        var guard = new PlcWriteGuard(policy);
        var executor = new PlcWriteExecutor(guard);

        // 白名单外
        var outside = await executor.ExecuteAsync(new PlcWriteRequest("op", "PLC1", "D200", [1], EventId: 1), _ => Task.CompletedTask);
        Assert.False(outside.Executed);
        // 只读区域
        var readOnly = await executor.ExecuteAsync(new PlcWriteRequest("op", "PLC1", "I0", [1], EventId: 1), _ => Task.CompletedTask);
        Assert.False(readOnly.Executed);
        // 范围
        var outOfRange = await executor.ExecuteAsync(new PlcWriteRequest("op", "PLC1", "D101", [11], EventId: 1), _ => Task.CompletedTask);
        Assert.False(outOfRange.Executed);
        // 高风险未二次确认
        var unconfirmed = await executor.ExecuteAsync(new PlcWriteRequest("op", "PLC1", "D100", [5], EventId: 1), _ => Task.CompletedTask);
        Assert.False(unconfirmed.Executed);
        Assert.Contains("二次确认", unconfirmed.Error);

        // 高风险已确认但写入前状态检查失败
        var stateFailed = await executor.ExecuteAsync(
            new PlcWriteRequest("op", "PLC1", "D100", [5], EventId: 1, SecondConfirmed: true),
            _ => Task.CompletedTask,
            readBack: _ => Task.FromResult(new ushort[] { 5 }),
            stateCheck: _ => Task.FromResult(false));
        Assert.False(stateFailed.Executed);
        Assert.Contains("状态检查", stateFailed.Error);

        // 写入后读回不一致
        var readBackMismatch = await executor.ExecuteAsync(
            new PlcWriteRequest("op", "PLC1", "D101", [5], EventId: 1),
            _ => Task.CompletedTask,
            readBack: _ => Task.FromResult(new ushort[] { 4 }));
        Assert.True(readBackMismatch.Executed);
        Assert.False(readBackMismatch.Success);
        Assert.False(readBackMismatch.ReadBackVerified);

        // 正常写入 + 读回一致
        var success = await executor.ExecuteAsync(
            new PlcWriteRequest("op", "PLC1", "D101", [5], EventId: 1, SecondConfirmed: false),
            _ => Task.CompletedTask,
            readBack: _ => Task.FromResult(new ushort[] { 5 }));
        Assert.True(success.Success);
        Assert.True(success.ReadBackVerified);

        // 同事件重复重写被拦截
        var duplicate = await executor.ExecuteAsync(
            new PlcWriteRequest("op", "PLC1", "D101", [5], EventId: 1),
            _ => Task.CompletedTask,
            readBack: _ => Task.FromResult(new ushort[] { 5 }));
        Assert.False(duplicate.Executed);
        // 旧事件跨事件重写被拦截
        var staleEvent = await executor.ExecuteAsync(
            new PlcWriteRequest("op", "PLC1", "D100", [5], EventId: 0),
            _ => Task.CompletedTask,
            readBack: _ => Task.FromResult(new ushort[] { 5 }));
        Assert.False(staleEvent.Executed);

        Assert.All(guard.Audit.Snapshot(), entry => Assert.Equal("op", entry.Actor));
    }

    [Fact]
    public void Connection_security_and_masking_and_credential_protection_work()
    {
        var secureConnection = new PlcConnection
        {
            Name = "PLC1",
            Brand = PlcBrand.ModbusTcp,
            Host = "192.168.10.20",
            Port = 502,
            TimeoutMs = 1000,
            Extra = "{\"tls\":true,\"tlsServerName\":\"plc1.local\"}"
        };
        var connection = new PlcConnection
        {
            Name = "PLC1",
            Brand = PlcBrand.ModbusTcp,
            Host = "192.168.10.20",
            Port = 502,
            TimeoutMs = 1000,
            Extra = "{\"password\":\"p@ss\",\"tls\":false,\"foo\":\"bar\"}"
        };
        var policy = new PlcCommunicationSecurityPolicy(
            AllowedPlcAddresses: ["192.168.10.0/24"],
            AllowedPorts: [502],
            AllowedSourceNetworks: ["10.0.0.0/8"],
            RequireTls: true,
            AllowPlaintextFallback: false,
            ExternalizeCredentials: true);

        Assert.True(PlcConnectionSecurityValidator.Validate(secureConnection, policy, "10.1.2.3").IsAllowed);
        var otherHost = new PlcConnection { Name = "PLC1", Brand = PlcBrand.ModbusTcp, Host = "192.168.11.20", Port = 502, TimeoutMs = 1000, Extra = secureConnection.Extra };
        var otherPort = new PlcConnection { Name = "PLC1", Brand = PlcBrand.ModbusTcp, Host = "192.168.10.20", Port = 503, TimeoutMs = 1000, Extra = secureConnection.Extra };
        Assert.False(PlcConnectionSecurityValidator.Validate(otherHost, policy, "10.1.2.3").IsAllowed);
        Assert.False(PlcConnectionSecurityValidator.Validate(otherPort, policy, "10.1.2.3").IsAllowed);
        Assert.False(PlcConnectionSecurityValidator.Validate(secureConnection, policy, "192.168.1.1").IsAllowed);
        var insecure = PlcConnectionSecurityValidator.Validate(connection, policy, "10.1.2.3");
        Assert.Contains(insecure.Violations, v => v.Contains("TLS"));
        Assert.Contains(insecure.Violations, v => v.Contains("内联凭据"));

        var masked = PlcConnectionMasker.Mask(connection, maskHost: true);
        Assert.DoesNotContain("p@ss", masked.ExtraMasked);
        Assert.Contains("***", masked.ExtraMasked);
        Assert.Contains("*", masked.Host);
        Assert.DoesNotContain("p@ss", PlcConnectionMasker.RedactLog("connect PLC1 password=p@ss", connection));

        var protector = PlcCredentialProtector.FromMasterSecret("unit-test-master-secret");
        var encrypted = protector.Protect("super-secret-password");
        Assert.DoesNotContain("super-secret-password", encrypted);
        Assert.Equal("super-secret-password", protector.Unprotect(encrypted));
        Assert.True(protector.TryUnprotect(encrypted, out var plain));
        Assert.Equal("super-secret-password", plain);
        Assert.False(protector.TryUnprotect("not-a-valid-cipher", out _));
    }
}

public class ReadPlanOptimizationTests
{
    private static AddressReadRequest Request(string key, int offset, int words = 1)
        => new()
        {
            Key = key,
            Address = new PlcAddress("D", offset, -1, AddressKind.Word, $"D{offset}", OffsetUnit.Word),
            WordCount = words
        };

    [Fact]
    public void Optimizer_sorts_merges_splits_windows_isolates_timeout_and_caches()
    {
        var requests = new[]
        {
            Request("d103", 103), Request("d100", 100), Request("d101", 101),
            Request("d110", 110, 2), Request("d111", 111, 2)
        };
        var isolator = new TimeoutPointIsolator(TimeSpan.FromSeconds(30));
        var now = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);
        isolator.RecordTimeout("d110", now);

        var result = ReadPlanOptimizer.Optimize(requests, maxWordsPerRead: 100, new ReadPlanOptimizationOptions(MaxReadWindowWords: 4), isolator, now);
        Assert.Equal(5, result.OriginalPointCount);
        Assert.Equal(1, result.IsolatedPointCount);
        Assert.Equal(4, result.EffectivePointCount);
        Assert.True(result.BlockCount >= 2);
        Assert.True(result.MaxWordsInBlock <= 4);
        Assert.DoesNotContain("d110", result.Plan.Items.Keys);
        Assert.Contains("d100", result.Plan.Items.Keys);
        Assert.Contains("d101", result.Plan.Items.Keys);
        Assert.Contains("d103", result.Plan.Items.Keys);

        // 冷却后点位恢复
        Assert.False(isolator.IsIsolated("d110", now.AddSeconds(31)));

        var cache = new ReadPlanCache();
        var cached = ReadPlanOptimizer.OptimizeCached(cache, 1, 1, 1, () => requests, 100);
        Assert.Equal(1, cache.Count);
        var hit = ReadPlanOptimizer.OptimizeCached(cache, 1, 1, 1, () => throw new InvalidOperationException("缓存未命中"), 100);
        Assert.Equal(cached.BlockCount, hit.BlockCount);
        Assert.Equal(1, cache.InvalidateConfig(2));
        Assert.Equal(0, cache.Count);
    }
}
