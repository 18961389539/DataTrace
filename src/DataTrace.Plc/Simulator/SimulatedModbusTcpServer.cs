using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace DataTrace.Plc.Simulator;

/// <summary>
/// 轻量级内存 Modbus TCP 协议级仿真器：监听本地 TCP 端口并解析 MBAP + PDU（支持 FC03/FC06/FC10），
/// 读写直接映射到底层 <see cref="InMemoryPlcDriver"/> 的 D/MW 字空间，用于无硬件联调真实 TCP 驱动与字节序。
/// </summary>
public sealed class SimulatedModbusTcpServer : IAsyncDisposable
{
    private readonly InMemoryPlcDriver _driver;
    private readonly string _wordArea;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public SimulatedModbusTcpServer(InMemoryPlcDriver? driver = null, string wordArea = "D")
    {
        _driver = driver ?? new InMemoryPlcDriver();
        _wordArea = string.IsNullOrWhiteSpace(wordArea) ? "D" : wordArea.Trim().ToUpperInvariant();
    }

    public InMemoryPlcDriver Driver => _driver;
    public int Port { get; private set; }
    public bool IsRunning => _listener is not null;

    public Task StartAsync(int port = 0, CancellationToken cancellationToken = default)
    {
        if (_listener is not null)
        {
            return Task.CompletedTask;
        }

        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is { } listener)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // 忽略单次接入异常，保持监听
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using var _ = client;
        await using var stream = client.GetStream();
        var header = new byte[7];

        while (!token.IsCancellationRequested)
        {
            if (!await ReadExactAsync(stream, header, token).ConfigureAwait(false))
            {
                break;
            }

            var transactionId = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(0, 2));
            var length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
            var unitId = header[6];
            if (length < 2 || length > 260)
            {
                break;
            }

            var pduLen = length - 1;
            var pdu = new byte[pduLen];
            if (!await ReadExactAsync(stream, pdu, token).ConfigureAwait(false))
            {
                break;
            }

            var responsePdu = ProcessPdu(pdu);
            var response = new byte[7 + responsePdu.Length];
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), transactionId);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), 0);
            BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(4, 2), (ushort)(responsePdu.Length + 1));
            response[6] = unitId;
            responsePdu.CopyTo(response.AsSpan(7));

            await stream.WriteAsync(response, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }
    }

    private byte[] ProcessPdu(ReadOnlySpan<byte> pdu)
    {
        var fc = pdu[0];
        switch (fc)
        {
            case 0x03 when pdu.Length >= 5:
                {
                    var startAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                    var qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                    if (qty is < 1 or > 125)
                    {
                        return [0x83, 0x03];
                    }

                    var res = new byte[2 + qty * 2];
                    res[0] = 0x03;
                    res[1] = (byte)(qty * 2);
                    for (var i = 0; i < qty; i++)
                    {
                        var word = _driver.GetWord($"{_wordArea}{startAddr + i}");
                        BinaryPrimitives.WriteUInt16BigEndian(res.AsSpan(2 + i * 2, 2), word);
                    }

                    return res;
                }
            case 0x06 when pdu.Length >= 5:
                {
                    var addr = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                    var val = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                    _driver.SetWord($"{_wordArea}{addr}", val);
                    return pdu[..5].ToArray();
                }
            case 0x10 when pdu.Length >= 6:
                {
                    var startAddr = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(1, 2));
                    var qty = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(3, 2));
                    var byteCount = pdu[5];
                    if (qty < 1 || byteCount != qty * 2 || pdu.Length < 6 + byteCount)
                    {
                        return [0x90, 0x03];
                    }

                    for (var i = 0; i < qty; i++)
                    {
                        var val = BinaryPrimitives.ReadUInt16BigEndian(pdu.Slice(6 + i * 2, 2));
                        _driver.SetWord($"{_wordArea}{startAddr + i}", val);
                    }

                    var res = new byte[5];
                    res[0] = 0x10;
                    BinaryPrimitives.WriteUInt16BigEndian(res.AsSpan(1, 2), startAddr);
                    BinaryPrimitives.WriteUInt16BigEndian(res.AsSpan(3, 2), qty);
                    return res;
                }
            default:
                return [(byte)(fc | 0x80), 0x01];
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    public async Task StopAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
            _cts = null;
        }

        _listener?.Stop();
        _listener = null;
        Port = 0;

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch
            {
                // 忽略关闭取消异常
            }

            _acceptLoop = null;
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
