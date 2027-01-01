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
    protected override PlcAddress? BitAddress => Parse("D102.0");
    protected override string InvalidAddressText => "ZZ100";
    protected override int TimeoutMs => 1000;

    protected override bool CanSimulate(string scenario) => scenario is not ("short-frame" or "all-zero");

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
        _active?.SetFailConnect(false);
        _active?.SetReadError(null);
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
    protected override PlcAddress? BitAddress => null;
    protected override string InvalidAddressText => "DB1.DBW0";
    protected override int TimeoutMs => 800;

    protected override bool CanSimulate(string scenario) => scenario != "bit-address";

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

    // 驱动会还原 IoTClient 的反转，按 PLC 地址升序返回逻辑字序；预置数据也按同样顺序写入。
    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        _server.SetHolding(address.Offset, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _portOverride = FakeModbusTcpServer.GetClosedPort();
    protected override void ConfigureReadTimeout() => _server.ResponseDelay = TimeSpan.FromMilliseconds(1600);
    protected override void DropLink() => _server.DropConnections();
    protected override void ConfigurePlcException() => _server.ForcedExceptionCode = 0x02;
    protected override void ConfigureShortFrame() => _server.TruncateFrameBytes = 4;
    protected override void ConfigureAllZeroResponse() => _server.AllZeroResponse = true;

    protected override void ResetFaults()
    {
        _portOverride = null;
        _server.ResponseDelay = TimeSpan.Zero;
        _server.ForcedExceptionCode = null;
        _server.TruncateFrameBytes = null;
        _server.AllZeroResponse = false;
    }
}

/// <summary>三菱 MC 3E IoTClient 驱动共享契约。</summary>
public sealed class IoTClientMitsubishiMc3EContractTests : PlcDriverContractTestsBase, IAsyncLifetime
{
    private FakeMitsubishiMc3EServer _server = null!;
    private int? _portOverride;

