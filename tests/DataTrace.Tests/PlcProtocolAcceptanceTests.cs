using System.Diagnostics.Metrics;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Drivers.IoTClient;
using DataTrace.Plc.Factory;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// 四种物理驱动的协议验收：负数、多字浮点、字符串结束符、最大块边界、短帧和断线。
/// 同时验证连接能力表、保存/试读共用校验与读计划、驱动分项耗时与取消状态。
/// </summary>
public class PlcProtocolAcceptanceTests
{
    public static TheoryData<PlcBrand> PhysicalBrands => new()
    {
        PlcBrand.MitsubishiMc3E,
        PlcBrand.SiemensS7,
        PlcBrand.ModbusTcp,
        PlcBrand.OmronFins
    };

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public async Task Driver_reads_negative_int16(PlcBrand brand)
    {
        await using var harness = await ProtocolHarness.StartAsync(brand);
        harness.SetWords(0, unchecked((ushort)(short)-123));

        var words = await harness.Driver.ReadWordsAsync(harness.Address(0), 1);

        Assert.Equal(unchecked((ushort)(short)-123), Assert.Single(words));
        Assert.Equal(-123d, ValueCodec.DecodeNumeric(
            words, PlcDataType.Int16, FloatWordOrder.ABCD, 1, 0));
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public async Task Driver_reads_multiWord_negative_float(PlcBrand brand)
    {
        await using var harness = await ProtocolHarness.StartAsync(brand);
        harness.SetWords(2, ValueCodec.EncodeFloat(-12.5f, FloatWordOrder.ABCD));

        var words = await harness.Driver.ReadWordsAsync(harness.Address(2), 2);

        Assert.Equal(2, words.Length);
        Assert.Equal(-12.5f, ValueCodec.DecodeFloat(words, FloatWordOrder.ABCD), 6);
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public async Task Driver_reads_string_up_to_terminator(PlcBrand brand)
    {
        await using var harness = await ProtocolHarness.StartAsync(brand);
        var encoded = ValueCodec.EncodeAscii("AB\0CD", 6, highByteFirst: true);
        harness.SetWords(0, encoded);

        var words = await harness.Driver.ReadWordsAsync(harness.Address(0), 3);

        Assert.Equal(3, words.Length);
        Assert.Equal("AB", ValueCodec.DecodeAscii(words, 6, highByteFirst: true));
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public async Task Driver_reads_exactly_max_block_boundary(PlcBrand brand)
    {
        await using var harness = await ProtocolHarness.StartAsync(brand);
        var maxWords = PlcCapabilities.For(brand).MaxWordsPerRead;
        var memory = new ushort[maxWords];
        memory[0] = 0x1111;
        memory[^1] = 0x9999;
        harness.SetWords(0, memory);

        var words = await harness.Driver.ReadWordsAsync(harness.Address(0), maxWords);

        Assert.Equal(maxWords, words.Length);
        Assert.Equal((ushort)0x1111, words[0]);
        Assert.Equal((ushort)0x9999, words[^1]);
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public async Task Driver_short_frame_throws_instead_of_zero_measurement(PlcBrand brand)
    {
        await using var harness = await ProtocolHarness.StartAsync(brand);
        harness.SetWords(0, 1, 2, 3);
        harness.TruncateDataBytes(3);

        var ex = await Assert.ThrowsAsync<PlcDriverException>(
            () => harness.Driver.ReadWordsAsync(harness.Address(0), 3));

        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.False(harness.Driver.IsConnected);
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public async Task Driver_disconnect_reports_failure(PlcBrand brand)
    {
        var harness = await ProtocolHarness.StartAsync(brand);
        harness.SetWords(0, 42);
        await harness.Driver.ReadWordsAsync(harness.Address(0), 1);

        await harness.DisposeServerAsync();

        await Assert.ThrowsAsync<PlcDriverException>(
            () => harness.Driver.ReadWordsAsync(harness.Address(0), 1));
        Assert.False(harness.Driver.IsConnected);
        await harness.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public void Compatibility_matrix_marks_unverified_hardware_as_pending(PlcBrand brand)
    {
        var entry = PlcDriverCompatibilityMatrix.For(brand);

        Assert.True(entry.PendingHardwareVerification);
        Assert.Equal("待验证", entry.VerificationStatusText);
        Assert.Empty(entry.HardwareVerifiedFirmwareVersions);
        Assert.NotEmpty(entry.PendingFirmwareVersions);
    }

    [Fact]
    public void Simulator_verification_is_kept_separate_from_hardware()
    {
        var entry = PlcDriverCompatibilityMatrix.For(PlcBrand.Simulator);

        Assert.False(entry.VerifiedOnHardware);
        Assert.Equal(PlcVerificationSource.Simulator, entry.VerificationSource);
        Assert.False(entry.PendingHardwareVerification);
        Assert.Contains("模拟器", entry.VerificationStatusText);
        Assert.Empty(PlcDriverCompatibilityMatrix.Validate());
    }

    [Theory]
    [MemberData(nameof(PhysicalBrands))]
    public void Connection_capability_table_exposes_brand_model_firmware_station_area_type_order_scale_limit(
        PlcBrand brand)
    {
        var connection = ProtocolHarness.CreateConnection(brand, 0);
        var capability = PlcConnectionCapabilityTable.For(connection);

        Assert.Equal(brand, capability.Brand);
        Assert.False(string.IsNullOrWhiteSpace(capability.Model));
        Assert.NotEmpty(capability.FirmwareVersions);
        Assert.False(string.IsNullOrWhiteSpace(capability.StationText));
        Assert.NotEmpty(capability.AddressAreas);
        Assert.NotEmpty(capability.SupportedDataTypes);
        Assert.Equal(connection.FloatWordOrder, capability.FloatWordOrder);
        Assert.Equal(1, capability.DefaultScale);
        Assert.Equal(0, capability.DefaultOffset);
        Assert.Equal(PlcCapabilities.For(brand).MaxWordsPerRead, capability.MaxWordsPerRead);
        Assert.Contains("Float", capability.ByteOrderText);
        Assert.Contains(capability.VerificationStatusText, capability.Describe());
    }

    [Fact]
    public void Capability_validation_rejects_unsupported_type_over_limit_bit_and_bad_scale()
    {
        var connection = ProtocolHarness.CreateConnection(PlcBrand.ModbusTcp, 0);
        var capability = PlcConnectionCapabilityTable.For(connection);

        Assert.False(capability.TryValidateAddress(
            "40001", PlcDataType.String, 300, out _, out var overLimit));
        Assert.Contains("超过驱动上限", overLimit);

        Assert.False(capability.TryValidateAddress(
            "40001", PlcDataType.Int16, 0, 0, 0, out _, out var badScale));
        Assert.Contains("缩放", badScale);

        var mitsubishi = PlcConnectionCapabilityTable.For(
            ProtocolHarness.CreateConnection(PlcBrand.MitsubishiMc3E, 0));
        Assert.False(mitsubishi.TryValidateAddress("M100", out _, out var bitError));
        Assert.Contains("位地址", bitError);
    }

    [Fact]
    public void Save_validation_and_trial_plan_share_the_same_contract_and_errors()
    {
        var connection = ProtocolHarness.CreateConnection(PlcBrand.ModbusTcp, 0);
        var station = StationWith(
            connection,
            new TagDefinition
            {
                Id = 1,
                Name = "超长字符串",
                Address = "40001",
                DataType = PlcDataType.String,
                Length = 300,
                Enabled = true,
                PositionIndex = 0
            });

        var saveErrors = StationAcquisitionContract.ValidateForSave(station, connection);
        Assert.Contains(saveErrors, e => e.Contains("超过驱动上限"));

        var compilation = StationAcquisitionContract.Compile(station, connection);
        Assert.False(compilation.Ok);
        Assert.Contains(compilation.Errors, e => e.Contains("超过驱动上限"));
        Assert.Throws<PlcDriverException>(() => StationAcquisitionPlanner.Compile(station, connection));
    }

    [Fact]
    public async Task Trial_result_exposes_raw_words_unit_block_boundary_elapsed_byte_order_and_comparison()
    {
        await using var harness = await ProtocolHarness.StartAsync(PlcBrand.ModbusTcp);
        harness.SetWords(100, 1);
        harness.SetWords(200, ValueCodec.EncodeAscii("PLT1", 4, highByteFirst: true));
        harness.SetWords(300, ValueCodec.EncodeFloat(12.5f, FloatWordOrder.ABCD));

        var connection = harness.Connection;
        var station = StationWith(
            connection,
            new TagDefinition
            {
                Id = 7,
                Name = "压力",
                Address = harness.AddressText(300),
                DataType = PlcDataType.Float,
                Unit = "kPa",
                Enabled = true,
                PositionIndex = 0
            });
        await using var queue = new PlcRequestQueue(harness.Driver);
        var reader = new StationTrialReader(
            new ThrowingScopeFactory(),
            new FixedQueueAccess(queue),
            NullLogger<StationTrialReader>.Instance);

        var result = await reader.ReadAsync(station, connection);

        Assert.Null(result.Error);
        Assert.Contains("Float ABCD", result.ByteOrder);
        Assert.NotEmpty(result.BlockComparisons);
        Assert.Equal(0, result.PointVsBlockMismatchCount);

        var tag = Assert.Single(result.Tags);
        Assert.Equal("kPa", tag.Unit);
        Assert.Contains("0x", tag.RawText);
        Assert.Contains("HOLDING 300–301", tag.BlockBoundary);
        Assert.True(tag.ElapsedMs >= 0);
        Assert.Equal(result.ByteOrder, tag.ByteOrder);
        Assert.True(tag.PointVsBlockMatch);
        Assert.Contains("一致", result.BlockComparisons[0].Detail);
    }

    [Fact]
    public async Task Trial_flags_point_vs_block_mismatch_before_trusting_merged_reads()
    {
        var connection = ProtocolHarness.CreateConnection(PlcBrand.Simulator, 0);
        var station = StationWith(
            connection,
            new TagDefinition
            {
                Id = 1,
                Name = "压力1",
                Address = "D300",
                DataType = PlcDataType.Float,
                Unit = "kPa",
                Enabled = true,
                PositionIndex = 0
            },
            new TagDefinition
            {
                Id = 2,
                Name = "压力2",
                Address = "D302",
                DataType = PlcDataType.Float,
                Unit = "kPa",
                Enabled = true,
                PositionIndex = 0
            });
        await using var queue = new PlcRequestQueue(new MismatchDriver());
        var reader = new StationTrialReader(
            new ThrowingScopeFactory(),
            new FixedQueueAccess(queue),
            NullLogger<StationTrialReader>.Instance);

        var result = await reader.ReadAsync(station, connection);

        Assert.Null(result.Error);
        Assert.True(result.PointVsBlockMismatchCount >= 2);
        Assert.All(result.Tags, tag => Assert.False(tag.PointVsBlockMatch));
        Assert.Contains(result.BlockComparisons, c => !c.Match && c.Detail.Contains("不一致"));
    }

    [Fact]
    public async Task Save_validation_and_trial_compile_build_the_same_read_plan()
    {
        var connection = ProtocolHarness.CreateConnection(PlcBrand.ModbusTcp, 0);
        var station = StationWith(
            connection,
            new TagDefinition
            {
                Id = 11,
                Name = "压力",
                Address = "40301",
                DataType = PlcDataType.Float,
                Enabled = true,
                PositionIndex = 0
            });
        station.Tags.Add(new TagDefinition
        {
            Id = 12,
            Name = "温度",
            Address = "40303",
            DataType = PlcDataType.Int16,
            Enabled = true,
            PositionIndex = 0
        });

        var saveCompilation = StationAcquisitionContract.Compile(station, connection);
        Assert.True(saveCompilation.Ok);
        Assert.Empty(StationAcquisitionContract.ValidateForSave(station, connection));

        await using var driver = new IoTClientPlcDriver(connection);
        var trialPlan = StationAcquisitionPlanner.Compile(station, connection, driver);

        Assert.Equal(saveCompilation.Plan.Blocks.Count, trialPlan.Plan.Blocks.Count);
        Assert.Equal(
            saveCompilation.Plan.Blocks.Select(b => (b.Area, b.StartOffset, b.WordCount)),
            trialPlan.Plan.Blocks.Select(b => (b.Area, b.StartOffset, b.WordCount)));
        Assert.Equal(
            saveCompilation.Requests.Select(r => (r.Key, r.WordCount)),
            trialPlan.Requests.Values.Select(r => (r.Key, r.WordCount)));
    }

    [Fact]
    public async Task Probe_result_exposes_raw_words_boundary_byte_order_timing_and_point_block_comparison()
    {
        await using var server = new FakeModbusTcpServer();
        server.SetHolding(100, ValueCodec.EncodeFloat(12.5f, FloatWordOrder.ABCD));
        var connection = ProtocolHarness.CreateConnection(PlcBrand.ModbusTcp, server.Port);
        var probe = new PlcConnectionProbe(
            new NoQueueAccess(),
            new PlcDriverFactory(new SimulatorCatalog(), [new IoTClientDriverFactory()]),
            NullLogger<PlcConnectionProbe>.Instance);

        var result = await probe.ReadAsync(connection, "40101", PlcDataType.Float, 0);

        Assert.Null(result.Error);
        Assert.Equal("12.5", result.Display);
        Assert.Equal(2, result.Words.Length);
        Assert.NotEmpty(result.RawText);
        Assert.Contains("HOLDING 100–101", result.BlockBoundary);
        Assert.Contains("Float ABCD", result.ByteOrder);
        Assert.True(result.PointVsBlockMatch);
        Assert.Contains("一致", result.PointVsBlockDetail);
        Assert.True(result.BlockReadMs >= 0);
        Assert.True(result.PointReadMs >= 0);
    }

    [Fact]
    public async Task Cancellation_reports_underlying_still_running_and_keeps_next_call_serial()
    {
        await using var server = new FakeModbusTcpServer();
        var connection = ProtocolHarness.CreateConnection(PlcBrand.ModbusTcp, server.Port, timeoutMs: 3000);
        await using var driver = new IoTClientPlcDriver(connection);
        await driver.ConnectAsync();
        Assert.True(driver.TryParseAddress("40001", out var address));
        server.ResponseDelay = TimeSpan.FromMilliseconds(400);

        using var cts = new CancellationTokenSource();
        var first = driver.ReadWordsAsync(address, 1, cts.Token);
        await Task.Delay(60);
        cts.Cancel();

        var ex = await Assert.ThrowsAsync<PlcOperationCanceledException>(() => first);
        Assert.True(ex.CallerCancelled);
        Assert.Equal(PlcCancellationOutcome.UnderlyingStillRunning, ex.Outcome);
        Assert.True(ex.UnderlyingStillRunning);
        Assert.True(driver.HasPendingUnderlyingOperation);

        // 取消后把延迟清零：如果门闩提前释放，第二次读取会立刻完成；正确行为是等旧底层调用退出。
        server.ResponseDelay = TimeSpan.Zero;
        var second = driver.ReadWordsAsync(address, 1);
        await Task.Delay(150);
        Assert.False(second.IsCompleted);
        await second;
        Assert.False(driver.HasPendingUnderlyingOperation);
    }

    [Fact]
    public async Task Driver_connect_read_write_durations_are_recorded_separately()
    {
        var measurements = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == PlcMetrics.Meter)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) =>
        {
            lock (measurements)
            {
                measurements.Add(instrument.Name);
            }
        });
        listener.Start();

        await using var server = new FakeModbusTcpServer();
        var connection = ProtocolHarness.CreateConnection(PlcBrand.ModbusTcp, server.Port);
        await using var driver = new IoTClientPlcDriver(connection);
        await driver.ConnectAsync();
        Assert.True(driver.TryParseAddress("40001", out var address));
        await driver.ReadWordsAsync(address, 1);
        await driver.WriteWordsAsync(address, [7]);

        lock (measurements)
        {
            Assert.Contains("dt.plc.driver.connect_duration", measurements);
            Assert.Contains("dt.plc.driver.read_duration", measurements);
            Assert.Contains("dt.plc.driver.write_duration", measurements);
        }
    }

    // ---------- 测试夹具 ----------

    private static Station StationWith(PlcConnection connection, params TagDefinition[] tags) => new()
    {
        Id = 1,
        Code = "ST010",
        Name = "上料",
        PlcConnectionId = connection.Id,
        TriggerAddress = connection.Brand switch
        {
            PlcBrand.SiemensS7 => "DB108.DBW0",
            PlcBrand.ModbusTcp => "40101",
            _ => "D100"
        },
        TriggerValue = 1,
        PalletCodeAddress = connection.Brand switch
        {
            PlcBrand.SiemensS7 => "DB108.DBW400",
            PlcBrand.ModbusTcp => "40201",
            _ => "D200"
        },
        PalletCodeLength = 4,
        PalletCodeDataType = PlcDataType.String,
        PositionCount = 1,
        Enabled = true,
        Tags = tags.ToList()
    };

    private sealed class ProtocolHarness : IAsyncDisposable
    {
        private FakeModbusTcpServer? _modbus;
        private FakeMitsubishiMc3EServer? _mc;
        private FakeSiemensS7Server? _siemens;
        private FakeOmronFinsServer? _omron;
        private readonly Dictionary<int, ushort> _siemensWords = new();
        private bool _serverDisposed;

        private ProtocolHarness(PlcBrand brand, PlcConnection connection, IoTClientPlcDriver driver)
        {
            Brand = brand;
            Connection = connection;
            Driver = driver;
        }

        public PlcBrand Brand { get; }

        public PlcConnection Connection { get; }

        public IoTClientPlcDriver Driver { get; }

        public static PlcConnection CreateConnection(PlcBrand brand, int port, int timeoutMs = 1500) => new()
        {
            Id = 1,
            Name = $"{brand}-test",
            Brand = brand,
            Host = "127.0.0.1",
            Port = port,
            TimeoutMs = timeoutMs,
            Extra = brand switch
            {
                PlcBrand.ModbusTcp => "1",
                PlcBrand.SiemensS7 => "0,1",
                _ => "0"
            },
            FloatWordOrder = FloatWordOrder.ABCD,
            StringHighByteFirst = true,
            MergeGapWords = 4
        };

        public static async Task<ProtocolHarness> StartAsync(PlcBrand brand)
        {
            int port;
            FakeModbusTcpServer? modbus = null;
            FakeMitsubishiMc3EServer? mc = null;
            FakeSiemensS7Server? siemens = null;
            FakeOmronFinsServer? omron = null;
            switch (brand)
            {
                case PlcBrand.ModbusTcp:
                    modbus = new FakeModbusTcpServer();
                    port = modbus.Port;
                    break;
                case PlcBrand.MitsubishiMc3E:
                    mc = new FakeMitsubishiMc3EServer();
                    port = mc.Port;
                    break;
                case PlcBrand.SiemensS7:
                    siemens = new FakeSiemensS7Server();
                    port = siemens.Port;
                    break;
                case PlcBrand.OmronFins:
                    omron = new FakeOmronFinsServer();
                    port = omron.Port;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(brand));
            }

            var connection = CreateConnection(brand, port);
            var driver = new IoTClientPlcDriver(connection);
            await driver.ConnectAsync();
            return new ProtocolHarness(brand, connection, driver)
            {
                _modbus = modbus,
                _mc = mc,
                _siemens = siemens,
                _omron = omron
            };
        }

        public string AddressText(int startWord) => Brand switch
        {
            PlcBrand.MitsubishiMc3E => $"D{startWord}",
            PlcBrand.SiemensS7 => $"DB108.DBW{startWord * 2}",
            PlcBrand.ModbusTcp => $"4{startWord + 1:0000}",
            PlcBrand.OmronFins => $"D{startWord}",
            _ => throw new InvalidOperationException()
        };

        public PlcAddress Address(int startWord)
        {
            Assert.True(Driver.TryParseAddress(AddressText(startWord), out var address));
            return address;
        }

        public void SetWords(int startWord, params ushort[] values)
        {
            switch (Brand)
            {
                case PlcBrand.ModbusTcp:
                    _modbus!.SetHolding(startWord, values);
                    break;
                case PlcBrand.MitsubishiMc3E:
                    _mc!.SetD(startWord, values);
                    break;
                case PlcBrand.SiemensS7:
                    for (var i = 0; i < values.Length; i++)
                    {
                        _siemensWords[startWord + i] = values[i];
                    }

                    _siemens!.WordAtAddress = index =>
                        _siemensWords.TryGetValue(index, out var value) ? value : (ushort)0;
                    break;
                case PlcBrand.OmronFins:
                    _omron!.SetD(startWord, values);
                    break;
            }
        }

        public void TruncateDataBytes(int bytes)
        {
            switch (Brand)
            {
                case PlcBrand.ModbusTcp:
                    _modbus!.RawReadOverride = new byte[bytes];
                    break;
                case PlcBrand.MitsubishiMc3E:
                    _mc!.TruncateFrameBytes = 4;
                    break;
                case PlcBrand.SiemensS7:
                    _siemens!.TruncateFrameBytes = 4;
                    break;
                case PlcBrand.OmronFins:
                    _omron!.TruncateFrameBytes = 12;
                    break;
            }
        }

        public async Task DisposeServerAsync()
        {
            if (_serverDisposed)
            {
                return;
            }

            _serverDisposed = true;
            if (_modbus is not null)
            {
                await _modbus.DisposeAsync();
            }

            if (_mc is not null)
            {
                await _mc.DisposeAsync();
            }

            if (_siemens is not null)
            {
                await _siemens.DisposeAsync();
            }

            if (_omron is not null)
            {
                await _omron.DisposeAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeServerAsync();
            await Driver.DisposeAsync();
        }
    }

    private sealed class FixedQueueAccess(PlcRequestQueue queue) : IPlcQueueAccess
    {
        public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue result, out string? reason)
        {
            result = queue;
            reason = null;
            return true;
        }
    }

    private sealed class NoQueueAccess : IPlcQueueAccess
    {
        public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue queue, out string? reason)
        {
            queue = null!;
            reason = "未连接";
            return false;
        }
    }

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new NotSupportedException("测试不提供配置库");
    }

    /// <summary>合并块读返回错误内容、逐点读返回正确内容，用于验证试读对比能发现差异。</summary>
    private sealed class MismatchDriver : IPlcDriver
    {
        public PlcBrand Brand => PlcBrand.Simulator;

        public PlcCapabilities Capabilities => PlcCapabilities.Simulator;

        public bool IsConnected => true;

        public bool TryParseAddress(string text, out PlcAddress address)
            => new SimulatorAddressParser().TryParse(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ushort[]> ReadWordsAsync(
            PlcAddress start,
            int wordCount,
            CancellationToken cancellationToken = default)
        {
            // 合并块（4 字）返回错误内容；逐点读（2 字）返回正确浮点 -12.5。
            ushort[] words = wordCount >= 4
                ? [0, 0, 0, 0]
                : ValueCodec.EncodeFloat(-12.5f, FloatWordOrder.ABCD);
            return Task.FromResult(words.Take(wordCount).ToArray());
        }

        public Task WriteWordsAsync(
            PlcAddress start,
            ushort[] words,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
