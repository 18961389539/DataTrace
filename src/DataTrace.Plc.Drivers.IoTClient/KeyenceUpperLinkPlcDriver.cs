using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;

namespace DataTrace.Plc.Drivers.IoTClient;

/// <summary>
/// 基恩士 KV 系列上位链路（ASCII，TCP 8501）驱动。
/// </summary>
/// <remarks>
/// 命令格式来自 KV 上位链路手册：
/// 读：<c>RDS DM100.U 2 CR</c>；写：<c>WRS DM100.U 2 100 200 CR</c>。
/// 响应以 CRLF 结束，读成功返回值以空格分隔，写成功返回 <c>OK</c>，
/// 设备错误返回 <c>E0/E1/E2/E5/E6</c>。
/// 协议一次只接受一条命令，因此连接与全部读写经单一门闩串行。
/// </remarks>
public sealed class KeyenceUpperLinkPlcDriver : IPlcDriver, IPlcDriverDiagnostics
{
    private const int MaxWordsPerCommand = 160;

    private readonly PlcConnection _connection;
    private readonly KeyenceKvAddressParser _parser = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _client;
    private NetworkStream? _stream;
    private volatile bool _connected;
    private int _disposed;
    private long _lastConnectElapsedMs;
    private long _lastReadElapsedMs;
    private long _lastWriteElapsedMs;
    private PlcCancellationOutcome? _lastCancellationOutcome;

