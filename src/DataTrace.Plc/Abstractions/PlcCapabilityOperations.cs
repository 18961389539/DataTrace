using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;

namespace DataTrace.Plc.Abstractions;

/// <summary>
/// 统一能力门面的实现。所有 IO 都经 <see cref="PlcRequestQueue"/> 串行化，
/// 能力检查发生在任何连接/IO 之前 —— 不支持的操作不会触发重连或污染熔断状态。
/// </summary>
/// <remarks>
/// 位与字符串是"读字 + 编解码"的组合，批量读复用读计划合簇；事件号与确认复用
/// <see cref="DeviceEventProtocol"/>，事务靠队列串行 + 显式序列号。PLC 侧要求原子性的
/// 确认场景仍应走设备程序里的原子校验，而不是把读-改-写当成原子事务。
/// </remarks>
public sealed class PlcCapabilityOperations : IPlcCapabilityOperations
{
    private readonly PlcRequestQueue _queue;
    private readonly bool _ownsQueue;
    private long _sequence;

    public PlcCapabilityOperations(PlcRequestQueue queue) : this(queue, ownsQueue: false)
    {
    }

    /// <summary>直接由驱动创建门面并持有队列；<paramref name="ownsDriver"/> 决定队列是否负责释放驱动。</summary>
    public PlcCapabilityOperations(
        IPlcDriver driver,
        bool ownsDriver = false,
        Func<long>? monotonicMs = null)
        : this(new PlcRequestQueue(driver, ownsDriver, monotonicMs), ownsQueue: true)
    {
    }

    private PlcCapabilityOperations(PlcRequestQueue queue, bool ownsQueue)
    {
        _queue = queue;
        _ownsQueue = ownsQueue;
    }

    public PlcBrand Brand => _queue.Driver.Brand;

    public PlcCapabilities Capabilities => _queue.Driver.Capabilities;

    private void Guard(PlcCapability capability, string? reason = null)
    {
        var missing = Capabilities.Missing(capability);
        if (missing != PlcCapability.None)
        {
            throw new PlcCapabilityNotSupportedException(Brand, missing, reason);
        }
    }

    public async Task<ushort> ReadWordAsync(PlcAddress address, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.ReadWord);
        var words = await _queue.ReadWordsAsync(ToWordAddress(address), 1, cancellationToken).ConfigureAwait(false);
        if (words.Length == 0)
        {
            throw new PlcDriverException($"读取字 {address} 的响应为空");
        }

