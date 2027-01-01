using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using IoTClient;
using IoTClient.Clients.Modbus;
using IoTClient.Clients.PLC;
using IoTClient.Common.Enums;
using IoTClient.Enums;

namespace DataTrace.Plc.Drivers.IoTClient;

public sealed class IoTClientDriverFactory : IPhysicalPlcDriverFactory
{
    public bool CanCreate(PlcBrand brand) => brand is PlcBrand.MitsubishiMc3E or PlcBrand.SiemensS7
        or PlcBrand.ModbusTcp or PlcBrand.OmronFins or PlcBrand.KeyenceKv or PlcBrand.InovanceH5U
        or PlcBrand.XinjeModbusTcp;

    public IPlcDriver Create(PlcConnection connection)
        => connection.Brand == PlcBrand.KeyenceKv
            ? new KeyenceUpperLinkPlcDriver(connection)
            : new IoTClientPlcDriver(connection);
}

public sealed class IoTClientPlcDriver : IPlcDriver, IPlcDriverDiagnostics
{
    private readonly PlcConnection _connection;
    private readonly IAddressParser _parser;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private object? _client;
    private volatile bool _connected;
    private int _disposed;
    private volatile Task? _pendingUnderlying;
    private long _lastConnectElapsedMs;
    private long _lastReadElapsedMs;
    private long _lastWriteElapsedMs;
    private PlcCancellationOutcome? _lastCancellationOutcome;

    public IoTClientPlcDriver(PlcConnection connection)
    {
        _connection = connection;
        _parser = AddressParsers.For(connection.Brand);
    }

    public PlcBrand Brand => _connection.Brand;

    public PlcCapabilities Capabilities => PlcCapabilities.For(_connection.Brand);

    public bool IsConnected => _connected;

    public long LastConnectElapsedMs => Interlocked.Read(ref _lastConnectElapsedMs);

    public long LastReadElapsedMs => Interlocked.Read(ref _lastReadElapsedMs);

    public long LastWriteElapsedMs => Interlocked.Read(ref _lastWriteElapsedMs);

    public bool HasPendingUnderlyingOperation => _pendingUnderlying is { IsCompleted: false };

    public PlcCancellationOutcome? LastCancellationOutcome => _lastCancellationOutcome;

    public bool TryParseAddress(string text, out PlcAddress address) => _parser.TryParse(text, out address);

