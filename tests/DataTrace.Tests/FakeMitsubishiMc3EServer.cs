using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace DataTrace.Tests;

/// <summary>
/// 最小三菱 MC 3E 二进制从站：只实现字批量读/写（0x0401 / 0x1401），
/// 字数据按 MC 协议二进制惯例"低字节在前"上线。
/// </summary>
internal sealed class FakeMitsubishiMc3EServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly Dictionary<byte, ushort[]> _memory = new();
    private readonly object _clientsGate = new();
    private readonly List<TcpClient> _clients = [];

    public FakeMitsubishiMc3EServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public int ConnectionCount { get; private set; }

    public int? TruncateDataBytes { get; set; }

    /// <summary>把整条响应帧截断到指定字节数后断开，模拟短帧/半包。</summary>
    public int? TruncateFrameBytes { get; set; }

    public bool DropConnectionAfterResponse { get; set; }

    public TimeSpan ResponseDelay { get; set; }

    public ushort? ForcedErrorCode { get; set; }

    public bool AllZeroResponse { get; set; }

    public void DropConnections()
    {
        lock (_clientsGate)
        {
            foreach (var client in _clients.ToArray())
            {
                try { client.Close(); } catch { }
            }
        }
    }

    public static int GetClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public List<byte> DeviceCodes { get; } = [];

    public List<(int Address, int Points)> Reads { get; } = [];

    public void SetD(int address, params ushort[] values)
    {
        var memory = Memory(0xA8);
        values.CopyTo(memory, address);
    }

    public void SetWord(byte deviceCode, int address, ushort value)
        => Memory(deviceCode)[address] = value;

    private ushort[] Memory(byte deviceCode)
    {
        if (!_memory.TryGetValue(deviceCode, out var memory))
        {
            memory = new ushort[2048];
            _memory[deviceCode] = memory;
        }

        return memory;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            ConnectionCount++;
            lock (_clientsGate) { _clients.Add(client); }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                while (!_cts.IsCancellationRequested)
                {
                    var header = new byte[9];
                    if (!await ReadExactAsync(stream, header, _cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    var length = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(7));
                    if (length < 12 || length > 2048)
                    {
                        return;
                    }

                    var body = new byte[length];
                    if (!await ReadExactAsync(stream, body, _cts.Token).ConfigureAwait(false))
                    {
                        return;
                    }

                    var reply = BuildResponse(body);
                    if (ResponseDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(ResponseDelay, _cts.Token).ConfigureAwait(false);
                    }

                    if (AllZeroResponse)
                    {
                        Array.Clear(reply, 0, reply.Length);
                    }

                    if (TruncateFrameBytes is int truncateFrame)
                    {
                        reply = reply[..Math.Min(reply.Length, truncateFrame)];
                    }

                    await stream.WriteAsync(reply, _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                    if (DropConnectionAfterResponse || TruncateFrameBytes is not null)
                    {
                        return;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                lock (_clientsGate) { _clients.Remove(client); }
            }
        }
    }

    private byte[] BuildResponse(byte[] body)
    {
        var command = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2));
        var address = body[6] | (body[7] << 8) | (body[8] << 16);
        var deviceCode = body[9];
        var points = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(10));
        lock (DeviceCodes)
        {
            DeviceCodes.Add(deviceCode);
        }

        var memory = Memory(deviceCode);
        var data = new List<byte>();
        if (command == 0x0401)
        {
            lock (Reads)
            {
                Reads.Add((address, points));
            }

            var count = TruncateDataBytes is int truncate
                ? Math.Min(points * 2, truncate)
                : points * 2;
            for (var i = 0; i < count / 2; i++)
            {
                var index = address + i;
                var value = index < memory.Length ? memory[index] : (ushort)0;
                data.Add((byte)(value & 0xFF));
                data.Add((byte)(value >> 8));
            }

            if (count % 2 == 1)
            {
                var index = address + count / 2;
                data.Add((byte)((index < memory.Length ? memory[index] : (ushort)0) & 0xFF));
            }
        }
        else if (command == 0x1401)
        {
            var count = Math.Min(points, (body.Length - 12) / 2);
            for (var i = 0; i < count; i++)
            {
                var index = address + i;
                if (index < memory.Length)
                {
                    memory[index] = (ushort)(body[12 + i * 2] | (body[13 + i * 2] << 8));
                }
            }
        }

        if (ForcedErrorCode is { } err && err != 0)
        {
            data.Clear();
        }

        var reply = new byte[11 + data.Count];
        reply[0] = 0xD0;
        reply[1] = 0x00;
        reply[2] = 0x00;
        reply[3] = 0xFF;
        reply[4] = 0xFF;
        reply[5] = 0x03;
        reply[6] = 0x00;
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(7), (ushort)(2 + data.Count));
        var errorCode = ForcedErrorCode ?? (ushort)0;
        BinaryPrimitives.WriteUInt16LittleEndian(reply.AsSpan(9), errorCode);
        data.CopyTo(reply, 11);
        return reply;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }

    private bool _disposed;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch
        {
            // 关闭监听时忽略。
        }
    }
}
