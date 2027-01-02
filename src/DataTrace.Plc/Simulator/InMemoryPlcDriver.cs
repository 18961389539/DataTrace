using System.Collections.Concurrent;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;

namespace DataTrace.Plc.Simulator;

public sealed class InMemoryPlcDriver : IPlcDriver
{
    private readonly SimulatorAddressParser _parser = new();
    private readonly ConcurrentDictionary<(string Area, int Offset), ushort> _words = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeSpan _simulatedLatency;
    private volatile bool _connected;
    private volatile bool _failReads;
    private volatile bool _failWrites;
    private volatile bool _failConnect;
    private string? _readError;
    private long _eventId;
    private long _previousEventId;
    private PlcAddress? _eventIdAddress;
    private readonly ConcurrentDictionary<(string Area, int Offset), bool> _eventIdAddresses = new();
    private readonly ConcurrentDictionary<(string Area, int Offset), (PlcAddress EventIdAddr, PlcAddress AckAddr)> _confirmationChannels = new();
    private bool _automaticConfirmation = true;

    public InMemoryPlcDriver(
        TimeSpan? simulatedLatency = null,
        VirtualClock? clock = null,
        SimulatorFaultProfile? faults = null)
    {
        _simulatedLatency = simulatedLatency ?? TimeSpan.Zero;
        Clock = clock;
        Faults = faults ?? new SimulatorFaultProfile();
    }

    public PlcBrand Brand => PlcBrand.Simulator;
    public PlcCapabilities Capabilities => PlcCapabilities.Simulator;
    public bool IsConnected => _connected;

    public TimeSpan SimulatedLatency => _simulatedLatency;

    /// <summary>故障场景；运行中可替换，用于在同一次采集里切换故障类型。</summary>
    public SimulatorFaultProfile Faults { get; set; }

    /// <summary>虚拟时钟；未注入时使用真实时间。</summary>
    public VirtualClock? Clock { get; }

    /// <summary>最近一次操作时刻（虚拟或真实）。</summary>
    public DateTime LastOperationAt { get; private set; }

    /// <summary>当前设备事件号。</summary>
    public long CurrentEventId => Interlocked.Read(ref _eventId);

    /// <summary>
    /// 写入确认请求块且事件号匹配时，是否由模拟器自动写回执。
    /// 产线仿真默认开启；协议验收替身可关闭，改由测试驱动决定是否接受请求。
    /// </summary>
    public bool AutomaticConfirmation
    {
        get => _automaticConfirmation;
        set => _automaticConfirmation = value;
    }

    /// <summary>上一个设备事件号，用于模拟"设备没跟上"。</summary>
    public long PreviousEventId => Interlocked.Read(ref _previousEventId);

