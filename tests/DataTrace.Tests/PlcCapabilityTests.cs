using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>统一能力模型：品牌画像、能力位组合与明确能力错误的形状。</summary>
public class PlcCapabilityModelTests
{
    [Theory]
    [InlineData(PlcBrand.Simulator)]
    [InlineData(PlcBrand.MitsubishiMc3E)]
    [InlineData(PlcBrand.SiemensS7)]
    [InlineData(PlcBrand.ModbusTcp)]
    [InlineData(PlcBrand.OmronFins)]
    public void Every_brand_has_a_complete_capability_profile(PlcBrand brand)
    {
        var caps = PlcCapabilities.For(brand);
        Assert.Equal(PlcCapabilities.Standard, caps.Supported);
        Assert.True(caps.MaxBatchLength > 0);
        Assert.Equal(PlcStringEncoding.Ascii, caps.StringEncoding);
        Assert.Equal(PlcByteOrder.BigEndian, caps.ByteOrder);
        Assert.True(caps.SupportsBitAddress);
        Assert.All(Enum.GetValues<PlcCapability>().Where(x => x != PlcCapability.None),
            capability => Assert.True(caps.Supports(capability), $"{brand} 缺少 {capability.Name()}"));
    }

    [Fact]
    public void Supports_requires_every_flag_and_Missing_reports_only_absent_bits()
    {
        var caps = new PlcCapabilities
        {
            MaxWordsPerRead = 16,
            MaxWordsPerWrite = 16,
            Supported = PlcCapability.ReadWord | PlcCapability.WriteWord
        };

        Assert.True(caps.Supports(PlcCapability.ReadWord));
        Assert.True(caps.Supports(PlcCapability.ReadWord | PlcCapability.WriteWord));
        Assert.False(caps.Supports(PlcCapability.ReadWord | PlcCapability.ReadBit));
        Assert.Equal(PlcCapability.ReadBit | PlcCapability.BatchRead,
            caps.Missing(PlcCapability.ReadWord | PlcCapability.ReadBit | PlcCapability.BatchRead));
    }

    [Fact]
    public void Capability_error_carries_brand_capability_and_readable_message()
    {
        var ex = new PlcCapabilityNotSupportedException(PlcBrand.ModbusTcp, PlcCapability.WriteBit, "INPUT 区只读");

        Assert.IsAssignableFrom<PlcDriverException>(ex);
        Assert.Equal(PlcBrand.ModbusTcp, ex.Brand);
        Assert.Equal(PlcCapability.WriteBit, ex.Capability);
        Assert.Contains("ModbusTcp", ex.Message);
        Assert.Contains("写入位", ex.Message);
        Assert.Contains("INPUT 区只读", ex.Message);
    }

    [Fact]
    public void Describe_lists_every_capability_name()
    {
        var text = (PlcCapability.ReadWord | PlcCapability.ReadBit).Describe();
        Assert.Contains("读取字", text);
        Assert.Contains("读取位", text);
        Assert.DoesNotContain("写入字", text);
    }
}

/// <summary>能力守卫：不支持的操作必须在任何 IO 之前给出明确错误。</summary>
public class PlcCapabilityGuardTests
{
    private static PlcAddress Word(string text)
    {
        Assert.True(new MitsubishiAddressParser().TryParse(text, out var address));
        return address;
    }

    private static Station ProtocolStation() => new()
    {
        Code = "ST1",
        TriggerAddress = "D10",
        EventIdAddress = "D9000",
        ConfirmationRequestAddress = "D9010",
        ConfirmationAckAddress = "D9020"
    };

    [Fact]
    public async Task Every_operation_reports_its_own_missing_capability()
    {
        await using var ops = new PlcCapabilityOperations(new StubDriver(PlcBrand.MitsubishiMc3E, PlcCapability.None));
        var station = ProtocolStation();

        var cases = new (PlcCapability Capability, Func<Task> Run)[]
        {
            (PlcCapability.ReadWord, () => ops.ReadWordAsync(Word("D100"))),
            (PlcCapability.ReadBit, () => ops.ReadBitsAsync(Word("D100.0"), 1)),
            (PlcCapability.ReadString, () => ops.ReadStringAsync(Word("D100"), 4)),
            (PlcCapability.BatchRead, () => ops.ReadBatchAsync([])),
            (PlcCapability.WriteWord, () => ops.WriteWordAsync(Word("D100"), 1)),
            (PlcCapability.WriteBit, () => ops.WriteBitAsync(Word("D100.0"), true)),
            (PlcCapability.WriteConfirmation | PlcCapability.EventId,
                () => ops.WriteConfirmationAsync(station, 42, ResultCodes.Success)),
            (PlcCapability.EventId, () => ops.ReadEventIdAsync(station)),
            (PlcCapability.Transaction | PlcCapability.WriteWord,
                () => ops.WriteTransactionAsync(Word("D100"), [1]))
        };

        foreach (var (capability, run) in cases)
        {
            var ex = await Assert.ThrowsAsync<PlcCapabilityNotSupportedException>(run);
            Assert.Equal(capability, ex.Capability);
            Assert.Equal(PlcBrand.MitsubishiMc3E, ex.Brand);
        }
    }

