using DataTrace.Application.Runtime;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>
/// 把模拟器场景里的"数据库写入失败"接到采集持久化路径：
/// 场景开关为真时，持久化直接失败，采集侧必须留下 DatabaseWriteFailed 的结果码。
/// </summary>
internal sealed class FaultInjectingCollectWriter(ICollectWriter inner, SimulatorFaultProfile faults) : ICollectWriter
{
    public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        => faults.FailDatabaseWrite
            ? throw new IOException("模拟数据库写入失败")
            : inner.SaveAsync(request, cancellationToken);

    public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        => inner.RepairPostCommitStateAsync(request, cancellationToken);

    public Task MarkSessionAbnormalAsync(
        string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
        => inner.MarkSessionAbnormalAsync(monthKey, sessionId, endTime, cancellationToken);
}

/// <summary>数据库写入失败场景：模拟器开关与持久化路径联动。</summary>
public class SimulatorDatabaseFailureTests
{
    [Fact]
    public async Task Database_write_failure_is_driven_by_the_simulator_scenario()
    {
        var faults = new SimulatorFaultProfile { FailDatabaseWrite = true };
        var writer = new FaultInjectingCollectWriter(new ThrowingWriter(), faults);

        var error = await Assert.ThrowsAsync<IOException>(() => writer.SaveAsync(null!));

        Assert.Contains("数据库写入失败", error.Message);
    }

    [Fact]
    public async Task Clean_scenario_lets_the_write_through()
    {
        var faults = new SimulatorFaultProfile();
        var writer = new FaultInjectingCollectWriter(new RecordingWriter(), faults);

        await writer.SaveAsync(null!);

        Assert.Equal(1, RecordingWriter.SaveCount);
    }

    private sealed class RecordingWriter : ICollectWriter
    {
        public static int SaveCount { get; private set; }

        public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        {
            SaveCount++;
            return Task.CompletedTask;
        }

        public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkSessionAbnormalAsync(
            string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class ThrowingWriter : ICollectWriter
    {
        public Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("不应走到内层写入");

        public Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MarkSessionAbnormalAsync(
            string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