    /// <summary>
    /// 建立连接。重连时会先把上一个 client 关掉再换新的。
    /// </summary>
    /// <remarks>
    /// IoTClient 的 client 各持一条 socket，只覆盖字段而不关闭旧 client 会让 socket 一直挂着：
    /// 反复掉线重连的现场会一处处泄露句柄，直到进程耗尽。
    /// 连接过程同样经门闩串行：上一次底层调用还没退出时，不允许新连接去抢同一条 socket。
    /// </remarks>
    public Task ConnectAsync(CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync<object?>(
            "连接",
            async ct =>
            {
                await ConnectCoreAsync(ct).ConfigureAwait(false);
                return null;
            },
            cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync<object?>(
            "断开",
            _ =>
            {
                CloseAndDiscardClient();
                _connected = false;
                return Task.FromResult<object?>(null);
            },
            cancellationToken);

    public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync("读取", async ct =>
        {
            await EnsureOpenAsync(ct).ConfigureAwait(false);
            var address = ToClientAddress(start);
            Result<byte[]> result;
            try
            {
                result = await RunSyncAsync(
                    "读取",
                    PlcMetrics.OpRead,
                    () => _connection.Brand switch
                    {
                        // IoTClient 的三菱/欧姆龙 Read 长度参数按字节计，内部再除以 2 得到点数。
                        // 传字数会让多字块只读回一半，随后被短帧检查拒绝 —— 浮点/字符串/曲线全读不出来。
                        PlcBrand.MitsubishiMc3E => ((MitsubishiClient)_client!).Read(address, (ushort)(wordCount * 2), start.IsBit),
                        PlcBrand.SiemensS7 => ((SiemensClient)_client!).Read(address, (ushort)(wordCount * 2), start.IsBit),
                        PlcBrand.OmronFins => ((OmronFinsClient)_client!).Read(address, (ushort)(wordCount * 2), start.IsBit, false),
                        PlcBrand.ModbusTcp or PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp => ReadModbus(start, wordCount),
                        _ => throw new PlcDriverException("不支持的品牌")
                    },
                    r => r.IsSucceed,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlcDriverException)
            {
                _connected = false;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                throw new PlcDriverException($"PLC 读取失败：{ex.Message}", ex);
            }

            if (!result.IsSucceed || result.Value is null)
            {
                _connected = false;
                throw new PlcDriverException(result.Err ?? "PLC 读取失败");
            }

            // 短帧必须报错而不是补零：把“没读到”补成 0，上层试读的长度防御和采集校验
            // 都无法再区分“设备真的是零”与“响应被截断”，触发、占位、测量、曲线会全体解码出错。
            // 上层把 PlcDriverException 标为通讯失败并进故障缓存，与真实的全零读数明确区分。
            if (result.Value.Length < wordCount * 2)
            {
                _connected = false;
                throw new PlcDriverException(
                    $"PLC 响应长度不足：请求 {ToClientAddress(start)} 共 {wordCount} 字（{wordCount * 2} 字节），实收 {result.Value.Length} 字节");
            }

            // 各品牌把寄存器字节还原成逻辑字序：
            // 三菱 MC 3E 二进制为字内低字节在前；Modbus 的 IoTClient 会把整段响应字节倒序；
            // 西门子同样被倒序且多字顺序颠倒；欧姆龙 FINS 字内高字节在前且保持 PLC 顺序。
            var words = _connection.Brand switch
            {
                PlcBrand.OmronFins => ToWordsBigEndian(result.Value, wordCount),
                _ => ToWords(result.Value, wordCount)
            };

            if (_connection.Brand is PlcBrand.SiemensS7 or PlcBrand.ModbusTcp or PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp
                && words.Length > 1)
            {
                Array.Reverse(words);
            }

            return words;
        }, cancellationToken);

    public Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync("位读取", async ct =>
        {
            ArgumentNullException.ThrowIfNull(address);
            await EnsureOpenAsync(ct).ConfigureAwait(false);

            var isNativeBit = address.IsBit && (_connection.Brand == PlcBrand.SiemensS7
                || PlcAddressRanges.For(_connection.Brand, address.Area)?.IsBitArea == true);
            var target = !address.IsBit || isNativeBit
                ? address
                : new PlcAddress(
                    address.Area,
                    address.Offset,
                    -1,
                    AddressKind.Word,
                    address.OffsetUnit == OffsetUnit.Byte && address.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
                        ? $"{address.Area}.{address.Offset}"
                        : $"{address.Area}{address.Offset}",
                    address.OffsetUnit);

            var clientAddress = ToClientAddress(target);
            Result<byte[]> result;
            try
            {
                result = await RunSyncAsync(
                    "位读取",
                    PlcMetrics.OpRead,
                    () => _connection.Brand switch
                    {
                        PlcBrand.MitsubishiMc3E => ((MitsubishiClient)_client!).Read(clientAddress, isNativeBit ? (ushort)1 : (ushort)2, isNativeBit),
                        PlcBrand.SiemensS7 => ((SiemensClient)_client!).Read(clientAddress, isNativeBit ? (ushort)1 : (ushort)2, isNativeBit),
                        PlcBrand.OmronFins => ((OmronFinsClient)_client!).Read(clientAddress, isNativeBit ? (ushort)1 : (ushort)2, isNativeBit, false),
                        PlcBrand.ModbusTcp or PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp => ReadModbus(target, 1),
                        _ => throw new PlcDriverException("不支持的品牌")
                    },
                    r => r.IsSucceed,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlcDriverException)
            {
                _connected = false;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                throw new PlcDriverException($"PLC 位读取失败：{ex.Message}", ex);
            }

            if (!result.IsSucceed || result.Value is null || result.Value.Length == 0)
            {
                _connected = false;
                throw new PlcDriverException(result.Err ?? "PLC 位读取失败");
            }

            if (isNativeBit)
            {
                return (result.Value[0] & 0x01) != 0;
            }

            if (result.Value.Length < 2)
            {
                _connected = false;
                throw new PlcDriverException($"PLC 字读取响应长度不足：{clientAddress} 期望 2 字节，实收 {result.Value.Length} 字节");
            }

            var word = _connection.Brand == PlcBrand.OmronFins
                ? ToWordsBigEndian(result.Value, 1)[0]
                : ToWords(result.Value, 1)[0];
            if (!address.IsBit)
            {
                return word != 0;
            }

            var bitIndex = Math.Clamp(address.BitIndex, 0, 15);
            return (word & (1 << bitIndex)) != 0;
        }, cancellationToken);

    public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        => ExecuteUnderGateAsync<object?>("写入", async ct =>
        {
            await EnsureOpenAsync(ct).ConfigureAwait(false);
            var address = ToClientAddress(start);
            Result result;
            try
            {
                result = await RunSyncAsync(
                    "写入",
                    PlcMetrics.OpWrite,
                    () =>
                    {
                        var bytes = ToBytes(words);
                        if (_connection.Brand == PlcBrand.SiemensS7 && words.Length > 1)
                        {
                            // 与读路径同一件事的逆运算：IoTClient 写之前会把整段字节倒序，
                            // 多字写入若不先倒字序，PLC 侧收到的两个字是对调的。
                            var reversed = (ushort[])words.Clone();
                            Array.Reverse(reversed);
                            bytes = ToBytes(reversed);
                        }

                        return _connection.Brand switch
                        {
                            PlcBrand.MitsubishiMc3E => ((MitsubishiClient)_client!).Write(address, bytes, start.IsBit),
                            PlcBrand.SiemensS7 => ((SiemensClient)_client!).Write(address, bytes, start.IsBit),
                            PlcBrand.OmronFins => ((OmronFinsClient)_client!).Write(address, bytes, start.IsBit),
                            PlcBrand.ModbusTcp or PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp => WriteModbus(start, words),
                            _ => throw new PlcDriverException("不支持的品牌")
                        };
                    },
                    r => r.IsSucceed,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PlcDriverException)
            {
                _connected = false;
                throw;
            }
            catch (Exception ex)
            {
                _connected = false;
                throw new PlcDriverException($"PLC 写入失败：{ex.Message}", ex);
            }

            if (!result.IsSucceed)
            {
                _connected = false;
                throw new PlcDriverException(result.Err ?? "PLC 写入失败");
            }

            return (object?)null;
        }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var pending = _pendingUnderlying;
        if (pending is not null)
        {
            try
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 底层调用未在宽限期内退出：交给 GC 收尾，但门闩不提前释放。
            }
        }

        CloseAndDiscardClient();
        _connected = false;
        if (!HasPendingUnderlyingOperation)
        {
            _gate.Dispose();
        }
    }

    /// <summary>
    /// 读/写前的自愈连接。
    /// </summary>
    /// <remarks>
    /// 以前是 <c>ConnectAsync().GetAwaiter().GetResult()</c>：在同步阻塞里等网络超时，
    /// 既可能抽干线程池，也拿不到调用方的取消意图。这里保持全异步，并把取消传下去。
    /// </remarks>
    private Task EnsureOpenAsync(CancellationToken cancellationToken)
        => _client is null || !_connected
            ? ConnectCoreAsync(cancellationToken)
            : Task.CompletedTask;

    private async Task ConnectCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CloseAndDiscardClient();
        _client = CreateClient();
        Result result;
        try
        {
            result = await RunSyncAsync("连接", PlcMetrics.OpConnect, Open, r => r.IsSucceed, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PlcOperationCanceledException)
        {
            _connected = false;
            throw;
        }
        catch (Exception ex)
        {
            _connected = false;
            CloseAndDiscardClient();
            throw new PlcDriverException($"PLC 连接失败：{ex.Message}", ex);
        }

        if (!result.IsSucceed)
        {
            _connected = false;
            CloseAndDiscardClient();
            throw new PlcDriverException(result.Err ?? "PLC 连接失败");
        }

        _connected = true;
    }

    /// <summary>关掉并丢弃当前 client：换连接前必须做，否则旧 socket 会一直挂着。</summary>
    private void CloseAndDiscardClient()
    {
        try
        {
            Close();
        }
        catch
        {
            // 关闭失败也不能挡住重连：socket 可能已经半死，句柄由 GC 收尾。
        }

        _client = null;
    }

    private object CreateClient() => _connection.Brand switch
    {
        PlcBrand.MitsubishiMc3E => new MitsubishiClient(MitsubishiVersion.Qna_3E, _connection.Host, _connection.Port, _connection.TimeoutMs),
        PlcBrand.SiemensS7 => CreateSiemensClient(),
        PlcBrand.OmronFins => new OmronFinsClient(_connection.Host, _connection.Port, _connection.TimeoutMs),
        PlcBrand.ModbusTcp or PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp => new ModbusTcpClient(_connection.Host, _connection.Port, _connection.TimeoutMs),
        _ => throw new PlcDriverException($"不支持的品牌 {_connection.Brand}")
    };

    private Result Open() => _client switch
    {
        MitsubishiClient m => m.Open(),
        SiemensClient s => s.Open(),
        OmronFinsClient o => o.Open(),
        ModbusTcpClient t => t.Open(),
        _ => new Result { IsSucceed = false, Err = "未创建客户端" }
    };

    private void Close()
    {
        switch (_client)
        {
            case MitsubishiClient m:
                m.Close();
                break;
            case SiemensClient s:
                s.Close();
                break;
            case OmronFinsClient o:
                o.Close();
                break;
            case ModbusTcpClient t:
                t.Close();
                break;
        }
    }

    private Result<byte[]> ReadModbus(PlcAddress start, int wordCount)
    {
        var client = (ModbusTcpClient)_client!;
        var station = ParseStation();
        var (function, modbusOffset) = ResolveModbusReadTarget(start);
        return client.Read(modbusOffset.ToString(), station, function, (ushort)wordCount, false);
    }

    private Result WriteModbus(PlcAddress start, ushort[] words)
    {
        var client = (ModbusTcpClient)_client!;
        var station = ParseStation();
        var (function, modbusOffset) = ResolveModbusReadTarget(start);
        if (function is 2 or 4)
        {
            throw new PlcDriverException($"Modbus 只读区（{start.Area}）不允许写入");
        }

        if (function == 1)
        {
            return client.Write(modbusOffset.ToString(), words[0] != 0, station, 5);
        }

        if (words.Length == 1)
        {
            return client.Write(modbusOffset.ToString(), words[0], station, 6);
        }

        return client.Write(modbusOffset.ToString(), ToBytesBigEndian(words), station, 16, false);
    }

    private (byte Function, int ModbusOffset) ResolveModbusReadTarget(PlcAddress start)
    {
        if (_connection.Brand == PlcBrand.InovanceH5U)
        {
            return start.Area.ToUpperInvariant() switch
            {
                "D" => ((byte)3, start.Offset),
                "R" => ((byte)3, 12288 + start.Offset),
                "M" => ((byte)1, start.Offset),
                "X" => ((byte)2, 63488 + start.Offset),
                "Y" => ((byte)1, 64512 + start.Offset),
                _ => throw new PlcDriverException($"汇川 H5U 不支持的地址区：{start.Area}")
            };
        }

        if (_connection.Brand == PlcBrand.XinjeModbusTcp)
        {
            return start.Area.ToUpperInvariant() switch
            {
                "D" => ((byte)3, start.Offset),
                "HD" => ((byte)3, 41088 + start.Offset),
                "M" => ((byte)1, start.Offset),
                "HM" => ((byte)1, 49152 + start.Offset),
                "X" => ((byte)2, 20480 + start.Offset),
                "Y" => ((byte)1, 24576 + start.Offset),
                _ => throw new PlcDriverException($"信捷网口 Modbus TCP 不支持的地址区：{start.Area}")
            };
        }

        var function = start.Area.ToUpperInvariant() switch
        {
            "COIL" => (byte)1,
            "DISCRETE" => (byte)2,
            "INPUT" => (byte)4,
            // 汇川 MW / D 与保持寄存器同一编号：MW5000、D3000 都走功能码 03，偏移等于软元件号。
            "MW" or "D" or "HOLDING" => (byte)3,
            _ => (byte)3
        };
        return (function, start.Offset);
    }

    private SiemensClient CreateSiemensClient()
    {
        var (rack, slot) = ParseSiemensRackSlot();
        // 构造顺序是 (version, ip, port, slot, rack, timeout)：slot 在 rack 前面，
        // 按 (rack, slot) 原样传会把两者对调 —— 机架与插槽互换后连接握手可能就谈不成了。
        return new SiemensClient(SiemensVersion.S7_1200, _connection.Host, _connection.Port, slot, rack, _connection.TimeoutMs);
    }

    private (byte rack, byte slot) ParseSiemensRackSlot()
    {
        var extra = (_connection.Extra ?? "").Trim();
        if (extra.Length == 0)
        {
            return ((byte)0, (byte)1);
        }

        var parts = extra.Replace('/', ',').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2
            && int.TryParse(parts[0], out var rack)
            && int.TryParse(parts[1], out var slot))
        {
            return ((byte)rack, (byte)slot);
        }

        return ((byte)0, (byte)1);
    }

    private byte ParseStation()
    {
        if (byte.TryParse(_connection.Extra, out var station))
        {
            return station;
        }

        return 1;
    }

    private string ToClientAddress(PlcAddress address)
    {
        if (_connection.Brand == PlcBrand.OmronFins && address.Area == "DM" && !address.IsBit)
        {
            return $"D{address.Offset}";
        }

        return string.IsNullOrWhiteSpace(address.Original) ? $"{address.Area}{address.Offset}" : address.Original;
    }

    private static ushort[] ToWords(byte[] data, int wordCount)
    {
        var words = new ushort[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            var offset = i * 2;
            if (offset + 1 < data.Length)
            {
                words[i] = (ushort)(data[offset] | (data[offset + 1] << 8));
            }
            else if (offset < data.Length)
            {
                words[i] = data[offset];
            }
        }

        return words;
    }

    private static ushort[] ToWordsBigEndian(byte[] data, int wordCount)
    {
        var words = new ushort[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            var offset = i * 2;
            if (offset + 1 < data.Length)
            {
                words[i] = (ushort)((data[offset] << 8) | data[offset + 1]);
            }
            else if (offset < data.Length)
            {
                words[i] = (ushort)(data[offset] << 8);
            }
        }

        return words;
    }

    private static byte[] ToBytes(ushort[] words)
    {
        var data = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++)
        {
            data[i * 2] = (byte)(words[i] & 0xFF);
            data[i * 2 + 1] = (byte)(words[i] >> 8);
        }

        return data;
    }

    private static byte[] ToBytesBigEndian(ushort[] words)
    {
        var data = new byte[words.Length * 2];
        for (var i = 0; i < words.Length; i++)
        {
            data[i * 2] = (byte)(words[i] >> 8);
            data[i * 2 + 1] = (byte)(words[i] & 0xFF);
        }

        return data;
    }

    /// <summary>
    /// 门闩串行 + 取消语义：调用方取消时若底层同步调用仍在等待设备，
    /// 立刻把"底层仍在运行"告知调用方，但门闩由底层完成后的延续释放，旧连接结束前保持串行。
    /// </summary>
    private async Task<T> ExecuteUnderGateAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> body,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(IoTClientPlcDriver));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var release = true;
        try
        {
            return await body(cancellationToken).ConfigureAwait(false);
        }
        catch (PlcOperationCanceledException ex) when (ex.UnderlyingStillRunning)
        {
            // 底层同步调用还没退出：由它的延续释放门闩，下一次请求必须继续等待。
            release = false;
            throw;
        }
        finally
        {
            if (release)
            {
                _gate.Release();
            }
        }
    }

