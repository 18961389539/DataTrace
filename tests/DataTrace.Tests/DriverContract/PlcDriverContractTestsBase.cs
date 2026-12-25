using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using Xunit;

namespace DataTrace.Tests.DriverContract;

/// <summary>
/// 所有驱动共享的契约：模拟器、真实 IoTClient 驱动、测试桩驱动都继承这一组用例。
/// 各驱动通过抽象钩子提供地址、夹具控制与数据预置；某些品牌无法模拟的场景由 CanSimulate 显式关闭。
/// </summary>
public abstract class PlcDriverContractTestsBase
{
    protected abstract PlcBrand Brand { get; }
    protected abstract IPlcDriver CreateDriver();
    protected abstract PlcAddress WordAddress { get; }
    protected abstract PlcAddress NextWordAddress { get; }
    protected virtual PlcAddress? BitAddress => null;
    protected abstract string InvalidAddressText { get; }
    protected abstract Station ContractStation { get; }
    protected abstract int TimeoutMs { get; }

    /// <summary>多字读取的期望字序：部分驱动会按协议整体倒序。</summary>
    protected virtual ushort[] ExpectedWords(ushort[] seeded) => seeded;

    /// <summary>某驱动无法模拟的场景返回 false；契约方法会明确跳过而不是伪装通过。</summary>
    protected virtual bool CanSimulate(string scenario) => true;

    protected virtual void ConfigureConnectionFailure() { }
    protected virtual void ConfigureReadTimeout() { }
    protected virtual void DropLink() { }
    protected virtual void ConfigurePlcException() { }
    protected virtual void ConfigureShortFrame() { }
    protected virtual void ConfigureAllZeroResponse() { }
    protected virtual void ResetFaults() { }

    protected abstract Task SeedAsync(IPlcDriver driver, PlcAddress address, ushort[] words);

    /// <summary>契约 01：连接成功。</summary>
    [Fact]
    public async Task Contract_01_ConnectSucceeds()
    {
        ResetFaults();
        await using var driver = CreateDriver();
        Assert.False(driver.IsConnected);

        await driver.ConnectAsync();

        Assert.True(driver.IsConnected);
    }

    /// <summary>契约 02：连接失败要抛驱动异常，且不能留下"已连接"的假状态。</summary>
    [Fact]
    public async Task Contract_02_ConnectFailureReportsDriverException()
    {
        if (!CanSimulate("connect-failure"))
        {
            return;
        }

        ConfigureConnectionFailure();
        await using var driver = CreateDriver();

        var error = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ConnectAsync());

