using DataTrace.Application.Runtime;

namespace DataTrace.Web.Services;

/// <summary>
/// 单实例锁持有位：Program 在锁到手后注入，停机阶段 8（释放单实例锁）由参与方释放。
/// 兜底：<c>using var instanceGuard</c> 在进程退出时再释放一次，幂等无害。
/// </summary>
public sealed class InstanceLockHolder
{
    private SingleInstanceGuard? _guard;

    public void Attach(SingleInstanceGuard guard) => _guard = guard;

    public void Release() => Interlocked.Exchange(ref _guard, null)?.Dispose();
}

/// <summary>
/// 停机阶段 8（释放单实例锁）：数据目录解锁，允许下一个实例启动。
/// 无等待语义：无论停机预算是否耗尽都必达（锁不释，重启就是"已有实例在用"的假警报）。
/// </summary>
public sealed class InstanceLockReleaseParticipant : IShutdownParticipant
{
    private readonly InstanceLockHolder _holder;

    public InstanceLockReleaseParticipant(InstanceLockHolder holder)
    {
        _holder = holder;
    }

    public string Name => "单实例锁";

    public IReadOnlySet<ShutdownPhase> Phases { get; } = new HashSet<ShutdownPhase>
    {
        ShutdownPhase.ReleaseInstanceLock
    };

    public Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
    {
        _holder.Release();
        return Task.CompletedTask;
    }
}