    private async Task<T> RunSyncAsync<T>(
        string operation,
        string metricOp,
        Func<T> call,
        Func<T, bool> isSuccess,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var ioTask = Task.Run(call);
        _pendingUnderlying = ioTask;

        if (!cancellationToken.CanBeCanceled)
        {
            try
            {
                var value = await ioTask.ConfigureAwait(false);
                sw.Stop();
                RecordTiming(metricOp, sw.ElapsedMilliseconds, isSuccess(value));
                return value;
            }
            catch
            {
                sw.Stop();
                RecordTiming(metricOp, sw.ElapsedMilliseconds, false);
                throw;
            }
            finally
            {
                if (ReferenceEquals(_pendingUnderlying, ioTask))
                {
                    _pendingUnderlying = null;
                }
            }
        }

        var cancelSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(), cancelSignal);
        var completed = await Task.WhenAny(ioTask, cancelSignal.Task).ConfigureAwait(false);
        if (completed == ioTask)
        {
            sw.Stop();
            if (ReferenceEquals(_pendingUnderlying, ioTask))
            {
                _pendingUnderlying = null;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Observe(ioTask);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                RecordTiming(metricOp, sw.ElapsedMilliseconds, false);
                PlcMetrics.RecordDriverCancellation(_connection.Brand.ToString(), metricOp, PlcCancellationOutcome.UnderlyingExited);
                throw new PlcOperationCanceledException(operation, PlcCancellationOutcome.UnderlyingExited, cancellationToken);
            }

            try
            {
                var value = await ioTask.ConfigureAwait(false);
                RecordTiming(metricOp, sw.ElapsedMilliseconds, isSuccess(value));
                return value;
            }
            catch
            {
                RecordTiming(metricOp, sw.ElapsedMilliseconds, false);
                throw;
            }
        }