    [Fact]
    public async Task Guard_runs_before_connect_so_capability_error_never_enters_cooldown()
    {
        var driver = new StubDriver(PlcBrand.MitsubishiMc3E, PlcCapability.None);
        await using var ops = new PlcCapabilityOperations(driver);

        await Assert.ThrowsAsync<PlcCapabilityNotSupportedException>(() => ops.ReadWordAsync(Word("D100")));

        Assert.Equal(0, driver.ConnectCount);
        Assert.Equal(0, driver.ReadCount);
        Assert.Equal(0, driver.WriteCount);
    }

    [Fact]
    public async Task Modbus_read_only_area_reports_capability_error_instead_of_io()
    {
        var driver = new StubDriver(PlcBrand.ModbusTcp, PlcCapabilities.Standard);
        await using var ops = new PlcCapabilityOperations(driver);

        var readOnly = new PlcAddress("INPUT", 0, -1, AddressKind.Word, "30001");
        var ex = await Assert.ThrowsAsync<PlcCapabilityNotSupportedException>(
            () => ops.WriteBitAsync(readOnly, true));

        Assert.Equal(PlcCapability.WriteBit, ex.Capability);
        Assert.Contains("INPUT 区只读", ex.Message);
        Assert.Equal(0, driver.ReadCount);
        Assert.Equal(0, driver.WriteCount);
    }

    [Fact]
    public async Task Missing_event_configuration_reports_capability_error()
    {
        var driver = new StubDriver(PlcBrand.MitsubishiMc3E, PlcCapabilities.Standard);
        await using var ops = new PlcCapabilityOperations(driver);

        var readEx = await Assert.ThrowsAsync<PlcCapabilityNotSupportedException>(
            () => ops.ReadEventIdAsync(new Station()));
        Assert.Equal(PlcCapability.EventId, readEx.Capability);

        var confirmEx = await Assert.ThrowsAsync<PlcCapabilityNotSupportedException>(
            () => ops.WriteConfirmationAsync(new Station(), 42, ResultCodes.Success));
        Assert.Equal(PlcCapability.WriteConfirmation, confirmEx.Capability);
    }