    public KeyenceUpperLinkPlcDriver(PlcConnection connection)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    }

    public PlcBrand Brand => PlcBrand.KeyenceKv;

    public PlcCapabilities Capabilities => PlcCapabilities.KeyenceKv;

    public bool IsConnected => _connected;

    public long LastConnectElapsedMs => Interlocked.Read(ref _lastConnectElapsedMs);

    public long LastReadElapsedMs => Interlocked.Read(ref _lastReadElapsedMs);

    public long LastWriteElapsedMs => Interlocked.Read(ref _lastWriteElapsedMs);

    public bool HasPendingUnderlyingOperation => false;

    public PlcCancellationOutcome? LastCancellationOutcome => _lastCancellationOutcome;

    public bool TryParseAddress(string text, out PlcAddress address) => _parser.TryParse(text, out address);

    public Task ConnectAsync(CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync<bool>(async ct =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                Close();
                _client = new TcpClient { NoDelay = true };
                using var timeout = CreateTimeout(ct);
                await _client.ConnectAsync(_connection.Host, _connection.Port, timeout.Token).ConfigureAwait(false);
                _stream = _client.GetStream();
                _connected = true;
                sw.Stop();
                Interlocked.Exchange(ref _lastConnectElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverConnect(sw.ElapsedMilliseconds, Brand.ToString(), true);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastConnectElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverConnect(sw.ElapsedMilliseconds, Brand.ToString(), false);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastConnectElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverConnect(sw.ElapsedMilliseconds, Brand.ToString(), false);
                var message = ex is OperationCanceledException
                    ? $"PLC 连接超时（{TimeoutMs} ms）"
                    : $"PLC 连接失败：{ex.Message}";
                throw new PlcDriverException(message, ex);
            }
        }, cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync<bool>(_ =>
        {
            _connected = false;
            Close();
            return Task.FromResult(true);
        }, cancellationToken);

    public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync(async ct =>
        {
            ValidateRequest(start, wordCount, "读取");
            var sw = Stopwatch.StartNew();
            try
            {
                await EnsureOpenAsync(ct).ConfigureAwait(false);
                var command = BuildReadCommand(start, wordCount);
                await WriteCommandAsync(command, ct).ConfigureAwait(false);
                var response = await ReadResponseLineAsync(ct).ConfigureAwait(false);
                var words = ParseReadResponse(response, wordCount);
                sw.Stop();
                Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), true);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                return words;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), false);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), false);
                var message = ex is OperationCanceledException
                    ? $"PLC 读取超时（{TimeoutMs} ms）"
                    : ex is PlcDriverException ? ex.Message : $"PLC 读取失败：{ex.Message}";
                throw new PlcDriverException(message, ex);
            }
        }, cancellationToken);

    public Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(address);
            var sw = Stopwatch.StartNew();
            try
            {
                await EnsureOpenAsync(ct).ConfigureAwait(false);
                var isPureBit = address.IsBit && PlcAddressRanges.For(PlcBrand.KeyenceKv, address.Area)?.IsBitArea == true;
                if (isPureBit)
                {
                    var command = FormattableString.Invariant($"RD {DeviceAddress(address)}\r");
                    await WriteCommandAsync(command, ct).ConfigureAwait(false);
                    var response = (await ReadResponseLineAsync(ct).ConfigureAwait(false)).Trim();
                    if (IsErrorResponse(response))
                    {
                        throw new PlcDriverException(FormatErrorResponse(response));
                    }

                    var words = ParseReadResponse(response, 1);
                    sw.Stop();
                    Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                    PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), true);
                    _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                    return words[0] != 0;
                }

                var wordTarget = address.IsBit
                    ? new PlcAddress(address.Area, address.Offset, -1, AddressKind.Word, $"{address.Area}{address.Offset}", address.OffsetUnit)
                    : address;
                ValidateRequest(wordTarget, 1, "位读取");
                var wordCmd = BuildReadCommand(wordTarget, 1);
                await WriteCommandAsync(wordCmd, ct).ConfigureAwait(false);
                var wordResp = await ReadResponseLineAsync(ct).ConfigureAwait(false);
                var readWords = ParseReadResponse(wordResp, 1);
                sw.Stop();
                Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), true);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                if (!address.IsBit)
                {
                    return readWords[0] != 0;
                }

                var bitIndex = Math.Clamp(address.BitIndex, 0, 15);
                return (readWords[0] & (1 << bitIndex)) != 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), false);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastReadElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverRead(sw.ElapsedMilliseconds, Brand.ToString(), false);
                var message = ex is OperationCanceledException
                    ? $"PLC 位读取超时（{TimeoutMs} ms）"
                    : ex is PlcDriverException ? ex.Message : $"PLC 位读取失败：{ex.Message}";
                throw new PlcDriverException(message, ex);
            }
        }, cancellationToken);

    public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync(async ct =>
        {
            ArgumentNullException.ThrowIfNull(words);
            ValidateRequest(start, words.Length, "写入");
            var sw = Stopwatch.StartNew();
            try
            {
                await EnsureOpenAsync(ct).ConfigureAwait(false);
                var command = BuildWriteCommand(start, words);
                await WriteCommandAsync(command, ct).ConfigureAwait(false);
                var response = await ReadResponseLineAsync(ct).ConfigureAwait(false);
                if (!string.Equals(response.Trim(), "OK", StringComparison.OrdinalIgnoreCase))
                {
                    throw new PlcDriverException(FormatErrorResponse(response));
                }

                sw.Stop();
                Interlocked.Exchange(ref _lastWriteElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverWrite(sw.ElapsedMilliseconds, Brand.ToString(), true);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastWriteElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverWrite(sw.ElapsedMilliseconds, Brand.ToString(), false);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                Close();
                sw.Stop();
                Interlocked.Exchange(ref _lastWriteElapsedMs, sw.ElapsedMilliseconds);
                PlcMetrics.RecordDriverWrite(sw.ElapsedMilliseconds, Brand.ToString(), false);
                var message = ex is OperationCanceledException
                    ? $"PLC 写入超时（{TimeoutMs} ms）"
                    : ex is PlcDriverException ? ex.Message : $"PLC 写入失败：{ex.Message}";
                throw new PlcDriverException(message, ex);
            }
        }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            try
            {
                _connected = false;
                Close();
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (TimeoutException)
        {
            Close();
        }
        catch (ObjectDisposedException)
        {
        }

        _gate.Dispose();
    }

    private int TimeoutMs => _connection.TimeoutMs > 0 ? _connection.TimeoutMs : 2000;

    private CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeoutMs);
        return cts;
    }

    private static void ValidateRequest(PlcAddress start, int wordCount, string action)
    {
        if (start.IsBit)
        {
            throw new PlcDriverException($"{action}仅支持字地址 {start.Area}{start.Offset}，请改用字地址");
        }

        if (wordCount <= 0 || wordCount > MaxWordsPerCommand)
        {
            throw new PlcDriverException($"{action}字数 {wordCount} 超出基恩士 KV 单次上限 {MaxWordsPerCommand} 字");
        }
    }

    private async Task EnsureOpenAsync(CancellationToken cancellationToken)
    {
        if (_client is null || !_connected)
        {
            await ConnectCoreAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Close();
        _client = new TcpClient { NoDelay = true };
        using var timeout = CreateTimeout(cancellationToken);
        try
        {
            await _client.ConnectAsync(_connection.Host, _connection.Port, timeout.Token).ConfigureAwait(false);
            _stream = _client.GetStream();
            _connected = true;
        }
        catch
        {
            _connected = false;
            Close();
            throw;
        }
    }

    private void Close()
    {
        try
        {
            _stream?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _stream = null;
        }

        try
        {
            _client?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _client = null;
        }
    }

    internal static string BuildReadCommand(PlcAddress start, int wordCount)
        => FormattableString.Invariant($"RDS {DeviceAddress(start)}.U {wordCount}\r");

    internal static string BuildWriteCommand(PlcAddress start, ushort[] words)
    {
        var data = string.Join(' ', words.Select(word => word.ToString(CultureInfo.InvariantCulture)));
        return FormattableString.Invariant($"WRS {DeviceAddress(start)}.U {words.Length} {data}\r");
    }

    internal static ushort[] ParseReadResponse(string response, int wordCount)
    {
        var text = response.Trim();
        if (text.Length == 0)
        {
            throw new PlcDriverException("PLC 读取失败：响应为空");
        }

        if (IsErrorResponse(text))
        {
            throw new PlcDriverException(FormatErrorResponse(text));
        }

        var parts = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < wordCount)
        {
            throw new PlcDriverException(
                $"PLC 响应数量不足：请求 {wordCount} 字，实收 {parts.Length} 个值");
        }

        var words = new ushort[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                || value is < 0 or > ushort.MaxValue)
            {
                throw new PlcDriverException($"PLC 读取值无法解析为 16 位无符号整数：{parts[i]}");
            }

            words[i] = (ushort)value;
        }

        return words;
    }

    private static bool IsErrorResponse(string text)
        => text.Length == 2 && text[0] is 'E' or 'e' && char.IsDigit(text[1]);

    internal static string FormatErrorResponse(string response)
    {
        var code = response.Trim().ToUpperInvariant();
        var meaning = code switch
        {
            "E0" => "设备编号异常",
            "E1" => "命令异常",
            "E2" => "程序未注册",
            "E5" => "PLC 本体错误",
            "E6" => "无注释",
            _ => "未知错误"
        };
        return $"PLC 返回错误 {code}：{meaning}";
    }

    private static string DeviceAddress(PlcAddress address)
    {
        var area = string.IsNullOrWhiteSpace(address.Area) ? "DM" : address.Area.ToUpperInvariant();
        return $"{area}{address.Offset.ToString(CultureInfo.InvariantCulture)}";
    }

    private async Task WriteCommandAsync(string command, CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new IOException("PLC 连接未建立");
        var bytes = Encoding.ASCII.GetBytes(command);
        using var timeout = CreateTimeout(cancellationToken);
        await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task<string> ReadResponseLineAsync(CancellationToken cancellationToken)
    {
        var stream = _stream ?? throw new IOException("PLC 连接未建立");
        using var timeout = CreateTimeout(cancellationToken);
        var buffer = new byte[1];
        using var line = new MemoryStream();
        while (line.Length < 65536)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("PLC 连接已断开");
            }

            var value = buffer[0];
            if (value == (byte)'\n')
            {
                break;
            }

            if (value != (byte)'\r')
            {
                line.WriteByte(value);
            }
        }

        if (line.Length == 0)
        {
            throw new PlcDriverException("PLC 读取失败：响应为空");
        }

        return Encoding.ASCII.GetString(line.ToArray());
    }

    private async Task<T> ExecuteUnderGateAsync<T>(
        Func<CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KeyenceUpperLinkPlcDriver));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await body(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