        if (ioTask.IsCompleted)
        {
            sw.Stop();
            if (ReferenceEquals(_pendingUnderlying, ioTask))
            {
                _pendingUnderlying = null;
            }

            Observe(ioTask);
            _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
            RecordTiming(metricOp, sw.ElapsedMilliseconds, false);
            PlcMetrics.RecordDriverCancellation(_connection.Brand.ToString(), metricOp, PlcCancellationOutcome.UnderlyingExited);
            throw new PlcOperationCanceledException(operation, PlcCancellationOutcome.UnderlyingExited, cancellationToken);
        }

        // 调用方已取消，但底层同步调用仍在等待设备：返回明确状态，门闩留到它真正退出。
        _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingStillRunning;
        PlcMetrics.RecordDriverCancellation(_connection.Brand.ToString(), metricOp, PlcCancellationOutcome.UnderlyingStillRunning);
        _ = ioTask.ContinueWith(
            t =>
            {
                Observe(t);
                sw.Stop();
                if (ReferenceEquals(_pendingUnderlying, ioTask))
                {
                    _pendingUnderlying = null;
                }

                _connected = false;
                RecordTiming(metricOp, sw.ElapsedMilliseconds, false);
                _lastCancellationOutcome = PlcCancellationOutcome.UnderlyingExited;
                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (SemaphoreFullException)
                {
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        throw new PlcOperationCanceledException(operation, PlcCancellationOutcome.UnderlyingStillRunning, cancellationToken);
    }

    private void RecordTiming(string metricOp, long elapsedMs, bool success)
    {
        switch (metricOp)
        {
            case PlcMetrics.OpConnect:
                Interlocked.Exchange(ref _lastConnectElapsedMs, elapsedMs);
                PlcMetrics.RecordDriverConnect(elapsedMs, _connection.Brand.ToString(), success);
                break;
            case PlcMetrics.OpRead:
                Interlocked.Exchange(ref _lastReadElapsedMs, elapsedMs);
                PlcMetrics.RecordDriverRead(elapsedMs, _connection.Brand.ToString(), success);
                break;
            case PlcMetrics.OpWrite:
                Interlocked.Exchange(ref _lastWriteElapsedMs, elapsedMs);
                PlcMetrics.RecordDriverWrite(elapsedMs, _connection.Brand.ToString(), success);
                break;
        }
    }

    private static void Observe(Task task)
    {
        if (task.IsFaulted)
        {
            _ = task.Exception;
        }
    }
}
