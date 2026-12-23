using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Drivers.IoTClient;

namespace DataTrace.Tests;

/// <summary>
/// 基恩士 KV 系列上位链路驱动：地址解析、ASCII 命令/响应、取消、超时与错误码。
/// </summary>
public partial class KeyenceKvDriverTests
{
    [Fact]
    public void Keyence_parser_normalizes_devices_and_rejects_invalid_addresses()
    {
        var parser = new KeyenceKvAddressParser();

        Assert.True(parser.TryParse("DM100", out var dm));
        Assert.Equal("DM", dm.Area);
        Assert.Equal(100, dm.Offset);
        Assert.Equal(AddressKind.Word, dm.Kind);
        Assert.Equal("DM100", dm.Original);

        // 现场常见的 D100 写法兼容为 DM100。
        Assert.True(parser.TryParse("d5", out var alias));
        Assert.Equal("DM", alias.Area);
        Assert.Equal(5, alias.Offset);
        Assert.Equal("DM5", alias.Original);

        Assert.True(parser.TryParse("R100", out var relay));
        Assert.Equal(AddressKind.Bit, relay.Kind);

        Assert.True(parser.TryParse("EM20.3", out var bit));
        Assert.Equal(AddressKind.Bit, bit.Kind);
        Assert.Equal(3, bit.BitIndex);

        Assert.False(parser.TryParse("ZZ100", out _));
        Assert.False(parser.TryParse("DM100.16", out _));
        Assert.False(parser.TryParse("", out _));
    }

    [Fact]
    public async Task Keyence_capabilities_ranges_and_driver_factory_are_registered()
    {
        Assert.Equal(160, PlcCapabilities.For(PlcBrand.KeyenceKv).MaxWordsPerRead);
        Assert.Equal(160, PlcCapabilities.For(PlcBrand.KeyenceKv).MaxWordsPerWrite);
        Assert.Contains("DM", PlcAddressRanges.AreasFor(PlcBrand.KeyenceKv));
        Assert.NotNull(PlcAddressRanges.For(PlcBrand.KeyenceKv, "DM"));
        Assert.NotNull(PlcAddressRanges.For(PlcBrand.KeyenceKv, "R"));
        Assert.Contains(PlcDriverCompatibilityMatrix.All, entry => entry.Brand == PlcBrand.KeyenceKv);

        var factory = new IoTClientDriverFactory();
        Assert.True(factory.CanCreate(PlcBrand.KeyenceKv));
        var connection = new PlcConnection
        {
            Id = 1,
            Name = "KV01",
            Brand = PlcBrand.KeyenceKv,
            Host = "127.0.0.1",
            Port = 8501,
            TimeoutMs = 500
        };
        await using var driver = factory.Create(connection);
        Assert.IsType<KeyenceUpperLinkPlcDriver>(driver);
        Assert.Equal(PlcBrand.KeyenceKv, driver.Brand);
    }

    [Fact]
    public async Task Keyence_driver_passes_unified_contract()
    {
        await using var server = new FakeKeyenceServer();
        await using var driver = new KeyenceUpperLinkPlcDriver(Connection(server.Port));
        await PlcDriverContractHarness.RunAsync(driver, "DM100", "DM101");
    }

    [Fact]
    public async Task Keyence_driver_reads_and_writes_with_upper_link_ascii_commands()
    {
        await using var server = new FakeKeyenceServer();
        server.Seed("DM100", 0x1234, 0x5678);
        await using var driver = new KeyenceUpperLinkPlcDriver(Connection(server.Port));
        var parser = new KeyenceKvAddressParser();
        Assert.True(parser.TryParse("DM100", out var address));

        await driver.ConnectAsync();
        var words = await driver.ReadWordsAsync(address, 2);
        Assert.Equal(new ushort[] { 0x1234, 0x5678 }, words);
        Assert.Contains("RDS DM100.U 2", server.Commands);

        await driver.WriteWordsAsync(address, [0x0010, 0x0020]);
        Assert.Contains("WRS DM100.U 2 16 32", server.Commands);
        Assert.Equal(new ushort[] { 0x0010, 0x0020 }, await driver.ReadWordsAsync(address, 2));
        Assert.True(((IPlcDriverDiagnostics)driver).LastReadElapsedMs >= 0);
    }

    [Fact]
    public async Task Keyence_driver_surfaces_error_codes_and_timeouts()
    {
        await using var server = new FakeKeyenceServer { ForceErrorCode = "E1" };
        await using var driver = new KeyenceUpperLinkPlcDriver(Connection(server.Port));
        Assert.True(driver.TryParseAddress("DM0", out var address));
        await driver.ConnectAsync();

        var error = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(address, 1));
        Assert.Contains("E1", error.Message);
        Assert.Contains("命令异常", error.Message);
        Assert.False(driver.IsConnected);

