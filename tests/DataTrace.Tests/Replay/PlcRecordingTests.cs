using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Collector;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Storage;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using Xunit;

namespace DataTrace.Tests.Replay;

public sealed class PlcRecordingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dt-rec-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RecordingPlcDriver_PassesThroughWhenIdle_AndRecordsReadsAndFaultsWhenActive()
    {
        var store = new FilePlcRecordingStore(_tempDir);
        var coordinator = new PlcRecordingCoordinator(store);
        var inner = new StubPlcDriver();
        var driver = new RecordingPlcDriver(connectionId: 1, inner, coordinator, ownsInner: false);

        Assert.True(driver.TryParseAddress("D100", out var addr));

        // 1. Idle pass-through: nothing recorded
        var idleWords = await driver.ReadWordsAsync(addr, 2);
        Assert.Equal([10, 20], idleWords);
        Assert.False(coordinator.GetStatus().IsRecording);

        // 2. Start recording
        var status = await coordinator.StartAsync(new PlcRecordingOptions
        {
            Name = "Test Session",
            ConnectionIds = [1],
            MaxDurationMinutes = 10,
            MaxOperations = 100,
            CaptureSnapshot = false
        });
        Assert.True(status.IsRecording);

        await driver.ConnectAsync();
        var recWords = await driver.ReadWordsAsync(addr, 2);
        Assert.Equal([10, 20], recWords);

        inner.NextException = new PlcDriverException("Simulated timeout");
        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(addr, 2));

        var session = await coordinator.StopAsync("测试结束");
        Assert.NotNull(session);
        Assert.Equal(3, session!.Operations.Count);
        Assert.Equal(PlcOperationKind.Connect, session.Operations[0].OperationKind);
        Assert.True(session.Operations[1].Succeeded);
        Assert.Equal([10, 20], session.Operations[1].RawWords);
        Assert.False(session.Operations[2].Succeeded);
        Assert.Equal("PlcDriverException", session.Operations[2].ExceptionType);

        var loaded = await store.LoadAsync(session.Id);
        Assert.NotNull(loaded);
        Assert.Equal(3, loaded!.Operations.Count);
    }

    [Fact]
    public async Task RecordingCoordinator_AutoStopsWhenMaxOperationsReached()
    {
        var store = new FilePlcRecordingStore(_tempDir);
        var coordinator = new PlcRecordingCoordinator(store);
        var inner = new StubPlcDriver();
        var driver = new RecordingPlcDriver(connectionId: 2, inner, coordinator, ownsInner: false);
        driver.TryParseAddress("D200", out var addr);

        await coordinator.StartAsync(new PlcRecordingOptions
        {
            Name = "AutoCap",
            ConnectionIds = [2],
            MaxOperations = 100,
            CaptureSnapshot = false
        });

        for (var i = 0; i < 100; i++)
        {
            await driver.ReadWordsAsync(addr, 1);
        }

        Assert.False(coordinator.GetStatus().IsRecording);
        // Allow background auto-save to flush
        await Task.Delay(150);
        var list = await store.ListAsync();
        Assert.Single(list);
        Assert.Equal(100, list[0].OperationCount);
    }

    private sealed class StubPlcDriver : IPlcDriver
    {
        private readonly IAddressParser _parser = AddressParsers.For(PlcBrand.Simulator);
        public Exception? NextException { get; set; }
        public PlcBrand Brand => PlcBrand.Simulator;
        public PlcCapabilities Capabilities => PlcCapabilities.For(PlcBrand.Simulator);
        public bool IsConnected => true;
        public bool TryParseAddress(string text, out PlcAddress address) => _parser.TryParse(text, out address);
        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            if (NextException is { } ex)
            {
                NextException = null;
                throw ex;
            }

            return Task.FromResult(new ushort[] { 10, 20 });
        }

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