    [Fact]
    public async Task Batch_size_is_checked_against_the_declared_limit()
    {
        var driver = new StubDriver(PlcBrand.MitsubishiMc3E, PlcCapabilities.Standard, maxBatchLength: 2);
        await using var ops = new PlcCapabilityOperations(driver);
        var items = Enumerable.Range(0, 3)
            .Select(i => new PlcBatchReadItem($"K{i}", Word($"D{100 + i}"), 1))
            .ToArray();

        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ops.ReadBatchAsync(items));
        Assert.Contains("上限 2", ex.Message);
    }

    /// <summary>能力最小的桩驱动：不需要连 PLC，靠计数证明守卫发生在 IO 之前。</summary>
    private sealed class StubDriver(PlcBrand brand, PlcCapability supported, int maxBatchLength = 4) : IPlcDriver
    {
        public int ConnectCount { get; private set; }
        public int ReadCount { get; private set; }
        public int WriteCount { get; private set; }

        public PlcBrand Brand { get; } = brand;
        public PlcCapabilities Capabilities { get; } = new()
        {
            MaxWordsPerRead = 128,
            MaxWordsPerWrite = 128,
            Supported = supported,
            MaxBatchLength = maxBatchLength
        };
        public bool IsConnected => true;

        public bool TryParseAddress(string text, out PlcAddress address)
            => new MitsubishiAddressParser().TryParse(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            ConnectCount++;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult(new ushort[wordCount]);
        }

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>统一门面的真实往返：全部基于模拟 PLC，覆盖位、字符串、批量、确认、事件号与事务。</summary>
public class PlcCapabilityOperationsTests
{
    private static PlcAddress Word(string text)
    {
        Assert.True(new SimulatorAddressParser().TryParse(text, out var address));
        return address;
    }

    private static Station ProtocolStation() => new()
    {
        Code = "ST1",
        TriggerAddress = "D10",
        EventIdAddress = "D9000",
        ConfirmationRequestAddress = "D9010",
        ConfirmationAckAddress = "D9020"
    };

    [Fact]
    public async Task Word_read_write_roundtrip()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);

        await ops.WriteWordAsync(Word("D100"), 0x1234);

        Assert.Equal((ushort)0x1234, await ops.ReadWordAsync(Word("D100")));
        Assert.Equal(PlcBrand.Simulator, ops.Brand);
        Assert.True(ops.Capabilities.Supports(PlcCapabilities.Standard));
    }

    [Fact]
    public async Task Bit_read_uses_word_encoding_and_respects_bit_index()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);
        driver.SetWord("D100", 0xA5A5); // 偶位为 1

        // 0xA5 = 1010_0101，按低位在前展开：1,0,1,0,0,1,0,1
        Assert.Equal(new[] { true, false, true, false, false, true, false, true },
            await ops.ReadBitsAsync(Word("D100"), 8));

        // 从 bit 3 起读 4 位：0xA5A5 的 bit3..6 = false,false,true,false
        Assert.Equal(new[] { false, false, true, false },
            await ops.ReadBitsAsync(Word("D100.3"), 4));
    }

    [Fact]
    public async Task Bit_write_only_changes_target_bit()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);
        driver.SetWord("D200", 0x0001);

        await ops.WriteBitAsync(Word("D200.5"), true);
        Assert.Equal((ushort)0x0021, driver.GetWord("D200"));

        await ops.WriteBitAsync(Word("D200.0"), false);
        Assert.Equal((ushort)0x0020, driver.GetWord("D200"));
    }

    [Fact]
    public async Task String_read_roundtrips_with_declared_byte_order()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);
        driver.SetAscii("D300", "P0001", 16, highByteFirst: true);

        Assert.Equal("P0001", await ops.ReadStringAsync(Word("D300"), 16));
    }

    [Fact]
    public async Task Batch_read_merges_adjacent_blocks_and_keeps_keys()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);
        driver.SetWords("D100", [1, 2, 3, 4, 5]);

        var batch = await ops.ReadBatchAsync(
        [
            new PlcBatchReadItem("first", Word("D100"), 2),
            new PlcBatchReadItem("second", Word("D102"), 3)
        ]);

        Assert.Equal(new ushort[] { 1, 2 }, batch["first"]);
        Assert.Equal(new ushort[] { 3, 4, 5 }, batch["second"]);
        Assert.Empty(await ops.ReadBatchAsync([]));
    }

    [Fact]
    public async Task Batch_read_rejects_bit_addresses_explicitly()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);

        var ex = await Assert.ThrowsAsync<PlcCapabilityNotSupportedException>(
            () => ops.ReadBatchAsync([new PlcBatchReadItem("bit", Word("D100.0"), 1)]));

        Assert.Equal(PlcCapability.BatchRead, ex.Capability);
        Assert.Contains("批量读取仅支持", ex.Message);
    }

    [Fact]
    public async Task Event_id_and_confirmation_use_the_shared_device_protocol()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);
        var station = ProtocolStation();
        const long eventId = 42;
        driver.SetWords(station.EventIdAddress, DeviceEventProtocol.Request(eventId, ResultCodes.Success)[..4]);
        driver.SetWords(station.ConfirmationAckAddress, DeviceEventProtocol.Request(eventId, ResultCodes.Success));

        Assert.Equal(eventId, await ops.ReadEventIdAsync(station));
        Assert.True(await ops.WriteConfirmationAsync(station, eventId, ResultCodes.Success));
    }

    [Fact]
    public async Task Transaction_writes_payload_and_advancing_sequence()
    {
        var driver = new InMemoryPlcDriver();
        await using var ops = new PlcCapabilityOperations(driver, ownsDriver: true);

        var first = await ops.WriteTransactionAsync(Word("D500"), [7, 8], Word("D600"));
        var second = await ops.WriteTransactionAsync(Word("D500"), [9, 10], Word("D600"));

        Assert.True(second > first);
        var batch = await ops.ReadBatchAsync([new PlcBatchReadItem("payload", Word("D500"), 2)]);
        Assert.Equal(new ushort[] { 9, 10 }, batch["payload"]);
        Assert.Equal((ushort)second, driver.GetWord("D600"));
        Assert.Equal((ushort)(second >> 16), driver.GetWord("D601"));
    }
}
