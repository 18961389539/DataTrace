using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Operations;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 补传缓存目录在启动时不可用（不可写/被文件占用）的降级实现：
/// 应用仍可启动，写入明确失败并交由应急缓存/内存保护处理，绝不伪装写入成功。
/// </summary>
public sealed class UnavailableSpoolStore : ISpoolStore, IStorageUsageStore
{
    private readonly string _root;
    private readonly string _reason;

    public UnavailableSpoolStore(string root, string reason, long capacityBytes = FileSpoolStore.DefaultMaxBacklogBytes)
    {
        _root = root;
        _reason = string.IsNullOrWhiteSpace(reason) ? "目录不可用" : reason;
        Capacity = new QueueCapacityGuard(
            QueueCapacityKeys.Spool,
            "补传队列（不可用）",
            capacityBytes > 0 ? capacityBytes : FileSpoolStore.DefaultMaxBacklogBytes);
        Capacity.SetBacklogReason($"补传缓存目录不可写：{_reason}");
    }

    public QueueCapacityGuard Capacity { get; }

    public string Error => _reason;

    public Task<string> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        => throw new IOException($"补传缓存目录不可用：{_reason}");

    public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);

    public Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListPageAsync(int skip, int take, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<(string, CollectSaveRequest)>>([]);

    public Task<IReadOnlyList<string>> ListFileNamesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<bool> HasMonthEntriesAsync(string monthKey, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task<bool> HasPendingForStationAsync(int stationId, CancellationToken cancellationToken = default) => Task.FromResult(false);

    public Task DeleteAsync(string fileName, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<CollectSaveRequest?> ReadOneAsync(string fileName, CancellationToken cancellationToken = default)
        => Task.FromResult<CollectSaveRequest?>(null);

    public Task<SpoolBacklog> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SpoolBacklog(0, null));

    public Task<IReadOnlyList<SpoolEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<SpoolEntry>>([]);

    public Task NoteFailureAsync(string fileName, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public SpoolBacklog DescribeSnapshot() => new(0, null);

    public Task<StorageUsageSnapshot> GetUsageAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot());

    public Task<StorageUsageSnapshot> ReconcileUsageAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(Snapshot());

    private StorageUsageSnapshot Snapshot()
        => new(
            StorageFileKind.Spool,
            0,
            0,
            Capacity.Capacity,
            DiskFreeBytes: null,
            Trusted: false,
            Dirty: true,
            Rebuilt: false,
            Reconciled: false,
            DriftBytes: 0,
            FileCount: 0,
            LastReconciledAt: null);
}