    public Task InitializeAsync()
    {
        _server = new FakeMitsubishiMc3EServer();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    protected override PlcBrand Brand => PlcBrand.MitsubishiMc3E;
    protected override PlcAddress WordAddress => Parse("D100");
    protected override PlcAddress NextWordAddress => Parse("D101");
    protected override PlcAddress? BitAddress => Parse("D102.0");
    protected override string InvalidAddressText => "40001";
    protected override int TimeoutMs => 800;

    protected override bool CanSimulate(string scenario) => scenario is not ("all-zero" or "plc-exception");

    protected override Station ContractStation => new()
    {
        Code = "MC3E-CONTRACT",
        TriggerAddress = "D10",
        EventIdAddress = "D500",
        ConfirmationRequestAddress = "D510",
        ConfirmationAckAddress = "D520"
    };

    protected override IPlcDriver CreateDriver() => new IoTClientPlcDriver(new PlcConnection
    {
        Id = 2,
        Name = "mc3e-contract",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "127.0.0.1",
        Port = _portOverride ?? _server.Port,
        TimeoutMs = TimeoutMs
    });

    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        _server.SetD(address.Offset, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _portOverride = FakeMitsubishiMc3EServer.GetClosedPort();
    protected override void ConfigureReadTimeout() => _server.ResponseDelay = TimeSpan.FromMilliseconds(1600);
    protected override void DropLink() => _server.DropConnections();
    protected override void ConfigurePlcException() => _server.ForcedErrorCode = 0xC051;
    protected override void ConfigureShortFrame() => _server.TruncateFrameBytes = 6;
    protected override void ConfigureAllZeroResponse() => _server.AllZeroResponse = true;

    protected override void ResetFaults()
    {
        _portOverride = null;
        _server.ResponseDelay = TimeSpan.Zero;
        _server.ForcedErrorCode = null;
        _server.TruncateFrameBytes = null;
        _server.AllZeroResponse = false;
    }
}

/// <summary>西门子 S7 IoTClient 驱动共享契约。</summary>
public sealed class IoTClientSiemensS7ContractTests : PlcDriverContractTestsBase, IAsyncLifetime
{
    private FakeSiemensS7Server _server = null!;
    private int? _portOverride;

    public Task InitializeAsync()
    {
        _server = new FakeSiemensS7Server { WordAt = _ => 0 };
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    protected override PlcBrand Brand => PlcBrand.SiemensS7;
    protected override PlcAddress WordAddress => Parse("DB1.DBW100");
    protected override PlcAddress NextWordAddress => Parse("DB1.DBW102");
    protected override PlcAddress? BitAddress => null;
    protected override string InvalidAddressText => "40001";
    protected override int TimeoutMs => 800;

    protected override bool CanSimulate(string scenario) => scenario != "bit-address";

    protected override Station ContractStation => new()
    {
        Code = "S7-CONTRACT",
        TriggerAddress = "DB1.DBW10",
        EventIdAddress = "DB1.DBW200",
        ConfirmationRequestAddress = "DB1.DBW220",
        ConfirmationAckAddress = "DB1.DBW240"
    };

    protected override IPlcDriver CreateDriver() => new IoTClientPlcDriver(new PlcConnection
    {
        Id = 3,
        Name = "s7-contract",
        Brand = PlcBrand.SiemensS7,
        Host = "127.0.0.1",
        Port = _portOverride ?? _server.Port,
        TimeoutMs = TimeoutMs
    });

    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        // S7 字地址按字节偏移，字索引 = address.Offset / 2
        _server.SetDbWord(address.Offset / 2, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _portOverride = FakeSiemensS7Server.GetClosedPort();
    protected override void ConfigureReadTimeout() => _server.ResponseDelay = TimeSpan.FromMilliseconds(1600);
    protected override void DropLink() => _server.DropConnections();
    protected override void ConfigurePlcException() => _server.ForcedErrorCode = 0x05;
    protected override void ConfigureShortFrame() => _server.TruncateFrameBytes = 8;
    protected override void ConfigureAllZeroResponse() => _server.AllZeroResponse = true;

    protected override void ResetFaults()
    {
        _portOverride = null;
        _server.WordAt = _ => 0;
        _server.ResponseDelay = TimeSpan.Zero;
        _server.ForcedErrorCode = null;
        _server.TruncateFrameBytes = null;
        _server.AllZeroResponse = false;
    }
}

/// <summary>欧姆龙 FINS IoTClient 驱动共享契约。</summary>
public sealed class IoTClientOmronFinsContractTests : PlcDriverContractTestsBase, IAsyncLifetime
{
    private FakeOmronFinsServer _server = null!;
    private int? _portOverride;

    public Task InitializeAsync()
    {
        _server = new FakeOmronFinsServer();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    protected override PlcBrand Brand => PlcBrand.OmronFins;
    protected override PlcAddress WordAddress => Parse("D100");
    protected override PlcAddress NextWordAddress => Parse("D101");
    protected override PlcAddress? BitAddress => Parse("D102.0");
    protected override string InvalidAddressText => "40001";
    protected override int TimeoutMs => 800;

    protected override bool CanSimulate(string scenario) => scenario is not ("all-zero" or "plc-exception");

    protected override Station ContractStation => new()
    {
        Code = "FINS-CONTRACT",
        TriggerAddress = "D10",
        EventIdAddress = "D500",
        ConfirmationRequestAddress = "D510",
        ConfirmationAckAddress = "D520"
    };

    protected override IPlcDriver CreateDriver() => new IoTClientPlcDriver(new PlcConnection
    {
        Id = 4,
        Name = "fins-contract",
        Brand = PlcBrand.OmronFins,
        Host = "127.0.0.1",
        Port = _portOverride ?? _server.Port,
        TimeoutMs = TimeoutMs
    });

    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        _server.SetD(address.Offset, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _portOverride = FakeOmronFinsServer.GetClosedPort();
    protected override void ConfigureReadTimeout() => _server.ResponseDelay = TimeSpan.FromMilliseconds(1600);
    protected override void DropLink() => _server.DropConnections();
    protected override void ConfigurePlcException() => _server.ForcedErrorCode = 0x1101;
    protected override void ConfigureShortFrame() => _server.TruncateFrameBytes = 10;
    protected override void ConfigureAllZeroResponse() => _server.AllZeroResponse = true;

    protected override void ResetFaults()
    {
        _portOverride = null;
        _server.ResponseDelay = TimeSpan.Zero;
        _server.ForcedErrorCode = null;
        _server.TruncateFrameBytes = null;
        _server.AllZeroResponse = false;
    }
}

/// <summary>基恩士 KV 上位链路驱动共享契约。</summary>
public sealed class KeyenceKvUpperLinkContractTests : PlcDriverContractTestsBase, IAsyncLifetime
{
    private FakeKeyenceUpperLinkServer _server = null!;
    private int? _portOverride;

    public Task InitializeAsync()
    {
        _server = new FakeKeyenceUpperLinkServer();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _server.DisposeAsync().AsTask();

    protected override PlcBrand Brand => PlcBrand.KeyenceKv;
    protected override PlcAddress WordAddress => Parse("DM100");
    protected override PlcAddress NextWordAddress => Parse("DM101");
    protected override PlcAddress? BitAddress => Parse("DM102.0");
    protected override string InvalidAddressText => "40001";
    protected override int TimeoutMs => 800;

    protected override Station ContractStation => new()
    {
        Code = "KV-CONTRACT",
        TriggerAddress = "DM10",
        EventIdAddress = "DM500",
        ConfirmationRequestAddress = "DM510",
        ConfirmationAckAddress = "DM520"
    };

    protected override IPlcDriver CreateDriver() => new KeyenceUpperLinkPlcDriver(new PlcConnection
    {
        Id = 5,
        Name = "kv-contract",
        Brand = PlcBrand.KeyenceKv,
        Host = "127.0.0.1",
        Port = _portOverride ?? _server.Port,
        TimeoutMs = TimeoutMs
    });

    protected override Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words)
    {
        _server.SetWords("DM", address.Offset, words);
        return Task.CompletedTask;
    }

    protected override void ConfigureConnectionFailure() => _portOverride = FakeKeyenceUpperLinkServer.GetClosedPort();
    protected override void ConfigureReadTimeout() => _server.ResponseDelay = TimeSpan.FromMilliseconds(1600);
    protected override void DropLink() => _server.DropConnections();
    protected override void ConfigurePlcException() => _server.ForcedErrorCode = "E1";
    protected override void ConfigureShortFrame() => _server.TruncateFrameBytes = 1;
    protected override void ConfigureAllZeroResponse() => _server.AllZeroResponse = true;

    protected override void ResetFaults()
    {
        _portOverride = null;
        _server.ResponseDelay = TimeSpan.Zero;
        _server.ForcedErrorCode = null;
        _server.TruncateFrameBytes = null;
        _server.AllZeroResponse = false;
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
    protected override PlcAddress? BitAddress => Parse("D102.0");
    protected override string InvalidAddressText => "40001";
    protected override int TimeoutMs => 1000;

    protected override bool CanSimulate(string scenario) => scenario is not ("short-frame" or "all-zero");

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
        _active?.SetFailConnect(false);
        _active?.SetReadError(null);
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