        await using var slowServer = new FakeKeyenceServer { ResponseDelay = TimeSpan.FromMilliseconds(600) };
        await using var slowDriver = new KeyenceUpperLinkPlcDriver(Connection(slowServer.Port, timeoutMs: 80));
        Assert.True(slowDriver.TryParseAddress("DM0", out var slowAddress));
        await slowDriver.ConnectAsync();
        var timeout = await Assert.ThrowsAsync<PlcDriverException>(() => slowDriver.ReadWordsAsync(slowAddress, 1));
        Assert.Contains("超时", timeout.Message);

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => slowDriver.ReadWordsAsync(slowAddress, 1, canceled.Token));
    }

    [Fact]
    public async Task Keyence_driver_rejects_bit_addresses_and_oversized_requests()
    {
        await using var driver = new KeyenceUpperLinkPlcDriver(Connection(FakeModbusTcpServer.GetClosedPort()));
        Assert.True(driver.TryParseAddress("R100", out var bitAddress));
        var bitError = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(bitAddress, 1));
        Assert.Contains("字地址", bitError.Message);

        Assert.True(driver.TryParseAddress("DM0", out var wordAddress));
        var countError = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(wordAddress, 161));
        Assert.Contains("160", countError.Message);
    }

    private static PlcConnection Connection(int port, int timeoutMs = 1500) => new()
    {
        Id = 9,
        Name = "KV01",
        Brand = PlcBrand.KeyenceKv,
        Host = "127.0.0.1",
        Port = port,
        TimeoutMs = timeoutMs
    };

    private sealed partial class FakeKeyenceServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, ushort> _words = new(StringComparer.OrdinalIgnoreCase);
        private readonly Task _acceptLoop;

        public FakeKeyenceServer()
        {
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public ConcurrentQueue<string> Commands { get; } = new();

        public string? ForceErrorCode { get; set; }

        public TimeSpan ResponseDelay { get; set; }

        public void Seed(string startAddress, params ushort[] words)
        {
            var (area, offset) = SplitDevice(startAddress);
            for (var i = 0; i < words.Length; i++)
            {
                _words[$"{area}{offset + i}"] = words[i];
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleAsync(client));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                while (!_cts.IsCancellationRequested)
                {
                    var command = await ReadCommandAsync(stream);
                    if (command is null)
                    {
                        return;
                    }

                    Commands.Enqueue(command);
                    if (ResponseDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(ResponseDelay, _cts.Token);
                    }

                    var response = BuildResponse(command);
                    var bytes = Encoding.ASCII.GetBytes(response);
                    await stream.WriteAsync(bytes, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                }
            }
        }

        private async Task<string?> ReadCommandAsync(NetworkStream stream)
        {
            var text = new StringBuilder();
            var buffer = new byte[1];
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, 1), _cts.Token);
                if (read == 0)
                {
                    return null;
                }

                var ch = (char)buffer[0];
                if (ch == '\r')
                {
                    return text.ToString();
                }

                if (ch != '\n')
                {
                    text.Append(ch);
                }
            }
        }

        private string BuildResponse(string command)
        {
            if (ForceErrorCode is { } code)
            {
                return code + "\r\n";
            }

            var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length >= 3 && tokens[0] == "RDS")
            {
                var deviceSpec = tokens[1];
                var dot = deviceSpec.IndexOf('.');
                var device = dot >= 0 ? deviceSpec[..dot] : deviceSpec;
                var (area, offset) = SplitDevice(device);
                var count = int.Parse(tokens[2]);
                var values = Enumerable.Range(0, count)
                    .Select(i => _words.GetValueOrDefault($"{area}{offset + i}", (ushort)0));
                return string.Join(' ', values) + "\r\n";
            }

            if (tokens.Length >= 4 && tokens[0] == "WRS")
            {
                var deviceSpec = tokens[1];
                var dot = deviceSpec.IndexOf('.');
                var device = dot >= 0 ? deviceSpec[..dot] : deviceSpec;
                var (area, offset) = SplitDevice(device);
                var count = int.Parse(tokens[2]);
                for (var i = 0; i < count && 3 + i < tokens.Length; i++)
                {
                    _words[$"{area}{offset + i}"] = ushort.Parse(tokens[3 + i]);
                }

                return "OK\r\n";
            }

            return "E1\r\n";
        }

        private static (string Area, int Offset) SplitDevice(string device)
        {
            var match = DevicePattern().Match(device.ToUpperInvariant());
            if (!match.Success)
            {
                throw new FormatException($"无法识别设备地址 {device}");
            }

            return (match.Groups["area"].Value, int.Parse(match.Groups["offset"].Value));
        }

        [GeneratedRegex("^(?<area>[A-Z]+)(?<offset>[0-9]+)$")]
        private static partial Regex DevicePattern();

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _acceptLoop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }

            _cts.Dispose();
        }
    }
}
