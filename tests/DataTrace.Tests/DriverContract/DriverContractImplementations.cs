using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Drivers.IoTClient;
using DataTrace.Plc.Simulator;
using Xunit;

namespace DataTrace.Tests.DriverContract;

/// <summary>模拟器驱动共享契约。</summary>
public sealed class SimulatorDriverContractTests : PlcDriverContractTestsBase
{
    private InMemoryPlcDriver? _active;
    private bool _failConnect;
    private bool _plcException;
    private TimeSpan _latency;

    protected override PlcBrand Brand => PlcBrand.Simulator;
    protected override PlcAddress WordAddress => Parse("D100");
    protected override PlcAddress NextWordAddress => Parse("D101");
    protected override string InvalidAddressText => "ZZ100";
    protected override int TimeoutMs => 1000;

    protected override Station ContractStation => new()
    {
        Code = "SIM-CONTRACT",
        TriggerAddress = "D10",
        EventIdAddress = "D9000",
        ConfirmationRequestAddress = "D9010",
        ConfirmationAckAddress = "D9020"
    };

    protected override IPlcDriver CreateDriver()
    {
        var driver = new InMemoryPlcDriver(_latency);
        driver.SetFailConnect(_failConnect);
        driver.SetReadError(_plcException ? "E01" : null);
        _active = driver;
        return driver;
    }

    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        ((InMemoryPlcDriver)driver).SetWords(address, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _failConnect = true;
    protected override void ConfigureReadTimeout() => _latency = TimeSpan.FromMilliseconds(800);
    protected override void DropLink() => _active?.DropLink();
    protected override void ConfigurePlcException() => _plcException = true;

    protected override void ResetFaults()
    {
        _failConnect = false;
        _plcException = false;
        _latency = TimeSpan.Zero;
    }
}

/// <summary>真实 IoTClient 驱动共享契约，用假 Modbus 从站提供确定性响应。</summary>
public sealed class IoTClientDriverContractTests : PlcDriverContractTestsBase, IAsyncLifetime
{
    private FakeModbusTcpServer _server = null!;
    private int? _portOverride;

    public Task InitializeAsync()
    {
        _server = new FakeModbusTcpServer();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    protected override PlcBrand Brand => PlcBrand.ModbusTcp;
    protected override PlcAddress WordAddress => Parse("40001");
    protected override PlcAddress NextWordAddress => Parse("40002");
    protected override string InvalidAddressText => "D100";
    protected override int TimeoutMs => 800;

    protected override Station ContractStation => new()
    {
        Code = "MODBUS-CONTRACT",
        TriggerAddress = "40041",
        EventIdAddress = "40001",
        ConfirmationRequestAddress = "40011",
        ConfirmationAckAddress = "40021"
    };

    protected override IPlcDriver CreateDriver() => new IoTClientPlcDriver(new PlcConnection
    {
        Id = 1,
        Name = "contract",
        Brand = PlcBrand.ModbusTcp,
        Host = "127.0.0.1",
        Port = _portOverride ?? _server.Port,
        TimeoutMs = TimeoutMs
    });

    // IoTClient 的 Modbus 读路径会把整段字节反转，驱动再按小端组字：多字读取字序倒置。
    // 预置数据时先倒过来，驱动读出的才是契约里的逻辑顺序（事件块解码也依赖这一点）。
    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        var reversed = words.ToArray();
        Array.Reverse(reversed);
        _server.SetHolding(address.Offset, reversed);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _portOverride = FakeModbusTcpServer.GetClosedPort();
    protected override void ConfigureReadTimeout() => _server.ResponseDelay = TimeSpan.FromMilliseconds(1600);
    protected override void DropLink() => _server.DropConnections();
    protected override void ConfigurePlcException() => _server.ForcedExceptionCode = 0x02;

    protected override void ResetFaults()
    {
        _portOverride = null;
        _server.ResponseDelay = TimeSpan.Zero;
        _server.ForcedExceptionCode = null;
    }
}

/// <summary>测试桩驱动共享契约：验证契约不依赖具体厂商实现。</summary>
public sealed class StubDriverContractTests : PlcDriverContractTestsBase
{
    private ContractStubDriver? _active;
    private bool _failConnect;
    private bool _plcException;
    private TimeSpan _latency;

    protected override PlcBrand Brand => PlcBrand.MitsubishiMc3E;
    protected override PlcAddress WordAddress => Parse("D100");
    protected override PlcAddress NextWordAddress => Parse("D101");
    protected override string InvalidAddressText => "40001";
    protected override int TimeoutMs => 1000;

    protected override Station ContractStation => new()
    {
        Code = "STUB-CONTRACT",
        TriggerAddress = "D10",
        EventIdAddress = "D9000",
        ConfirmationRequestAddress = "D9010",
        ConfirmationAckAddress = "D9020"
    };

    protected override IPlcDriver CreateDriver()
    {
        _active = new ContractStubDriver(_latency);
        _active.SetFailConnect(_failConnect);
        _active.SetReadError(_plcException ? "STUB-ERR" : null);
        return _active;
    }

    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        ((ContractStubDriver)driver).SetWords(address, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _failConnect = true;
    protected override void ConfigureReadTimeout() => _latency = TimeSpan.FromMilliseconds(800);
    protected override void DropLink() => _active?.DropLink();
    protected override void ConfigurePlcException() => _plcException = true;

    protected override void ResetFaults()
    {
        _failConnect = false;
        _plcException = false;
        _latency = TimeSpan.Zero;
    }
}

/// <summary>纯内存测试驱动，注入故障响应的入口与真实驱动一致。</summary>
internal sealed class ContractStubDriver(TimeSpan latency) : IPlcDriver
{
    private readonly Dictionary<(string Area, int Offset), ushort> _words = [];
    private bool _connected;
    private bool _failConnect;
    private string? _readError;

    public PlcBrand Brand => PlcBrand.MitsubishiMc3E;
    public PlcCapabilities Capabilities => PlcCapabilities.MitsubishiMc3E;
    public bool IsConnected => _connected;

    public void SetFailConnect(bool fail) => _failConnect = fail;
    public void SetReadError(string? reason) => _readError = reason;
    public void DropLink() => _connected = false;

    public void SetWords(PlcAddress start, ushort[] words)
    {
        for (var i = 0; i < words.Length; i++)
        {
            _words[(start.Area, start.Offset + i)] = words[i];
        }
    }

    public bool TryParseAddress(string text, out PlcAddress address)
        => new MitsubishiAddressParser().TryParse(text, out address);

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_failConnect)
        {
            throw new PlcDriverException("测试桩连接失败");
        }

        _connected = true;
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _connected = false;
        return Task.CompletedTask;
    }

    public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_connected)
        {
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
        }

        if (latency > TimeSpan.Zero)
        {
            await Task.Delay(latency, cancellationToken).ConfigureAwait(false);
        }

        if (_readError is not null)
        {
            throw new PlcDriverException($"PLC 异常响应：{_readError}");
        }

        var result = new ushort[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            _words.TryGetValue((start.Area, start.Offset + i), out result[i]);
        }

        return result;
    }

    public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SetWords(start, words);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _connected = false;
        return ValueTask.CompletedTask;
    }
}
