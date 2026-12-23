using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// 单点只读试读与试读保护机制。
/// </summary>
/// <remarks>
/// 保护边界里有几条是结构性保证：<see cref="ITagTrialReader"/> 的读取路径上没有写入口，
/// 也不依赖任何会话/归档/记录服务。测试能实证的是：只调一次单地址读取、一次写都不发生、
/// 节流与并发闸门会挡住读取、解码判定与正式采集同口径、试读只走低优先级通道。
/// </remarks>
public class TagTrialReaderTests
{
    // ---------- 解码与判定 ----------

    [Fact]
    public async Task Reads_numeric_tag_with_scale_offset_and_limit_verdict()
    {
        var probe = new StubProbe
        {
            Result = new PlcProbeResult(
                new DateTime(2026, 12, 21, 14, 32, 16, 235),
                3,
                "D100",
                PlcDataType.Int16,
                "020B",
                "523",
                true,
                null)
            {
                Words = [523],
                ElapsedPreciseMs = 3.24,
                ByteOrder = "Float CDAB",
                BlockBoundary = "D 100（1 字）"
            }
        };
        var tag = Tag(PlcDataType.Int16);
        tag.Address = "  D100  ";
        tag.Scale = 0.01;
        tag.Offset = 0;
        tag.LowerLimit = 4;
        tag.UpperLimit = 6;

        var reader = new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance);
        var result = await reader.ReadAsync(Request(tag));