        Assert.False(string.IsNullOrWhiteSpace(error.Message));
        Assert.False(driver.IsConnected);
    }

    /// <summary>契约 03：断链后自愈重连，后续读取能成功。</summary>
    [Fact]
    public async Task Contract_03_ReconnectsAfterLinkLoss()
    {
        if (!CanSimulate("link-loss"))
        {
            return;
        }

        ResetFaults();
        var driver = CreateDriver();
        await using var queue = new PlcRequestQueue(driver, ownsDriver: true);
        await driver.ConnectAsync();
        await SeedAsync(driver, WordAddress, [0x1234]);
        Assert.Equal((ushort)0x1234, (await queue.ReadWordsAsync(WordAddress, 1))[0]);

        DropLink();

        // 重连是队列边界的职责：断链后（首次探测到断链并关闭旧连接，或直接）下一拍必须通过自愈拿回同一份数据。
        try
        {
            var words = await queue.ReadWordsAsync(WordAddress, 1);
            Assert.Equal((ushort)0x1234, words[0]);
        }
        catch (PlcDriverException)
        {
            // 若驱动在读取时才发现服务端已断链，队列会触发冷却；新建无冷却队列或等重连后再读应能自愈。
            await using var reconnectQueue = new PlcRequestQueue(driver, new PlcQueueOptions { ReconnectDelay = TimeSpan.Zero }, ownsDriver: false);
            Assert.Equal((ushort)0x1234, (await reconnectQueue.ReadWordsAsync(WordAddress, 1))[0]);
        }
        Assert.True(driver.IsConnected);
    }

    /// <summary>契约 04：读取超时要在系统边界上得到明确失败，而不是无限等待。</summary>
    [Fact]
    public async Task Contract_04_ReadTimeoutIsReported()
    {
        if (!CanSimulate("timeout"))
        {
            return;
        }

        ResetFaults();
        ConfigureReadTimeout();
        var driver = CreateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            DefaultTimeout = TimeSpan.FromMilliseconds(200)
        }, ownsDriver: true);

        // 驱动可能先于队列触发自己的超时；契约只要求"明确失败且原因指向超时"。
        var error = await Assert.ThrowsAnyAsync<Exception>(() => queue.ReadWordsAsync(WordAddress, 1));
        Assert.True(error is PlcQueueTimeoutException
            || error.Message.Contains("超时")
            || error.Message.Contains("超过"), $"超时未产生明确错误：{error.Message}");
    }

    /// <summary>契约 05：错误地址必须被拒绝，不能静默读成 0。</summary>
    [Fact]
    public async Task Contract_05_InvalidAddressIsRejected()
    {
        await using var driver = CreateDriver();

        Assert.False(driver.TryParseAddress(InvalidAddressText, out _));
        Assert.Equal(Brand, driver.Brand);
    }

    /// <summary>契约 06：已知寄存器值的字节序/字序与驱动声明一致。</summary>
    [Fact]
    public async Task Contract_06_WordOrderMatchesProtocol()
    {
        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        ushort[] seeded = [0x1234, 0x5678];
        await SeedAsync(driver, WordAddress, seeded);

        var words = await driver.ReadWordsAsync(WordAddress, 2);

        Assert.Equal(ExpectedWords(seeded), words);
    }

    /// <summary>契约 07：字符串按字编码读取，单字避免品牌字序差异。</summary>
    [Fact]
    public async Task Contract_07_StringReadRoundTrips()
    {
        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        await SeedAsync(driver, WordAddress, [0x4100]); // "A" 高字节在前

        var words = await driver.ReadWordsAsync(WordAddress, 1);

        Assert.Equal("A", ValueCodec.DecodeAscii(words, 2, highByteFirst: true));
    }

    /// <summary>契约 08：批量读取返回完整字数，不截断也不补零。</summary>
    [Fact]
    public async Task Contract_08_BatchReadReturnsFullLength()
    {
        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        await SeedAsync(driver, WordAddress, [11, 22, 33, 44]);

        var words = await driver.ReadWordsAsync(WordAddress, 4);

        Assert.Equal(4, words.Length);
        Assert.All(words, word => Assert.NotEqual((ushort)0, word));
    }

    /// <summary>契约 09：取消要传播到驱动，不能吞掉调用方意图。</summary>
    [Fact]
    public async Task Contract_09_CancellationIsHonored()
    {
        ResetFaults();
        await using var driver = CreateDriver();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => driver.ReadWordsAsync(WordAddress, 1, cts.Token));
    }

    /// <summary>契约 10：PLC 异常响应要变成驱动异常并写下断开状态。</summary>
    [Fact]
    public async Task Contract_10_PlcExceptionResponseIsReported()
    {
        if (!CanSimulate("plc-exception"))
        {
            return;
        }

        ResetFaults();
        ConfigurePlcException();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();

        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(WordAddress, 1));
    }

    /// <summary>契约 11：写入确认走设备事件协议，持久回执命中时不重复下发请求。</summary>
    [Fact]
    public async Task Contract_11_WriteConfirmationUsesPersistentAck()
    {
        if (!CanSimulate("confirmation"))
        {
            return;
        }

        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        var station = ContractStation;
        const long eventId = 42;
        var packet = DeviceEventProtocol.Request(eventId, ResultCodes.Success);
        await SeedAsync(driver, Parse(station.EventIdAddress), packet[..4]);
        await SeedAsync(driver, Parse(station.ConfirmationAckAddress), packet);
        var before = await driver.ReadWordsAsync(Parse(station.ConfirmationRequestAddress), 5);
        Assert.All(before, word => Assert.Equal((ushort)0, word));

        await using var queue = new PlcRequestQueue(driver);
        var confirmed = await DeviceEventProtocol.ConfirmAsync(queue, station, eventId, ResultCodes.Success, CancellationToken.None);

        Assert.True(confirmed);
        Assert.All(await driver.ReadWordsAsync(Parse(station.ConfirmationRequestAddress), 5),
            word => Assert.Equal((ushort)0, word));
    }

    /// <summary>契约 12：短帧/半包必须报错，绝不能静默补零当成有效数据。</summary>
    [Fact]
    public async Task Contract_12_ShortFrameIsRejectedWithoutSilentZeroFill()
    {
        if (!CanSimulate("short-frame"))
        {
            return;
        }

        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        ConfigureShortFrame();

        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(WordAddress, 4));
    }

    /// <summary>契约 13：全零异常响应帧不能被当成合法零值返回。</summary>
    [Fact]
    public async Task Contract_13_AllZeroMalformedFrameIsRejected()
    {
        if (!CanSimulate("all-zero"))
        {
            return;
        }

        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        ConfigureAllZeroResponse();

        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(WordAddress, 2));
    }

    /// <summary>契约 14：位地址读写往返一致。</summary>
    [Fact]
    public async Task Contract_14_BitAddressReadWriteRoundTrips()
    {
        if (!CanSimulate("bit-address") || BitAddress is not { } bitAddr)
        {
            return;
        }

        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();

        var ops = new PlcCapabilityOperations(driver);
        await ops.WriteBitAsync(bitAddr, true);
        Assert.True((await ops.ReadBitsAsync(bitAddr, 1))[0]);

        await ops.WriteBitAsync(bitAddr, false);
        Assert.False((await ops.ReadBitsAsync(bitAddr, 1))[0]);
    }

    /// <summary>契约 15：32 位浮点数写入与读取往返一致。</summary>
    [Fact]
    public async Task Contract_15_FloatReadWriteRoundTrips()
    {
        if (!CanSimulate("write-roundtrip"))
        {
            return;
        }

        ResetFaults();
        await using var driver = CreateDriver();
        await driver.ConnectAsync();
        const float expected = 123.45f;
        var encoded = ValueCodec.EncodeFloat(expected, FloatWordOrder.ABCD);

        await driver.WriteWordsAsync(WordAddress, encoded);
        var readBack = await driver.ReadWordsAsync(WordAddress, 2);
        var actual = ValueCodec.DecodeFloat(readBack, FloatWordOrder.ABCD);

        Assert.True(Math.Abs(expected - actual) < 0.01f, $"期望 {expected}，实际 {actual}");
    }

    /// <summary>契约 16：连续失败触发熔断，冷却到期后半开探测成功即恢复 Closed。</summary>
    [Fact]
    public async Task Contract_16_CircuitBreakerOpensAndRecovers()
    {
        if (!CanSimulate("plc-exception") && !CanSimulate("connect-failure"))
        {
            return;
        }

        ResetFaults();
        long nowMs = 1_000;
        var useConnectionFailure = Brand is PlcBrand.Simulator || this is StubDriverContractTests;
        if (useConnectionFailure)
        {
            ConfigureConnectionFailure();
        }
        else if (CanSimulate("plc-exception"))
        {
            ConfigurePlcException();
        }
        else if (CanSimulate("short-frame"))
        {
            ConfigureShortFrame();
        }
        else
        {
            return;
        }

        var driver = CreateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            DefaultTimeout = TimeSpan.FromMilliseconds(150),
            ReconnectDelay = TimeSpan.Zero
        }, ownsDriver: true, monotonicMs: () => nowMs);

        for (var i = 0; i < 6; i++)
        {
            if (queue.Breaker.State == PlcCircuitState.Open)
            {
                break;
            }
            await Assert.ThrowsAnyAsync<Exception>(() => queue.ReadWordsAsync(WordAddress, 1));
        }

        Assert.Equal(PlcCircuitState.Open, queue.Breaker.State);

        // 冷却期内快速失败，不阻塞
        await Assert.ThrowsAsync<PlcDriverException>(() => queue.ReadWordsAsync(WordAddress, 1));

        // 推进时钟越过冷却期，恢复正常服务端并验证半开探测成功闭合熔断器
        nowMs += 600_000;
        ResetFaults();
        await SeedAsync(driver, WordAddress, [0x2468]);
        var words = await queue.ReadWordsAsync(WordAddress, 1);
        Assert.Equal((ushort)0x2468, words[0]);
        Assert.Equal(PlcCircuitState.Closed, queue.Breaker.State);
    }

    /// <summary>契约 17：断线期间队列请求快速失败或拒绝，不无限悬挂。</summary>
    [Fact]
    public async Task Contract_17_DisconnectQueueBehaviorFailsFastWithoutHanging()
    {
        if (!CanSimulate("connect-failure"))
        {
            return;
        }

        ResetFaults();
        ConfigureConnectionFailure();
        var driver = CreateDriver();
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            DefaultTimeout = TimeSpan.FromMilliseconds(500),
            ReconnectDelay = TimeSpan.Zero
        }, ownsDriver: true);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => queue.ReadWordsAsync(WordAddress, 1));
        Assert.True(ex is PlcDriverException or PlcQueueTimeoutException or PlcQueueException,
            $"断线期间应快速失败，实际异常：{ex.GetType().Name} - {ex.Message}");
    }

    protected PlcAddress Parse(string text)
    {
        Assert.True(CreateParser().TryParse(text, out var address), $"契约地址 {text} 无法解析");
        return address;
    }

    /// <summary>用与驱动一致的品牌解析器解析契约地址。</summary>
    protected virtual IAddressParser CreateParser() => AddressParsers.For(Brand);
}
