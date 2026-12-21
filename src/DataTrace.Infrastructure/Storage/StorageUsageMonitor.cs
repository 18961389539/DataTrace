using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>统一查询/核对曲线、原始归档与故障缓存三个存储根目录的容量账本。</summary>
public sealed class StorageUsageMonitor : IStorageUsageMonitor
{
    private readonly ICurveFileStore _curves;
    private readonly ICollectArchiveStore _archives;
    private readonly ISpoolStore _spool;

    public StorageUsageMonitor(ICurveFileStore curves, ICollectArchiveStore archives, ISpoolStore spool)
    {
        _curves = curves;
        _archives = archives;
        _spool = spool;
    }

    public Task<StorageUsageSnapshot> GetUsageAsync(StorageFileKind kind, CancellationToken cancellationToken = default)
        => Resolve(kind).GetUsageAsync(cancellationToken);

    public Task<StorageUsageSnapshot> ReconcileAsync(StorageFileKind kind, CancellationToken cancellationToken = default)
        => Resolve(kind).ReconcileUsageAsync(cancellationToken);

    private IStorageUsageStore Resolve(StorageFileKind kind) => kind switch
    {
        StorageFileKind.Curve when _curves is IStorageUsageStore store => store,
        StorageFileKind.Archive when _archives is IStorageUsageStore store => store,
        StorageFileKind.Spool when _spool is IStorageUsageStore store => store,
        _ => throw new NotSupportedException($"存储类型 {kind} 未启用容量账本核对")
    };
}