    /// <summary>指定事件号寄存器地址；读取它时按事件号行为返回。</summary>
    public void SetEventIdAddress(string address)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        _eventIdAddress = parsed;
        _eventIdAddresses[(parsed.Area.ToUpperInvariant(), parsed.Offset)] = true;
    }

    /// <summary>注册条件确认协议通道：写入确认请求块时，若事件号匹配则同步更新确认回执块。</summary>
    public void RegisterConfirmationChannel(string eventIdAddress, string requestAddress, string ackAddress)
    {
        if (_parser.TryParse(eventIdAddress, out var eventAddr))
        {
            _eventIdAddress ??= eventAddr;
            _eventIdAddresses[(eventAddr.Area.ToUpperInvariant(), eventAddr.Offset)] = true;
            if (_parser.TryParse(requestAddress, out var reqAddr)
                && _parser.TryParse(ackAddress, out var ackAddr))
            {
                _confirmationChannels[(reqAddr.Area.ToUpperInvariant(), reqAddr.Offset)] = (eventAddr, ackAddr);
            }
        }
    }

    public void SetEventId(long eventId)
    {
        Interlocked.Exchange(ref _previousEventId, 0);
        Interlocked.Exchange(ref _eventId, eventId);
    }

    /// <summary>推进事件号：正常模式下前进一格；重复模式下保持不变。</summary>
    public void AdvanceEventId()
    {
        if (Faults.EventIdBehavior == SimulatorEventIdBehavior.Duplicate)
        {
            Interlocked.Exchange(ref _previousEventId, Interlocked.Read(ref _eventId));
            return;
        }

        Interlocked.Exchange(ref _previousEventId, Interlocked.Read(ref _eventId));
        Interlocked.Increment(ref _eventId);
    }

    /// <summary>推进虚拟时间（仅在注入时钟时生效）。</summary>
    public DateTime AdvanceClock(TimeSpan by) => Clock?.Advance(by) ?? LastOperationAt;

    public void SetFailReads(bool fail) => _failReads = fail;
    public void SetFailWrites(bool fail) => _failWrites = fail;

    /// <summary>契约测试用：模拟连接握手失败。</summary>
    public void SetFailConnect(bool fail) => _failConnect = fail;

    /// <summary>契约测试用：模拟 PLC 返回带原因的异常响应。</summary>
    public void SetReadError(string? reason) => _readError = reason;

    /// <summary>契约测试用：运行中改变模拟延迟，避免为每种场景重建驱动。</summary>
    public void SetLatency(TimeSpan latency) => _simulatedLatency = latency;

    /// <summary>契约测试用：模拟链路突然断开。</summary>
    public void DropLink() => _connected = false;

    public bool TryParseAddress(string text, out PlcAddress address) => _parser.TryParse(text, out address);

    public void SetWord(string address, ushort value)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        _words[(parsed.Area, parsed.Offset)] = value;
        SyncEventIdFromRegisters(parsed, 1);
    }

    public ushort GetWord(string address)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        return _words.TryGetValue((parsed.Area, parsed.Offset), out var v) ? v : (ushort)0;
    }

    public void SetInt16(string address, short value) => SetWord(address, (ushort)value);

    public void SetBit(string address, bool value)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        var range = PlcAddressRanges.For(PlcBrand.Simulator, parsed.Area);
        if (!parsed.IsBit || range is { IsBitArea: true })
        {
            _words[(parsed.Area, parsed.Offset)] = value ? (ushort)1 : (ushort)0;
            return;
        }

        var bitIndex = Math.Clamp(parsed.BitIndex, 0, 15);
        var mask = (ushort)(1 << bitIndex);
        _words.AddOrUpdate(
            (parsed.Area, parsed.Offset),
            _ => value ? mask : (ushort)0,
            (_, current) => value ? (ushort)(current | mask) : (ushort)(current & ~mask));
    }

    public bool GetBit(string address)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        var word = _words.TryGetValue((parsed.Area, parsed.Offset), out var v) ? v : (ushort)0;
        var range = PlcAddressRanges.For(PlcBrand.Simulator, parsed.Area);
        if (!parsed.IsBit || range is { IsBitArea: true })
        {
            return word != 0;
        }

        var bitIndex = Math.Clamp(parsed.BitIndex, 0, 15);
        return (word & (1 << bitIndex)) != 0;
    }

    /// <summary>按顺序写入多个寄存器字（Int32 2 字、Double 4 字这类多字类型用）。</summary>
    public void SetWords(string address, ushort[] words)
    {
        if (words.Length == 0)
        {
            return;
        }

        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        SetWords(parsed, words);
    }

    public void SetWords(PlcAddress start, ushort[] words)
    {
        for (var i = 0; i < words.Length; i++)
        {
            _words[(start.Area, start.Offset + i)] = words[i];
        }

        SyncEventIdFromRegisters(start, words.Length);
    }

    public void SetFloat(string address, float value, FloatWordOrder order)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        var words = ValueCodec.EncodeFloat(value, order);
        _words[(parsed.Area, parsed.Offset)] = words[0];
        _words[(parsed.Area, parsed.Offset + 1)] = words[1];
    }

    public void SetAscii(string address, string value, int length, bool highByteFirst = true)
    {
        if (!_parser.TryParse(address, out var parsed))
        {
            throw new ArgumentException($"非法地址 {address}");
        }

        var words = ValueCodec.EncodeAscii(value, length, highByteFirst);
        for (var i = 0; i < words.Length; i++)
        {
            _words[(parsed.Area, parsed.Offset + i)] = words[i];
        }
    }

    public void Trigger(string triggerAddress, short value = ResultCodesTrigger)
    {
        if (_parser.TryParse(triggerAddress, out var parsed))
        {
            var range = PlcAddressRanges.For(PlcBrand.Simulator, parsed.Area);
            if (parsed.IsBit || range is { IsBitArea: true })
            {
                SetBit(triggerAddress, value != 0);
                return;
            }
        }

        SetInt16(triggerAddress, value);
    }

    /// <summary>按配置推进或翻转心跳寄存器；开启 <see cref="SimulatorFaultProfile.FreezeHeartbeat"/> 时停止更新。</summary>
    public void TickHeartbeat(Domain.Entities.HeartbeatSettings heartbeat)
    {
        ArgumentNullException.ThrowIfNull(heartbeat);
        if (!heartbeat.Enabled || string.IsNullOrWhiteSpace(heartbeat.Address) || Faults.FreezeHeartbeat)
        {
            return;
        }

        var addr = heartbeat.Address.Trim();
        if (heartbeat.Mode == HeartbeatMode.Toggle)
        {
            var current = GetBit(addr);
            SetBit(addr, !current);
            return;
        }

        var word = GetWord(addr);
        var next = word >= ushort.MaxValue ? (ushort)1 : (ushort)(word + 1);
        SetWord(addr, next);
    }

    private const short ResultCodesTrigger = 1;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Faults.ConnectTimeout > TimeSpan.Zero)
        {
            await Task.Delay(Faults.ConnectTimeout, cancellationToken).ConfigureAwait(false);
            throw new PlcDriverException($"模拟连接超时（{Faults.ConnectTimeout.TotalMilliseconds:0}ms）");
        }

        if (_failConnect)
        {
            throw new PlcDriverException("模拟连接失败");
        }

        _connected = true;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _connected = false;
        return Task.CompletedTask;
    }

    public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
    {
        LastOperationAt = Clock?.Now ?? DateTime.Now;
        await DelayAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_connected)
            {
                throw new PlcDriverException("模拟 PLC 未连接");
            }

            if (_failReads)
            {
                throw new PlcDriverException("模拟读取失败");
            }

            if (_readError is not null)
            {
                throw new PlcDriverException($"PLC 异常响应：{_readError}");
            }

            ApplyReadFaults();

            if (!string.IsNullOrWhiteSpace(Faults.SinglePointFailureAddress))
            {
                if (_parser.TryParse(Faults.SinglePointFailureAddress!, out var faultAddress)
                    && faultAddress.Area.Equals(start.Area, StringComparison.OrdinalIgnoreCase)
                    && start.Offset <= faultAddress.Offset
                    && faultAddress.Offset < start.Offset + wordCount)
                {
                    throw new PlcDriverException($"模拟单点读取失败：{Faults.SinglePointFailureAddress}");
                }
            }

            if (Faults.FailUnknownAddress
                && !Enumerable.Range(0, wordCount).Any(i => _words.ContainsKey((start.Area, start.Offset + i))))
            {
                throw new PlcDriverException($"模拟地址不存在：{start.Area}{start.Offset}");
            }

            var data = new ushort[wordCount];
            for (var i = 0; i < wordCount; i++)
            {
                data[i] = _words.TryGetValue((start.Area, start.Offset + i), out var v) ? v : (ushort)0;
            }

            if (IsEventIdAddress(start))
            {
                ApplyEventId(data);
            }

            data = ApplyInvalidData(data);

            return data;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        var range = PlcAddressRanges.For(PlcBrand.Simulator, address.Area);
        var readAddr = !address.IsBit || range is { IsBitArea: true }
            ? address
            : new PlcAddress(address.Area, address.Offset, -1, AddressKind.Word, $"{address.Area}{address.Offset}", address.OffsetUnit);
        var words = await ReadWordsAsync(readAddr, 1, cancellationToken).ConfigureAwait(false);
        if (words.Length == 0)
        {
            return false;
        }

        if (!address.IsBit || range is { IsBitArea: true })
        {
            return words[0] != 0;
        }

        var bitIndex = Math.Clamp(address.BitIndex, 0, 15);
        return (words[0] & (1 << bitIndex)) != 0;
    }

    /// <summary>读取类故障：进程退出、随机断线、读取超时、PLC 错误码。</summary>
    private void ApplyReadFaults()
    {
        var faults = Faults;
        if (faults.ExitProcess)
        {
            throw new SimulatorProcessExitException("模拟进程中途退出");
        }

        if (faults.RandomDisconnectPercent > 0
            && (Clock?.NextChance(faults.RandomDisconnectPercent) ?? RandomDisconnect()))
        {
            _connected = false;
            throw new PlcDriverException("模拟随机断线");
        }

        if (faults.ReadTimeout > TimeSpan.Zero)
        {
            throw new PlcDriverException($"模拟读取超时（{faults.ReadTimeout.TotalMilliseconds:0}ms）");
        }

        if (faults.ErrorCode is int code)
        {
            _connected = false;
            throw new PlcDriverException($"PLC 异常响应：错误码 {code}");
        }
    }

    private bool RandomDisconnect()
    {
        lock (_words)
        {
            return Random.Shared.Next(100) < Faults.RandomDisconnectPercent;
        }
    }

    private bool IsEventIdAddress(PlcAddress start)
        => (_eventIdAddress is not null
            && _eventIdAddress.Area.Equals(start.Area, StringComparison.OrdinalIgnoreCase)
            && _eventIdAddress.Offset == start.Offset)
           || _eventIdAddresses.ContainsKey((start.Area.ToUpperInvariant(), start.Offset));

    /// <summary>寄存器写入事件号块时同步内部事件号，避免读回仍返回旧的 CurrentEventId。</summary>
    private void SyncEventIdFromRegisters(PlcAddress start, int wordCount)
    {
        foreach (var ((area, offset), _) in _eventIdAddresses)
        {
            if (!start.Area.Equals(area, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (start.Offset > offset || offset + 3 >= start.Offset + wordCount)
            {
                continue;
            }

            var raw = (ulong)(_words.TryGetValue((area, offset), out var w0) ? w0 : (ushort)0)
                      | ((ulong)(_words.TryGetValue((area, offset + 1), out var w1) ? w1 : (ushort)0) << 16)
                      | ((ulong)(_words.TryGetValue((area, offset + 2), out var w2) ? w2 : (ushort)0) << 32)
                      | ((ulong)(_words.TryGetValue((area, offset + 3), out var w3) ? w3 : (ushort)0) << 48);
            SetEventId(unchecked((long)raw));
            return;
        }

        if (_eventIdAddress is { } registered
            && start.Area.Equals(registered.Area, StringComparison.OrdinalIgnoreCase)
            && start.Offset <= registered.Offset
            && registered.Offset + 3 < start.Offset + wordCount)
        {
            var raw = (ulong)(_words.TryGetValue((registered.Area, registered.Offset), out var w0) ? w0 : (ushort)0)
                      | ((ulong)(_words.TryGetValue((registered.Area, registered.Offset + 1), out var w1) ? w1 : (ushort)0) << 16)
                      | ((ulong)(_words.TryGetValue((registered.Area, registered.Offset + 2), out var w2) ? w2 : (ushort)0) << 32)
                      | ((ulong)(_words.TryGetValue((registered.Area, registered.Offset + 3), out var w3) ? w3 : (ushort)0) << 48);
            SetEventId(unchecked((long)raw));
        }
    }

    /// <summary>按事件号行为改写读回的四字：正常、停在旧值、或一直重复。</summary>
    private void ApplyEventId(ushort[] data)
    {
        if (data.Length < 4)
        {
            return;
        }

        var value = Faults.EventIdBehavior switch
        {
            SimulatorEventIdBehavior.Stale => PreviousEventId,
            SimulatorEventIdBehavior.Duplicate => CurrentEventId,
            _ => CurrentEventId
        };

        var raw = unchecked((ulong)value);
        data[0] = (ushort)raw;
        data[1] = (ushort)(raw >> 16);
        data[2] = (ushort)(raw >> 32);
        data[3] = (ushort)(raw >> 48);
    }

    /// <summary>非法数据：短帧要少一个字，标记字把首字替换成非法标记。返回新数组，不改原引用。</summary>
    private ushort[] ApplyInvalidData(ushort[] data)
    {
        switch (Faults.InvalidDataMode)
        {
            case SimulatorInvalidDataMode.ShortFrame when data.Length > 1:
                return data[..^1];
            case SimulatorInvalidDataMode.MarkerWord when data.Length > 0:
                data[0] = Faults.InvalidMarkerWord;
                break;
            case SimulatorInvalidDataMode.Garbage:
                for (var i = 0; i < data.Length; i++)
                {
                    data[i] = unchecked((ushort)(0xA5A5 ^ (i * 131)));
                }
                break;
        }

        return data;
    }

    public async Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
    {
        LastOperationAt = Clock?.Now ?? DateTime.Now;
        await DelayAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_connected)
            {
                throw new PlcDriverException("模拟 PLC 未连接");
            }

            if (_failWrites)
            {
                throw new PlcDriverException("模拟写入失败");
            }

            if (Faults.ExitProcess)
            {
                throw new SimulatorProcessExitException("模拟进程中途退出");
            }

            if (Faults.FailWriteBack)
            {
                throw new PlcDriverException("模拟 PLC 回写失败");
            }

            if (!Faults.WriteSucceedsButReadBackFails)
            {
                for (var i = 0; i < words.Length; i++)
                {
                    _words[(start.Area, start.Offset + i)] = words[i];
                }

                SyncEventIdFromRegisters(start, words.Length);

                if (_automaticConfirmation
                    && words.Length >= 5
                    && _confirmationChannels.TryGetValue((start.Area.ToUpperInvariant(), start.Offset), out var channel))
                {
                    var expectedEventId = Faults.EventIdBehavior == SimulatorEventIdBehavior.Stale
                        ? PreviousEventId
                        : CurrentEventId;
                    var reqEventId = unchecked((long)(
                        (ulong)words[0]
                        | ((ulong)words[1] << 16)
                        | ((ulong)words[2] << 32)
                        | ((ulong)words[3] << 48)));
                    if (expectedEventId != 0 && reqEventId == expectedEventId)
                    {
                        for (var i = 0; i < 5; i++)
                        {
                            _words[(channel.AckAddr.Area, channel.AckAddr.Offset + i)] = words[i];
                        }
                    }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DelayAsync(CancellationToken cancellationToken)
    {
        var total = _simulatedLatency + Faults.SimulatedNetworkLatency;
        if (total > TimeSpan.Zero)
        {
            await Task.Delay(total, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _connected = false;
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
