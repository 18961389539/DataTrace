using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>
/// 模拟器故障注入场景：随机断线、读取超时、错误码、旧/重复事件号、非法数据、
/// PLC 回写失败、进程中途退出、多工站并发触发，以及固定虚拟时间的可重复性。
/// </summary>
public class SimulatorFaultInjectionTests
{
    private static readonly DateTime Epoch = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (InMemoryPlcDriver Driver, VirtualClock Clock, SimulatorFaultProfile Faults) Create(
        SimulatorFaultProfile? faults = null, int seed = 20260101)
    {
        var clock = new VirtualClock(Epoch, seed);
        var profile = faults ?? new SimulatorFaultProfile();
        return (new InMemoryPlcDriver(null, clock, profile), clock, profile);
    }

    private static PlcAddress Addr(InMemoryPlcDriver driver, string text)
    {
        Assert.True(driver.TryParseAddress(text, out var address));
        return address;
    }

    [Fact]
    public async Task Random_disconnect_drops_the_link_and_reports_failure()
    {
        var (driver, _, _) = Create(new SimulatorFaultProfile { RandomDisconnectPercent = 100 });
        await driver.ConnectAsync();

        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(Addr(driver, "D100"), 1));

        Assert.False(driver.IsConnected);
    }

    [Fact]
    public async Task Random_disconnect_with_the_same_seed_hits_the_same_requests()
    {
        static async Task<List<bool>> Sequence(int seed)
        {
            var (driver, _, _) = Create(new SimulatorFaultProfile { RandomDisconnectPercent = 50 }, seed);
            await driver.ConnectAsync();
            var results = new List<bool>();
            for (var i = 0; i < 10; i++)
            {
                try
                {
                    await driver.ReadWordsAsync(Addr(driver, $"D{100 + i}"), 1);
                    results.Add(true);
                }
                catch (PlcDriverException)
                {
                    results.Add(false);
                }
            }

            return results;
        }

        // 同一种子下随机序列固定，故障落点可重复。
        var first = await Sequence(4242);
        var second = await Sequence(4242);
        Assert.Equal(first, second);
        Assert.Contains(false, first);
    }

    [Fact]
    public async Task Read_timeout_is_reported_as_a_timeout_failure()
    {
        var (driver, _, _) = Create(new SimulatorFaultProfile { ReadTimeout = TimeSpan.FromSeconds(2) });
        await driver.ConnectAsync();

        var error = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(Addr(driver, "D100"), 1));

        Assert.Contains("超时", error.Message);
    }

    [Fact]
    public async Task Plc_error_code_is_surfaced_with_the_code()
    {
        var (driver, _, _) = Create(new SimulatorFaultProfile { ErrorCode = 3 });
        await driver.ConnectAsync();

        var error = await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(Addr(driver, "D100"), 1));

        Assert.Contains("错误码 3", error.Message);
        Assert.False(driver.IsConnected);
    }

    [Fact]
    public async Task Stale_event_id_returns_the_previous_identity()
    {
        var (driver, _, faults) = Create();
        await driver.ConnectAsync();
        driver.SetEventIdAddress("D9000");
        driver.SetEventId(10);
        driver.AdvanceEventId();
        faults.EventIdBehavior = SimulatorEventIdBehavior.Stale;

        var words = await driver.ReadWordsAsync(Addr(driver, "D9000"), 4);

        // 停在旧值：上层拿到的不是设备当前事件，确认流程必须拒绝。
        Assert.Equal(10, DeviceEventProtocol.DecodeIdentity(words));
        Assert.Equal(11, driver.CurrentEventId);
    }

    [Fact]
    public async Task Duplicate_event_id_keeps_reporting_the_same_identity()
    {
        var (driver, _, faults) = Create();
        await driver.ConnectAsync();
        driver.SetEventIdAddress("D9000");
        driver.SetEventId(10);
        faults.EventIdBehavior = SimulatorEventIdBehavior.Duplicate;
        driver.AdvanceEventId();

        var first = await driver.ReadWordsAsync(Addr(driver, "D9000"), 4);
        var second = await driver.ReadWordsAsync(Addr(driver, "D9000"), 4);

        Assert.Equal(10, DeviceEventProtocol.DecodeIdentity(first));
        Assert.Equal(10, DeviceEventProtocol.DecodeIdentity(second));
        Assert.Equal(10, driver.CurrentEventId);
    }

    [Fact]
    public async Task Normal_event_id_advances_with_the_device()
    {
        var (driver, _, _) = Create();
        await driver.ConnectAsync();
        driver.SetEventIdAddress("D9000");
        driver.SetEventId(10);
        driver.AdvanceEventId();

        var words = await driver.ReadWordsAsync(Addr(driver, "D9000"), 4);

        Assert.Equal(11, DeviceEventProtocol.DecodeIdentity(words));
    }

    [Fact]
    public async Task Short_frame_response_is_shorter_than_requested()
    {
        var (driver, _, faults) = Create();
        await driver.ConnectAsync();
        faults.InvalidDataMode = SimulatorInvalidDataMode.ShortFrame;

        var words = await driver.ReadWordsAsync(Addr(driver, "D100"), 3);

        Assert.Equal(2, words.Length);
    }

    [Fact]
    public async Task Marker_word_response_carries_the_invalid_marker()
    {
        var (driver, _, faults) = Create();
        await driver.ConnectAsync();
        driver.SetWord("D100", 1234);
        faults.InvalidDataMode = SimulatorInvalidDataMode.MarkerWord;

        var words = await driver.ReadWordsAsync(Addr(driver, "D100"), 1);

        Assert.Equal(0xFFFF, words[0]);
    }

    [Fact]
    public async Task Write_back_failure_is_reported_on_write()
    {
        var (driver, _, faults) = Create();
        await driver.ConnectAsync();
        faults.FailWriteBack = true;

        var error = await Assert.ThrowsAsync<PlcDriverException>(
            () => driver.WriteWordsAsync(Addr(driver, "D100"), [2]));

        Assert.Contains("回写失败", error.Message);
    }

    [Fact]
    public async Task Process_exit_fault_is_fatal_and_repeats()
    {
        var (driver, _, faults) = Create();
        await driver.ConnectAsync();
        faults.ExitProcess = true;

        await Assert.ThrowsAsync<SimulatorProcessExitException>(
            () => driver.ReadWordsAsync(Addr(driver, "D100"), 1));
        await Assert.ThrowsAsync<SimulatorProcessExitException>(
            () => driver.WriteWordsAsync(Addr(driver, "D100"), [1]));
    }

    [Fact]
    public async Task Two_stations_can_trigger_concurrently_without_cross_talk()
    {
        var (driver, _, _) = Create();
        await driver.ConnectAsync();
        driver.Trigger("D10", 1);
        driver.Trigger("D20", 1);

        var reads = await Task.WhenAll(
            driver.ReadWordsAsync(Addr(driver, "D10"), 1),
            driver.ReadWordsAsync(Addr(driver, "D20"), 1),
            driver.ReadWordsAsync(Addr(driver, "D10"), 1));

        Assert.Equal((ushort)1, reads[0][0]);
        Assert.Equal((ushort)1, reads[1][0]);
        Assert.Equal((ushort)1, reads[2][0]);
        Assert.Equal((ushort)1, driver.GetWord("D10"));
        Assert.Equal((ushort)1, driver.GetWord("D20"));
    }

    [Fact]
    public async Task Virtual_clock_makes_timestamps_and_time_repeatable()
    {
        var (driver, clock, _) = Create();
        await driver.ConnectAsync();

        await driver.ReadWordsAsync(Addr(driver, "D100"), 1);
        Assert.Equal(Epoch, driver.LastOperationAt);

        clock.Advance(TimeSpan.FromSeconds(30));
        await driver.ReadWordsAsync(Addr(driver, "D100"), 1);

        Assert.Equal(Epoch.AddSeconds(30), driver.LastOperationAt);
        Assert.Equal(TimeSpan.FromSeconds(30), clock.Elapsed);
    }

    [Fact]
    public void Catalog_can_create_a_simulator_with_faults_and_clock()
    {
        var catalog = new SimulatorCatalog();
        var clock = new VirtualClock(Epoch);
        var faults = new SimulatorFaultProfile { ErrorCode = 4 };

        var driver = catalog.Get(9, clock, faults);

        Assert.Same(driver, catalog.Get(9));
        Assert.Equal(PlcBrand.Simulator, driver.Brand);
        Assert.Equal(4, driver.Faults.ErrorCode);
        Assert.Same(clock, driver.Clock);
    }
}