        Assert.True(result.Ok);
        Assert.Null(result.Error);
        Assert.Equal("D100", result.Address);
        Assert.Equal(523d, result.RawNumeric);
        Assert.Equal(5.23, result.EngineeringValue!.Value, 6);
        Assert.Equal("0x020B", result.RawText);
        Assert.Equal(LimitStatus.InSpec, result.Status);
        Assert.Equal(3.24, result.ElapsedMs, 6);
        Assert.True(result.UsedCollectorQueue);
        Assert.Equal("Float CDAB", result.ByteOrder);
        // 探针只被调一次，参数就是表单里未保存的地址与类型。
        Assert.Equal(1, probe.CallCount);
        Assert.Equal("D100", probe.LastAddress);
        Assert.Equal(PlcDataType.Int16, probe.LastDataType);
        // 读取期间不改调用方传入的点位（地址去空格发生在克隆体上）。
        Assert.Equal("  D100  ", tag.Address);
    }

    [Fact]
    public async Task Tags_that_do_not_judge_limits_report_no_verdict()
    {
        var probe = new StubProbe
        {
            Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
            {
                Words = [523]
            }
        };
        var tag = Tag(PlcDataType.Int16);
        tag.Address = "D100";
        tag.Purpose = TagPurpose.Identity;
        tag.LowerLimit = 4;
        tag.UpperLimit = 6;

        var result = await new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance)
            .ReadAsync(Request(tag));

        Assert.True(result.Ok);
        Assert.Equal(LimitStatus.None, result.Status);
        Assert.Contains("不参与限值判定", result.StatusMessage);
    }

    [Fact]
    public async Task String_tag_decodes_ascii_text_without_numeric_verdict()
    {
        var words = ValueCodec.EncodeAscii("AB", 2, highByteFirst: true);
        var probe = new StubProbe
        {
            Result = new PlcProbeResult(DateTime.Now, 1, "D400", PlcDataType.String, "", "", true, null)
            {
                Words = words
            }
        };
        var tag = Tag(PlcDataType.String);
        tag.Address = "D400";
        tag.Length = 2;

        var result = await new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance)
            .ReadAsync(Request(tag));

        Assert.True(result.Ok);
        Assert.Equal("AB", result.Text);
        Assert.Null(result.RawNumeric);
        Assert.Null(result.EngineeringValue);
        Assert.Equal(LimitStatus.None, result.Status);
        Assert.Contains("0x", result.RawText);
    }

    [Fact]
    public async Task Failed_probe_read_is_returned_as_failed_result_with_raw_metadata()
    {
        var probe = new StubProbe
        {
            Result = new PlcProbeResult(DateTime.Now, 9, "D100", PlcDataType.Int16, "", "", true, "读取超时")
            {
                ElapsedPreciseMs = 9.5,
                ByteOrder = "Float CDAB"
            }
        };

        var result = await new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance)
            .ReadAsync(Request(Tag(PlcDataType.Int16)));

        Assert.False(result.Ok);
        Assert.Equal("读取超时", result.Error);
        Assert.Equal(9.5, result.ElapsedMs, 6);
        Assert.Empty(result.Words);
        Assert.Equal(LimitStatus.None, result.Status);
    }

    // ---------- 文件源 ----------

    [Fact]
    public async Task File_source_tag_is_parsed_read_only_without_touching_the_plc()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-tag-trial-{Guid.NewGuid():N}.json");
        const string json = """{"data":{"force":12.5}}""";
        await File.WriteAllTextAsync(path, json);

        try
        {
            var probe = new StubProbe();
            var tag = Tag(PlcDataType.Double);
            tag.Source = TagDataSource.JsonFile;
            tag.Address = "data.force";
            tag.LowerLimit = 5;
            tag.UpperLimit = 20;

            var result = await new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance)
                .ReadAsync(Request(tag, path));

            Assert.True(result.Ok);
            Assert.Equal(TagDataSource.JsonFile, result.Source);
            Assert.Equal(12.5, result.EngineeringValue!.Value, 6);
            Assert.Equal(12.5, result.RawNumeric!.Value, 6);
            Assert.Equal(LimitStatus.InSpec, result.Status);
            Assert.Equal(0, probe.CallCount);
            // 只读解析：文件内容一个字节都不变。
            Assert.Equal(json, await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task File_source_missing_field_fails_with_a_clear_message()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-tag-trial-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """{"other":1}""");

        try
        {
            var tag = Tag(PlcDataType.Double);
            tag.Source = TagDataSource.JsonFile;
            tag.Address = "data.force";

            var result = await new TagTrialReader(new StubProbe(), NullLogger<TagTrialReader>.Instance)
                .ReadAsync(Request(tag, path));

            Assert.False(result.Ok);
            Assert.Contains("数据文件", result.Error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- 保护机制：节流 / 并发 / 低优先级 / 只读 ----------

    [Fact]
    public async Task Throttled_trial_is_rejected_before_touching_the_probe()
    {
        var probe = new StubProbe();
        var gate = new ThrottledGate("正式采集优先：慢工站期间暂停非生产试读。");
        var reader = new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance, gate);
        var tag = Tag(PlcDataType.Int16);

        Assert.Equal("正式采集优先：慢工站期间暂停非生产试读。", reader.UnavailableReason(1));
        var result = await reader.ReadAsync(Request(tag));

        Assert.False(result.Ok);
        Assert.Contains("正式采集优先", result.Error);
        Assert.Equal(0, probe.CallCount);
    }

    [Fact]
    public async Task Overlapping_trial_is_rejected_until_the_shared_gate_is_released()
    {
        var driver = new MemoryDriver().Set(100, 42);
        var factory = new CountingFactory(driver);
        var gate = new TrialRequestGate();
        // PLC 读取的闸门由探针占用（真正碰 PLC 的那一层），单点试读与连接页读取测试共用它。
        var probe = new PlcConnectionProbe(
            new ProbeQueueAccess(), factory, NullLogger<PlcConnectionProbe>.Instance, null, gate);
        var reader = new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance, null, gate);
        var tag = Tag(PlcDataType.Int16);
        tag.Address = "D100";
        var key = TrialRequestGate.PlcKey(1);
        Assert.True(gate.TryEnter(key, out _));

        try
        {
            Assert.Equal(TrialRequestGate.BusyMessage, reader.UnavailableReason(1));
            var blocked = await reader.ReadAsync(Request(tag));
            Assert.False(blocked.Ok);
            Assert.Equal(TrialRequestGate.BusyMessage, blocked.Error);
            // 被挡住时连临时连接都不能开：一个字节都没读到。
            Assert.Equal(0, factory.CreateCount);
            Assert.Equal(0, driver.ReadCount);
        }
        finally
        {
            gate.Exit(key);
        }

        // 闸门释放后重试成功；读取结束也会释放自己占用的闸门。
        Assert.Null(reader.UnavailableReason(1));
        var ok = await reader.ReadAsync(Request(tag));
        Assert.True(ok.Ok);
        Assert.Equal(42d, ok.RawNumeric);
        Assert.Equal(1, driver.ReadCount);
        Assert.False(gate.IsBusy(key));
    }

    [Fact]
    public async Task Single_point_trial_never_writes_the_plc_and_only_reads_the_target_address()
    {
        var driver = new MemoryDriver().Set(100, 523);
        var factory = new CountingFactory(driver);
        var gate = new TrialRequestGate();
        var probe = new PlcConnectionProbe(
            new ProbeQueueAccess(), factory, NullLogger<PlcConnectionProbe>.Instance, null, gate);
        var reader = new TagTrialReader(probe, NullLogger<TagTrialReader>.Instance, null, gate);
        var tag = Tag(PlcDataType.Int16);
        tag.Address = "D100";
        tag.Scale = 0.01;

        var result = await reader.ReadAsync(Request(tag));

        Assert.True(result.Ok);
        Assert.Equal(5.23, result.EngineeringValue!.Value, 6);
        // 只读的硬证据：零写入、只读目标地址一次（没有触发地址/握手读取）。
        Assert.Equal(0, driver.WriteCount);
        Assert.Equal(1, driver.ReadCount);
        Assert.Equal(["D100:1"], driver.ReadAddresses);
        Assert.Equal(1, factory.CreateCount);
        // 读取结束后闸门必须释放，否则下一次试读会被自己挡住。
        Assert.False(gate.IsBusy(TrialRequestGate.PlcKey(1)));
    }

    [Fact]
    public async Task Trial_reads_use_the_low_priority_queue_channel()
    {
        var driver = new MemoryDriver().Set(100, 42);
        driver.IsConnected = true;
        await using var queue = new PlcRequestQueue(driver);
        var probe = new PlcConnectionProbe(
            new ProbeQueueAccess { Queue = queue },
            new CountingFactory(driver),
            NullLogger<PlcConnectionProbe>.Instance);

        var result = await probe.ReadAsync(Connection(), "D100", PlcDataType.Int16, 0);

        Assert.Null(result.Error);
        var telemetry = queue.Telemetry.Recent();
        Assert.NotEmpty(telemetry);
        Assert.All(telemetry, entry => Assert.Equal(PlcQueuePriority.Low, entry.Priority));
        Assert.Equal(0, driver.WriteCount);
    }

    [Fact]
    public async Task Station_trial_reads_use_the_low_priority_queue_channel_too()
    {
        var driver = new MemoryDriver()
            .Set(100, 1)
            .Set(200, ValueCodec.EncodeAscii("PLT1", 4, highByteFirst: true));
        driver.IsConnected = true;
        await using var queue = new PlcRequestQueue(driver);
        var connection = Connection();
        var station = new Station
        {
            Id = 1,
            Code = "ST010",
            Name = "上料",
            PlcConnectionId = 1,
            TriggerAddress = "D100",
            TriggerValue = 1,
            PalletCodeAddress = "D200",
            PalletCodeLength = 4,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = true
        };
        var reader = new StationTrialReader(
            new ThrowingScopeFactory(),
            new ProbeQueueAccess { Queue = queue },
            NullLogger<StationTrialReader>.Instance,
            null,
            new TrialRequestGate());

        var result = await reader.ReadAsync(station, connection);

        Assert.Null(result.Error);
        Assert.Equal("PLT1", result.PalletCode);
        var telemetry = queue.Telemetry.Recent();
        Assert.NotEmpty(telemetry);
        Assert.All(telemetry, entry => Assert.Equal(PlcQueuePriority.Low, entry.Priority));
        Assert.Equal(0, driver.WriteCount);
    }

    [Fact]
    public async Task Station_trial_and_connection_probe_share_the_same_overlap_gate()
    {
        var gate = new TrialRequestGate();
        var key = TrialRequestGate.PlcKey(1);
        Assert.True(gate.TryEnter(key, out _));
        try
        {
            var driver = new MemoryDriver();
            var factory = new CountingFactory(driver);
            var probe = new PlcConnectionProbe(
                new ProbeQueueAccess(), factory, NullLogger<PlcConnectionProbe>.Instance, null, gate);
            var probeResult = await probe.ReadAsync(Connection(), "D100", PlcDataType.Int16, 0);
            Assert.Equal(TrialRequestGate.BusyMessage, probeResult.Error);
            Assert.Equal(0, factory.CreateCount);

            var stationReader = new StationTrialReader(
                new ThrowingScopeFactory(),
                new ProbeQueueAccess(),
                NullLogger<StationTrialReader>.Instance,
                null,
                gate);
            Assert.Equal(TrialRequestGate.BusyMessage, stationReader.UnavailableReason(1));
            var stationResult = await stationReader.ReadAsync(new Station { Id = 1, Code = "ST010" }, Connection());
            Assert.Equal(TrialRequestGate.BusyMessage, stationResult.Error);
        }
        finally
        {
            gate.Exit(key);
        }
    }

    // ---------- 解码器工具 ----------

    [Fact]
    public void Raw_words_are_hex_formatted_and_capped_for_long_blocks()
    {
        Assert.Equal("", TrialTagDecoder.FormatRawWords([]));
        Assert.Equal("0x0001 0x020B", TrialTagDecoder.FormatRawWords([1, 0x020B]));
        var longBlock = Enumerable.Range(1, 10).Select(i => (ushort)i).ToArray();
        var formatted = TrialTagDecoder.FormatRawWords(longBlock);
        Assert.Contains("0x0001", formatted);
        Assert.Contains("…（共 10 字）", formatted);
        Assert.DoesNotContain("0x0009", formatted);
    }

    [Fact]
    public void Decoder_does_not_judge_limits_for_non_measurement_purposes()
    {
        var tag = Tag(PlcDataType.Int16);
        tag.Purpose = TagPurpose.Diagnostic;
        tag.LowerLimit = 10;
        tag.UpperLimit = 20;

        var evaluation = TrialTagDecoder.EvaluateLimits(tag, 25, recipe: null);

        Assert.Equal(LimitStatus.None, evaluation.Status);
        Assert.Contains("不参与限值判定", evaluation.Message);
        Assert.False(evaluation.Limits.HasAny);
        Assert.Null(evaluation.Limits.Lower);
        Assert.Null(evaluation.Limits.Upper);
    }

    // ---------- 替身 ----------

    private static TagDefinition Tag(PlcDataType dataType) => new()
    {
        Id = 7,
        StationId = 10,
        Name = "压力",
        Address = "D100",
        DataType = dataType,
        Scale = 1,
        Unit = "MPa",
        Purpose = TagPurpose.QualityMeasurement,
        Enabled = true,
        PositionIndex = 1
    };

    private static TagTrialRequest Request(TagDefinition tag, string dataFilePath = "")
        => new(
            tag,
            new Station { Id = 10, Code = "ST010", Name = "压装工站", DataFilePath = dataFilePath },
            Connection(),
            Recipe: null,
            dataFilePath,
            DataFileFormat.Json);

    private static PlcConnection Connection() => new()
    {
        Id = 1,
        Name = "1号PLC",
        Brand = PlcBrand.Simulator,
        StringHighByteFirst = true,
        FloatWordOrder = FloatWordOrder.CDAB,
        MergeGapWords = 16,
        Enabled = true
    };

    private sealed class StubProbe : IPlcConnectionProbe
    {
        public PlcProbeResult? Result { get; set; }

        public int CallCount { get; private set; }

        public string? LastAddress { get; private set; }

        public PlcDataType LastDataType { get; private set; }

        public Task<PlcProbeResult> ReadAsync(
            PlcConnection connection,
            string? address,
            PlcDataType dataType,
            int stringLength,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastAddress = address?.Trim();
            LastDataType = dataType;
            return Task.FromResult(Result ?? new PlcProbeResult(
                DateTime.Now, 1, address?.Trim() ?? "", dataType, "0001", "1", true, null)
            { Words = [1] });
        }

        public Task<PlcConnectTestResult> TestConnectionAsync(
            PlcConnection connection,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PlcConnectTestResult(DateTime.Now, 1, true, null));
    }

    private sealed class ThrottledGate(string reason) : INonProductionWorkGate
    {
        public bool IsThrottled(int plcConnectionId, NonProductionWorkKind kind, out string? outReason)
        {
            outReason = reason;
            return true;
        }
    }

    private sealed class ProbeQueueAccess : IPlcQueueAccess
    {
        public PlcRequestQueue? Queue { get; set; }

        public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue queue, out string? reason)
        {
            queue = Queue!;
            reason = Queue is null ? "采集已关闭：PLC 连接未建立，无法试读。" : null;
            return Queue is not null;
        }
    }

    private sealed class ThrowingScopeFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new NotSupportedException("测试不提供配置库");
    }

    private sealed class CountingFactory(MemoryDriver driver) : IPlcDriverFactory
    {
        public int CreateCount { get; private set; }

        public IPlcDriver Create(PlcConnection connection)
        {
            CreateCount++;
            return driver;
        }
    }

    /// <summary>内存寄存器驱动：同时记录读取地址与写入次数。</summary>
    private sealed class MemoryDriver : IPlcDriver
    {
        private readonly Dictionary<int, ushort> _memory = new();

        public int ReadCount { get; private set; }

        public int WriteCount { get; private set; }

        public List<string> ReadAddresses { get; } = [];

        public bool IsConnected { get; set; }

        public MemoryDriver Set(int offset, params ushort[] values)
        {
            for (var i = 0; i < values.Length; i++)
            {
                _memory[offset + i] = values[i];
            }

            return this;
        }

        public PlcBrand Brand => PlcBrand.Simulator;

        public PlcCapabilities Capabilities => PlcCapabilities.Simulator;

        public bool TryParseAddress(string text, out PlcAddress address)
            => new MitsubishiAddressParser().TryParse(text, out address);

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

        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            ReadAddresses.Add($"{start.Area}{start.Offset}:{wordCount}");
            var words = new ushort[wordCount];
            for (var i = 0; i < wordCount; i++)
            {
                if (!_memory.TryGetValue(start.Offset + i, out words[i]))
                {
                    return Task.FromResult(Array.Empty<ushort>());
                }
            }

            return Task.FromResult(words);
        }

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