        return words[0];
    }

    public async Task<bool[]> ReadBitsAsync(PlcAddress start, int bitCount, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.ReadBit);
        if (!Capabilities.SupportsBitAddress)
        {
            throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.ReadBit, "驱动声明不支持位地址");
        }

        if (bitCount <= 0 || bitCount > Capabilities.MaxBitsPerRead)
        {
            throw new ArgumentOutOfRangeException(nameof(bitCount), bitCount,
                $"位数须在 1..{Capabilities.MaxBitsPerRead} 之间");
        }

        var firstBit = start.IsBit ? start.BitIndex : 0;
        if (firstBit is < 0 or > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(start), firstBit, "位索引须在 0..15 之间");
        }

        var wordCount = (firstBit + bitCount + 15) / 16;
        if (wordCount > Capabilities.MaxWordsPerRead)
        {
            throw new ArgumentOutOfRangeException(nameof(bitCount), bitCount,
                $"读取 {bitCount} 位需 {wordCount} 字，超过单次读取上限 {Capabilities.MaxWordsPerRead}");
        }

        var words = await _queue.ReadWordsAsync(ToWordAddress(start), wordCount, cancellationToken).ConfigureAwait(false);
        if (words.Length < wordCount)
        {
            throw new PlcDriverException($"读取 {bitCount} 位的响应不足 {wordCount} 字");
        }

        var bits = new bool[bitCount];
        for (var i = 0; i < bitCount; i++)
        {
            var absolute = firstBit + i;
            bits[i] = (words[absolute / 16] & (1 << (absolute % 16))) != 0;
        }

        return bits;
    }

    public async Task<string> ReadStringAsync(PlcAddress start, int charLength, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.ReadString);
        if (charLength <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(charLength), charLength, "字符长度须大于 0");
        }

        var wordCount = EncodingWordCount(charLength, Capabilities.StringEncoding);
        if (wordCount > Capabilities.MaxWordsPerRead)
        {
            throw new ArgumentOutOfRangeException(nameof(charLength), charLength,
                $"读取 {charLength} 字符需 {wordCount} 字，超过单次读取上限 {Capabilities.MaxWordsPerRead}");
        }

        var words = await _queue.ReadWordsAsync(ToWordAddress(start), wordCount, cancellationToken).ConfigureAwait(false);
        if (words.Length < wordCount)
        {
            throw new PlcDriverException($"读取 {charLength} 字符的响应不足 {wordCount} 字");
        }

        return Capabilities.StringEncoding switch
        {
            PlcStringEncoding.Ascii => ValueCodec.DecodeAscii(
                words, charLength, Capabilities.ByteOrder == PlcByteOrder.BigEndian),
            PlcStringEncoding.Utf16BigEndian or PlcStringEncoding.Utf16LittleEndian => DecodeUtf16(words, Capabilities.StringEncoding),
            _ => throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.ReadString,
                $"未知字符串编码 {Capabilities.StringEncoding}")
        };
    }

    public async Task<IReadOnlyDictionary<string, ushort[]>> ReadBatchAsync(
        IReadOnlyList<PlcBatchReadItem> items, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.BatchRead);
        var result = new Dictionary<string, ushort[]>(StringComparer.OrdinalIgnoreCase);
        if (items.Count == 0)
        {
            return result;
        }

        if (items.Count > Capabilities.MaxBatchLength)
        {
            throw new ArgumentOutOfRangeException(nameof(items), items.Count,
                $"批量条目数超过上限 {Capabilities.MaxBatchLength}");
        }

        if (items.Any(item => item.Address.Kind != AddressKind.Word || item.WordCount <= 0))
        {
            throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.BatchRead,
                "批量读取仅支持长度大于 0 的字地址");
        }

        if (items.Select(item => item.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
        {
            throw new ArgumentException("批量读取的 Key 必须唯一", nameof(items));
        }

        var plan = ReadPlanBuilder.Build(
            items.Select(item => new AddressReadRequest
            {
                Key = item.Key,
                Address = item.Address,
                WordCount = item.WordCount
            }),
            Capabilities.MaxWordsPerRead,
            mergeGapWords: 0);

        var blockData = new ushort[plan.Blocks.Count][];
        for (var i = 0; i < plan.Blocks.Count; i++)
        {
            blockData[i] = await _queue.ReadWordsAsync(
                plan.Blocks[i].StartAddress(), plan.Blocks[i].WordCount, cancellationToken).ConfigureAwait(false);
        }

        foreach (var item in items)
        {
            result[item.Key] = plan.GetWords(item.Key, blockData);
        }

        return result;
    }

    public Task WriteWordAsync(PlcAddress address, ushort value, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.WriteWord);
        return _queue.WriteWordsAsync(ToWordAddress(address), [value], cancellationToken);
    }

    public async Task WriteBitAsync(PlcAddress address, bool value, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.WriteBit);
        if (!Capabilities.SupportsBitAddress)
        {
            throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.WriteBit, "驱动声明不支持位地址");
        }

        if ((Brand == PlcBrand.ModbusTcp && address.Area is "INPUT" or "DISCRETE")
            || (Brand is PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp && address.Area.Equals("X", StringComparison.OrdinalIgnoreCase)))
        {
            throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.WriteBit,
                $"{address.Area} 区只读，不可写入");
        }

        var step = address.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        if (address.Offset < 0 || address.Offset % step != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(address), address.Offset,
                "字节单位的位地址必须落在偶数字节边界");
        }

        var firstBit = address.IsBit ? address.BitIndex : 0;
        if (firstBit is < 0 or > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(address), firstBit, "位索引须在 0..15 之间");
        }

        var wordAddress = ToWordAddress(address, address.Offset / step);
        var words = await _queue.ReadWordsAsync(wordAddress, 1, cancellationToken).ConfigureAwait(false);
        if (words.Length == 0)
        {
            throw new PlcDriverException($"写入位 {address} 前的读取响应为空");
        }

        var mask = (ushort)(1 << firstBit);
        var updated = value ? (ushort)(words[0] | mask) : (ushort)(words[0] & ~mask);
        await _queue.WriteWordsAsync(wordAddress, [updated], cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> WriteConfirmationAsync(
        Station station, long eventId, short resultCode, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.WriteConfirmation | PlcCapability.EventId);
        if (!DeviceEventProtocol.Enabled(station))
        {
            throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.WriteConfirmation,
                "工站未配置事件号/确认请求/确认回执地址");
        }

        return await DeviceEventProtocol.ConfirmAsync(_queue, station, eventId, resultCode, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<long> ReadEventIdAsync(Station station, CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.EventId);
        if (string.IsNullOrWhiteSpace(station.EventIdAddress))
        {
            throw new PlcCapabilityNotSupportedException(Brand, PlcCapability.EventId, "工站未配置事件号地址");
        }

        return DeviceEventProtocol.ReadIdentityAsync(_queue, station.EventIdAddress, cancellationToken);
    }

    public async Task<long> WriteTransactionAsync(
        PlcAddress start,
        ushort[] words,
        PlcAddress? sequenceAddress = null,
        CancellationToken cancellationToken = default)
    {
        Guard(PlcCapability.Transaction | PlcCapability.WriteWord);
        if (words.Length == 0)
        {
            throw new ArgumentException("事务负载不能为空", nameof(words));
        }

        if (sequenceAddress is not null && words.Length + 2 > Capabilities.MaxWordsPerWrite)
        {
            throw new ArgumentOutOfRangeException(nameof(words),
                $"负载 {words.Length} 字 + 序列号 2 字超过单次写入上限 {Capabilities.MaxWordsPerWrite}");
        }

        var sequence = Interlocked.Increment(ref _sequence);
        await _queue.WriteWordsAsync(ToWordAddress(start), words, cancellationToken).ConfigureAwait(false);
        if (sequenceAddress is not null)
        {
            await _queue.WriteWordsAsync(
                ToWordAddress(sequenceAddress),
                [(ushort)sequence, (ushort)(sequence >> 16)],
                cancellationToken).ConfigureAwait(false);
        }

        return sequence;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsQueue)
        {
            await _queue.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static int EncodingWordCount(int charLength, PlcStringEncoding encoding) => encoding switch
    {
        PlcStringEncoding.Ascii => (charLength + 1) / 2,
        PlcStringEncoding.Utf16BigEndian or PlcStringEncoding.Utf16LittleEndian => (charLength * 2 + 1) / 2,
        _ => throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "未知字符串编码")
    };

    /// <summary>
    /// 位地址要按字读取：字节单位且 DB 区必须保留 "DB108.4" 的点分形式，
    /// 直接拼 "DB1084" 会被驱动解析成另一个块号。
    /// </summary>
    private static PlcAddress ToWordAddress(PlcAddress address, int? overrideOffset = null)
    {
        var offset = overrideOffset ?? address.Offset;
        var text = address.OffsetUnit == OffsetUnit.Byte
            && address.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
            ? $"{address.Area}.{offset}"
            : $"{address.Area}{offset}";
        return new PlcAddress(address.Area, offset, -1, AddressKind.Word, text, address.OffsetUnit);
    }

    private static string DecodeUtf16(ushort[] words, PlcStringEncoding encoding)
    {
        var bytes = new byte[words.Length * 2];
        var highFirst = encoding == PlcStringEncoding.Utf16BigEndian;
        for (var i = 0; i < words.Length; i++)
        {
            bytes[i * 2] = highFirst ? (byte)(words[i] >> 8) : (byte)words[i];
            bytes[i * 2 + 1] = highFirst ? (byte)words[i] : (byte)(words[i] >> 8);
        }

        var text = highFirst ? Encoding.BigEndianUnicode.GetString(bytes) : Encoding.Unicode.GetString(bytes);
        var zero = text.IndexOf('\0');
        if (zero >= 0)
        {
            text = text[..zero];
        }

        return text.Trim();
    }
}
