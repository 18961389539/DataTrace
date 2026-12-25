using System.Globalization;
using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Queue;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>PLC 连接页的单地址读取测试结果。</summary>
/// <param name="UsedCollectorQueue">
/// true 表示走采集器已经持有的连接；false 表示临时连了一次；null 表示还没开始连。
/// </param>
public sealed record PlcProbeResult(
    DateTime At,
    long ElapsedMs,
    string Address,
    PlcDataType DataType,
    string RawText,
    string Display,
    bool? UsedCollectorQueue,
    string? Error)
{
    public bool Ok => Error is null;

    /// <summary>原始寄存器字，便于与解码值并列核对。</summary>
    public ushort[] Words { get; init; } = [];

    /// <summary>工程单位；读取测试不配置单位时为空。</summary>
    public string Unit { get; init; } = "";

    /// <summary>本次读取覆盖的数据块边界（区域、起止偏移、字数）。</summary>
    public string BlockBoundary { get; init; } = "";

    /// <summary>采用的字节序/字序说明。</summary>
    public string ByteOrder { get; init; } = "";

    public long BlockReadMs { get; init; }

    public long PointReadMs { get; init; }

    /// <summary>
    /// 带小数的端到端耗时（毫秒），供界面显示「3.2 ms」这类通信耗时。
    /// 0 表示调用方未提供，显示时回退到取整的 <see cref="ElapsedMs"/>。
    /// </summary>
    public double ElapsedPreciseMs { get; init; }

    /// <summary>同一静态样本的逐点读与块读是否一致；单字地址天然一致。</summary>
    public bool? PointVsBlockMatch { get; init; }

    public string PointVsBlockDetail { get; init; } = "";
}

/// <summary>PLC 连接测试结果：只验证能否建立连接，不读地址、不写 PLC。</summary>
public sealed record PlcConnectTestResult(
    DateTime At,
    long ElapsedMs,
    bool? UsedCollectorQueue,
    string? Error)
{
    public bool Ok => Error is null;
}

/// <summary>设备报警位/字地址的只读单点试读结果（如 M10 = True）。</summary>
public sealed record PlcBitProbeResult(
    DateTime At,
    long ElapsedMs,
    string Address,
    bool? Value,
    string RawText,
    bool? UsedCollectorQueue,
    string? Error)
{
    public bool Ok => Error is null && Value is not null;
}

/// <summary>
/// 对一条已保存的 PLC 连接做一次只读读取。
/// </summary>
/// <remarks>
/// 采集器已经占用这台 PLC 时必须复用它的队列：再开一条套接字会和扫描抢连接。
/// 没有队列（采集关闭、连接停用或尚未建连）时才临时连一次，读完即断开。
/// 模拟器驱动按连接 Id 共享，临时读取不能断开或释放它。
/// </remarks>
public interface IPlcConnectionProbe
{
    Task<PlcProbeResult> ReadAsync(
        PlcConnection connection,
        string? address,
        PlcDataType dataType,
        int stringLength,
        CancellationToken cancellationToken = default);

    /// <summary>只读试读一条设备报警位/字地址（支持 M10、D100.3、DB1.DBX0.0 等）。</summary>
    Task<PlcBitProbeResult> ReadBitAsync(
        PlcConnection connection,
        string? address,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new PlcBitProbeResult(
            DateTime.Now, 0, address?.Trim() ?? "", null, "—", null, "当前环境未实现位地址单点试读。"));

    /// <summary>连接测试：验证能否连上 PLC，不读地址也不写寄存器。</summary>
    Task<PlcConnectTestResult> TestConnectionAsync(
        PlcConnection connection,
        CancellationToken cancellationToken = default);
}

public sealed class PlcConnectionProbe : IPlcConnectionProbe
{
    /// <summary>PLC 未连接时会先重连（3 次 × 2 秒），必须有个头。</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const int MaxStringChars = 64;

    private const int MaxRawWords = 8;

    /// <summary>
    /// 试读统一走低配额通道：正式采集（高/普通优先级）先拿到 PLC，试读只占用剩余窗口。
    /// </summary>
    private const PlcQueuePriority TrialReadPriority = PlcQueuePriority.Low;

    private readonly IPlcQueueAccess _queues;
    private readonly IPlcDriverFactory _drivers;
    private readonly ILogger<PlcConnectionProbe> _logger;
    private readonly INonProductionWorkGate _nonProductionGate;
    private readonly TrialRequestGate _requests;

    public PlcConnectionProbe(
        IPlcQueueAccess queues,
        IPlcDriverFactory drivers,
        ILogger<PlcConnectionProbe> logger,
        INonProductionWorkGate? nonProductionGate = null,
        TrialRequestGate? requests = null)
    {
        _queues = queues;
        _drivers = drivers;
        _logger = logger;
        _nonProductionGate = nonProductionGate ?? AlwaysOpenNonProductionWorkGate.Instance;
        _requests = requests ?? new TrialRequestGate();
    }

