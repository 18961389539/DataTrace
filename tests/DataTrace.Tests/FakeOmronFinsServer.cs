using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DataTrace.Tests;

/// <summary>
/// 最小欧姆龙 FINS/TCP 从站：完成节点地址握手，并实现 DM 区字批量读/写。
/// FINS 字数据按高字节在前（大端）上线，与三菱/西门子相反。
/// </summary>
internal sealed class FakeOmronFinsServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ushort[] _dm = new ushort[2048];
    private readonly object _clientsGate = new();
    private readonly List<TcpClient> _clients = [];

    public FakeOmronFinsServer()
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

    public List<(int Address, int Count)> Reads { get; } = [];

    public void SetD(int address, params ushort[] values) => values.CopyTo(_dm, address);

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
                var handshake = await ReadPacketAsync(stream, _cts.Token).ConfigureAwait(false);
                if (handshake is null)
                {
                    return;
                }

                // 节点地址响应：FINS + 长度 16 + command/error + client node/server node，共 24 字节。
                var nodeReply = new byte[24];
                Encoding.ASCII.GetBytes("FINS").CopyTo(nodeReply, 0);
                BinaryPrimitives.WriteUInt32BigEndian(nodeReply.AsSpan(4), 16);
                nodeReply[23] = 0x01;
                await stream.WriteAsync(nodeReply, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);

                while (!_cts.IsCancellationRequested)
                {
                    var body = await ReadPacketAsync(stream, _cts.Token).ConfigureAwait(false);
                    if (body is null)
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

    private static async Task<byte[]?> ReadPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[8];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        if (length > 4096)
        {
            return null;
        }

        var body = new byte[length];
        return await ReadExactAsync(stream, body, ct).ConfigureAwait(false) ? body : null;
    }

    private byte[] BuildResponse(byte[] body)
    {
        // body: command(4) error(4) FINS header(10) MRC/SRC(2) area(1) address(2) bit(1) count(2) [data]
        var mrc = body[18];
        var src = body[19];
        var area = body[20];
        var address = (body[21] << 8) | body[22];
        var count = (body[24] << 8) | body[25];
        var data = new List<byte>();

        if (mrc == 0x01 && src == 0x01)
        {
            lock (Reads)
            {
                Reads.Add((address, count));
            }

            var bytes = TruncateDataBytes is int truncate ? Math.Min(count * 2, truncate) : count * 2;
            for (var i = 0; i < bytes / 2; i++)
            {
                var index = address + i;
                var value = index < _dm.Length ? _dm[index] : (ushort)0;
                data.Add((byte)(value >> 8));
                data.Add((byte)(value & 0xFF));
            }
        }
        else if (mrc == 0x01 && src == 0x02)
        {
            for (var i = 0; i < count; i++)
            {
                var index = address + i;
                var offset = 26 + i * 2;
                if (index < _dm.Length && offset + 1 < body.Length)
                {
                    _dm[index] = (ushort)((body[offset] << 8) | body[offset + 1]);
                }
            }
        }

        if (ForcedErrorCode is { } err && err != 0)
        {
            data.Clear();
        }

        var responseBody = new byte[22 + data.Count];
        responseBody[3] = 0x02;
        if (ForcedErrorCode is { } tcpErr && tcpErr != 0)
        {
            responseBody[7] = 0x01;
        }
        // 8..15 保持 error 为 0；FINS 头直接回显请求的 10 字节。
        Array.Copy(body, 8, responseBody, 8, 10);
        responseBody[18] = 0x01;
        responseBody[19] = src;
        if (ForcedErrorCode is { } finsErr)
        {
            responseBody[20] = (byte)(finsErr >> 8);
            responseBody[21] = (byte)(finsErr & 0xFF);
        }
        data.CopyTo(responseBody, 22);

        var result = new byte[8 + responseBody.Length];
        Encoding.ASCII.GetBytes("FINS").CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4), (uint)responseBody.Length);
        responseBody.CopyTo(result, 8);
        return result;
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
