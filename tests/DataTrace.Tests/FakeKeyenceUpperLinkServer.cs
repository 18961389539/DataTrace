using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DataTrace.Tests;

/// <summary>
/// 最小基恩士 KV 上位链路（ASCII，TCP）从站：支持 RDS / WRS（字批量读写）及故障注入。
/// </summary>
internal sealed class FakeKeyenceUpperLinkServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly object _clientsGate = new();
    private readonly List<TcpClient> _clients = [];
    private readonly Dictionary<string, ushort[]> _areas = new(StringComparer.OrdinalIgnoreCase);

    public FakeKeyenceUpperLinkServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }
    public int ConnectionCount { get; private set; }
    public TimeSpan ResponseDelay { get; set; }
    public string? ForcedErrorCode { get; set; }
    public int? TruncateFrameBytes { get; set; }
    public bool AllZeroResponse { get; set; }
    public bool DropConnectionAfterResponse { get; set; }

    public void SetWords(string area, int address, params ushort[] words)
    {
        var memory = Area(area);
        for (var i = 0; i < words.Length && address + i < memory.Length; i++)
        {
            memory[address + i] = words[i];
        }
    }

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

    private ushort[] Area(string area)
    {
        lock (_areas)
        {
            if (!_areas.TryGetValue(area, out var mem))
            {
                mem = new ushort[16384];
                _areas[area] = mem;
            }
            return mem;
        }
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
                var buffer = new byte[4096];
                var acc = new StringBuilder();
                while (!_cts.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        return;
                    }

                    acc.Append(Encoding.ASCII.GetString(buffer, 0, n));
                    while (true)
                    {
                        var text = acc.ToString();
                        var crIdx = text.IndexOf('\r');
                        if (crIdx < 0)
                        {
                            break;
                        }

                        var line = text[..crIdx].Trim();
                        acc.Remove(0, crIdx + 1);
                        if (line.Length == 0)
                        {
                            continue;
                        }

                        var replyText = HandleCommand(line);
                        var replyBytes = Encoding.ASCII.GetBytes(replyText);
                        if (ResponseDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(ResponseDelay, _cts.Token).ConfigureAwait(false);
                        }

                        if (AllZeroResponse)
                        {
                            Array.Clear(replyBytes, 0, replyBytes.Length);
                        }

                        if (TruncateFrameBytes is int truncateFrame)
                        {
                            replyBytes = replyBytes[..Math.Min(replyBytes.Length, truncateFrame)];
                        }

                        await stream.WriteAsync(replyBytes, _cts.Token).ConfigureAwait(false);
                        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                        if (DropConnectionAfterResponse || TruncateFrameBytes is not null)
                        {
                            return;
                        }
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

    private string HandleCommand(string line)
    {
        if (!string.IsNullOrWhiteSpace(ForcedErrorCode))
        {
            return $"{ForcedErrorCode}\r\n";
        }

        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return "E0\r\n";
        }

        var op = parts[0].ToUpperInvariant();
        var (area, offset) = ParseDevice(parts[1]);
        if (!int.TryParse(parts[2], CultureInfo.InvariantCulture, out var count) || count <= 0)
        {
            return "E0\r\n";
        }

        var memory = Area(area);
        if (op == "RDS")
        {
            var values = new string[count];
            for (var i = 0; i < count; i++)
            {
                values[i] = (offset + i < memory.Length ? memory[offset + i] : (ushort)0)
                    .ToString(CultureInfo.InvariantCulture);
            }
            return string.Join(' ', values) + "\r\n";
        }

        if (op == "WRS")
        {
            for (var i = 0; i < count && 3 + i < parts.Length; i++)
            {
                if (ushort.TryParse(parts[3 + i], CultureInfo.InvariantCulture, out var v) && offset + i < memory.Length)
                {
                    memory[offset + i] = v;
                }
            }
            return "OK\r\n";
        }

        return "E0\r\n";
    }

    private static (string Area, int Offset) ParseDevice(string token)
    {
        var dot = token.IndexOf('.');
        var core = dot >= 0 ? token[..dot] : token;
        var idx = 0;
        while (idx < core.Length && char.IsLetter(core[idx]))
        {
            idx++;
        }
        var area = core[..idx];
        var offset = int.Parse(core[idx..], CultureInfo.InvariantCulture);
        return (area, offset);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        DropConnections();
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }
}