    public async Task<PlcProbeResult> ReadAsync(
        PlcConnection connection,
        string? address,
        PlcDataType dataType,
        int stringLength,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var at = DateTime.Now;
        var sw = Stopwatch.StartNew();
        var addressText = address?.Trim() ?? "";
        if (_nonProductionGate.IsThrottled(connection.Id, NonProductionWorkKind.TrialRead, out var throttleReason))
        {
            return Failed(at, sw, addressText, dataType, null, throttleReason ?? "慢工站/积压期间已暂停非生产读取测试。");
        }

        // 同一台 PLC 同时只允许一个试读请求在途：与工站试读、点位单点试读共用闸门，
        // 后到者直接拒绝，避免两个试读互相抢队列让读数看起来像"地址读不到"。
        var gateKey = TrialRequestGate.PlcKey(connection.Id);
        if (!_requests.TryEnter(gateKey, out var busyReason))
        {
            return Failed(at, sw, addressText, dataType, null, busyReason ?? TrialRequestGate.BusyMessage);
        }

        try
        {
            return await ReadCoreAsync(connection, addressText, dataType, stringLength, at, sw, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _requests.Exit(gateKey);
        }
    }

    private async Task<PlcProbeResult> ReadCoreAsync(
        PlcConnection connection,
        string addressText,
        PlcDataType dataType,
        int stringLength,
        DateTime at,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var capability = PlcConnectionCapabilityTable.For(connection);

        var chars = dataType == PlcDataType.String ? Math.Clamp(stringLength, 1, MaxStringChars) : 0;
        if (!capability.TryValidateAddress(
                addressText, dataType, chars, out var parsed, out var invalid))
        {
            return Failed(at, sw, addressText, dataType, null, invalid ?? "地址无效");
        }

        var wordCount = ValueCodec.WordCountOf(dataType, chars);
        bool? usedQueue = null;
        using var timeout = new CancellationTokenSource(Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            ushort[] words;
            ushort[] pointWords;
            long blockMs;
            long pointMs;
            if (_queues.TryGetTrialQueue(connection.Id, out var queue, out _))
            {
                usedQueue = true;
                if (queue.IsCoolingDown)
                {
                    return Failed(at, sw, addressText, dataType, true, "这台 PLC 正在断线冷却，请稍后再试。");
                }

                var blockSw = Stopwatch.StartNew();
                // 试读是非生产工作：走低配额通道，把高优先级额度留给正式采集/回写。
                words = await queue.ReadWordsAsync(
                    parsed, wordCount, TrialReadPriority, linked.Token).ConfigureAwait(false);
                blockSw.Stop();
                blockMs = blockSw.ElapsedMilliseconds;
                (pointWords, pointMs) = await ReadPointByPointAsync(
                    (addr, count, token) => queue.ReadWordsAsync(addr, count, TrialReadPriority, token),
                    parsed, wordCount, blockMs, linked.Token).ConfigureAwait(false);
            }
            else
            {
                usedQueue = false;
                (words, pointWords, blockMs, pointMs) = await ReadTemporaryAsync(
                    connection, parsed, wordCount, linked.Token).ConfigureAwait(false);
            }

            if (words.Length < wordCount)
            {
                return Failed(at, sw, addressText, dataType, usedQueue, $"读回 {words.Length} 个字，需要 {wordCount} 个。");
            }

            var pointMatch = wordCount <= 1 || pointWords.SequenceEqual(words);
            var pointDetail = wordCount <= 1
                ? "单字地址：逐点读与块读为同一次请求"
                : pointMatch
                    ? $"一致（逐点 {pointMs} ms / 块读 {blockMs} ms）"
                    : $"不一致（逐点 {pointWords.Length} 字 / 块读 {words.Length} 字）";

            return new PlcProbeResult(
                at,
                sw.ElapsedMilliseconds,
                addressText,
                dataType,
                FormatRaw(words),
                Format(words, dataType, connection, chars),
                usedQueue,
                null)
            {
                Words = words,
                Unit = "",
                BlockBoundary = FormatBlockBoundary(parsed, wordCount, connection.Brand),
                ByteOrder = capability.ByteOrderText,
                BlockReadMs = blockMs,
                PointReadMs = pointMs,
                PointVsBlockMatch = pointMatch,
                PointVsBlockDetail = pointDetail,
                ElapsedPreciseMs = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failed(at, sw, addressText, dataType, usedQueue, "读取超时（超过 10 秒）。");
        }
        catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException or TimeoutException or IOException or NotSupportedException)
        {
            _logger.LogInformation(ex, "PLC 读取测试失败 {Connection} {Address}", connection.Name, addressText);
            return Failed(at, sw, addressText, dataType, usedQueue, ex.Message);
        }
    }

    public async Task<PlcConnectTestResult> TestConnectionAsync(
        PlcConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var at = DateTime.Now;
        var sw = Stopwatch.StartNew();
        bool? usedQueue = null;
        using var timeout = new CancellationTokenSource(Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            if (_queues.TryGetTrialQueue(connection.Id, out var queue, out _))
            {
                usedQueue = true;
                if (queue.IsCoolingDown)
                {
                    return FailedConnect(at, sw, usedQueue, "这台 PLC 正在断线冷却，请稍后再试。");
                }

                if (!queue.Driver.IsConnected)
                {
                    await queue.Driver.ConnectAsync(linked.Token).ConfigureAwait(false);
                }

                return new PlcConnectTestResult(at, sw.ElapsedMilliseconds, usedQueue, null);
            }

            usedQueue = false;
            var driver = _drivers.Create(connection);
            var shared = connection.Brand == PlcBrand.Simulator;
            try
            {
                await driver.ConnectAsync(linked.Token).ConfigureAwait(false);
                return new PlcConnectTestResult(at, sw.ElapsedMilliseconds, usedQueue, null);
            }
            finally
            {
                if (!shared)
                {
                    try
                    {
                        await driver.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "连接测试断开临时连接时失败 {Connection}", connection.Name);
                    }

                    await driver.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return FailedConnect(at, sw, usedQueue, "连接超时（超过 10 秒）。");
        }
        catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException or TimeoutException or IOException or NotSupportedException)
        {
            _logger.LogInformation(ex, "PLC 连接测试失败 {Connection}", connection.Name);
            return FailedConnect(at, sw, usedQueue, ex.Message);
        }
    }

    public async Task<PlcBitProbeResult> ReadBitAsync(
        PlcConnection connection,
        string? address,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var at = DateTime.Now;
        var sw = Stopwatch.StartNew();
        var addressText = address?.Trim() ?? "";
        if (_nonProductionGate.IsThrottled(connection.Id, NonProductionWorkKind.TrialRead, out var throttleReason))
        {
            return FailedBit(at, sw, addressText, null, throttleReason ?? "慢工站/积压期间已暂停非生产读取测试。");
        }

        if (!PlcAddressValidator.TryValidateBitOrWord(connection.Brand, addressText, out var parsed, out var invalid))
        {
            return FailedBit(at, sw, addressText, null, invalid ?? "地址无效");
        }

        var gateKey = TrialRequestGate.PlcKey(connection.Id);
        if (!_requests.TryEnter(gateKey, out var busyReason))
        {
            return FailedBit(at, sw, addressText, null, busyReason ?? TrialRequestGate.BusyMessage);
        }

        bool? usedQueue = null;
        using var timeout = new CancellationTokenSource(Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            bool value;
            if (_queues.TryGetTrialQueue(connection.Id, out var queue, out _))
            {
                usedQueue = true;
                if (queue.IsCoolingDown)
                {
                    return FailedBit(at, sw, addressText, true, "这台 PLC 正在断线冷却，请稍后再试。");
                }

                value = await queue.ReadBitAsync(parsed, TrialReadPriority, linked.Token).ConfigureAwait(false);
            }
            else
            {
                usedQueue = false;
                var driver = _drivers.Create(connection);
                var shared = connection.Brand == PlcBrand.Simulator;
                try
                {
                    await driver.ConnectAsync(linked.Token).ConfigureAwait(false);
                    value = await driver.ReadBitAsync(parsed, linked.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (!shared)
                    {
                        try
                        {
                            await driver.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "位地址试读断开临时连接时失败 {Connection}", connection.Name);
                        }

                        await driver.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            return new PlcBitProbeResult(
                at,
                sw.ElapsedMilliseconds,
                addressText,
                value,
                value ? "True (1)" : "False (0)",
                usedQueue,
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return FailedBit(at, sw, addressText, usedQueue, "读取超时（超过 10 秒）。");
        }
        catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException or TimeoutException or IOException or NotSupportedException)
        {
            _logger.LogInformation(ex, "PLC 位地址试读失败 {Connection} {Address}", connection.Name, addressText);
            return FailedBit(at, sw, addressText, usedQueue, ex.Message);
        }
        finally
        {
            _requests.Exit(gateKey);
        }
    }

    private static PlcBitProbeResult FailedBit(
        DateTime at,
        Stopwatch sw,
        string address,
        bool? usedQueue,
        string error)
        => new(at, sw.ElapsedMilliseconds, address, null, "—", usedQueue, error);

    private static PlcConnectTestResult FailedConnect(
        DateTime at,
        Stopwatch sw,
        bool? usedQueue,
        string error)
        => new(at, sw.ElapsedMilliseconds, usedQueue, error);

    /// <summary>
    /// 采集器没有这条连接的队列时，单独连一次。
    /// </summary>
    /// <remarks>
    /// 模拟器实例按连接 Id 放在目录里，采集器稍后还会拿同一个对象。
    /// 这里断开或释放它，会把目录里的那一份拆掉。
    /// </remarks>
    private async Task<(ushort[] Block, ushort[] Point, long BlockMs, long PointMs)> ReadTemporaryAsync(
        PlcConnection connection,
        PlcAddress parsed,
        int wordCount,
        CancellationToken cancellationToken)
    {
        var driver = _drivers.Create(connection);
        var shared = connection.Brand == PlcBrand.Simulator;
        try
        {
            await driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
            var blockSw = Stopwatch.StartNew();
            var block = await driver.ReadWordsAsync(parsed, wordCount, cancellationToken).ConfigureAwait(false);
            blockSw.Stop();
            var blockMs = blockSw.ElapsedMilliseconds;
            var (point, pointMs) = await ReadPointByPointAsync(
                (addr, count, token) => driver.ReadWordsAsync(addr, count, token),
                parsed, wordCount, blockMs, cancellationToken).ConfigureAwait(false);
            return (block, point, blockMs, pointMs);
        }
        finally
        {
            if (!shared)
            {
                try
                {
                    await driver.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "读取测试断开临时连接时失败 {Connection}", connection.Name);
                }

                await driver.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<(ushort[] Words, long ElapsedMs)> ReadPointByPointAsync(
        Func<PlcAddress, int, CancellationToken, Task<ushort[]>> read,
        PlcAddress parsed,
        int wordCount,
        long blockMs,
        CancellationToken cancellationToken)
    {
        if (wordCount <= 1)
        {
            // 单字地址的逐点读与块读就是同一次请求。
            return (Array.Empty<ushort>(), blockMs);
        }

        var words = new ushort[wordCount];
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < wordCount; i++)
        {
            var part = await read(WordAt(parsed, i), 1, cancellationToken).ConfigureAwait(false);
            if (part.Length < 1)
            {
                throw new PlcDriverException($"逐点读 {Describe(WordAt(parsed, i))} 响应不足 1 字");
            }

            words[i] = part[0];
        }

        sw.Stop();
        return (words, sw.ElapsedMilliseconds);
    }

    private static PlcAddress WordAt(PlcAddress parsed, int index)
    {
        var stride = parsed.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        var offset = parsed.Offset + index * stride;
        var text = parsed.OffsetUnit == OffsetUnit.Byte
                   && parsed.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
            ? $"{parsed.Area}.{offset}"
            : $"{parsed.Area}{offset}";
        return new PlcAddress(parsed.Area, offset, -1, AddressKind.Word, text, parsed.OffsetUnit)
        {
            RawInput = text
        };
    }

    private static string Describe(PlcAddress address)
        => string.IsNullOrWhiteSpace(address.Original) ? $"{address.Area}{address.Offset}" : address.Original;

    private static string FormatBlockBoundary(PlcAddress parsed, int wordCount, PlcBrand brand)
    {
        var stride = parsed.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        var start = parsed.Offset;
        var end = parsed.Offset + Math.Max(0, wordCount - 1) * stride;
        if (brand == PlcBrand.SiemensS7 && parsed.OffsetUnit == OffsetUnit.Byte)
        {
            return $"{parsed.Area} 字节 {start}–{end}（{wordCount} 字 / {wordCount * 2} 字节）";
        }

        return $"{parsed.Area} {start}–{end}（{wordCount} 字）";
    }

    private static string Format(ushort[] words, PlcDataType dataType, PlcConnection connection, int stringLength)
    {
        if (dataType == PlcDataType.String)
        {
            return ValueCodec.DecodeAscii(words, stringLength, connection.StringHighByteFirst);
        }

        var number = ValueCodec.DecodeNumeric(words, dataType, connection.FloatWordOrder, 1, 0);
        if (dataType is PlcDataType.Bool or PlcDataType.Int16 or PlcDataType.Int32)
        {
            return ((long)number).ToString(CultureInfo.InvariantCulture);
        }

        return number.ToString("G", CultureInfo.InvariantCulture);
    }

    private static string FormatRaw(IReadOnlyList<ushort> words)
    {
        var shown = words.Take(MaxRawWords).Select(word => word.ToString("X4", CultureInfo.InvariantCulture));
        var text = string.Join(' ', shown);
        return words.Count > MaxRawWords ? text + " …" : text;
    }

    private static PlcProbeResult Failed(
        DateTime at,
        Stopwatch sw,
        string address,
        PlcDataType dataType,
        bool? usedQueue,
        string error)
        => new(at, sw.ElapsedMilliseconds, address, dataType, "", "", usedQueue, error)
        {
            ElapsedPreciseMs = sw.Elapsed.TotalMilliseconds
        };
}
