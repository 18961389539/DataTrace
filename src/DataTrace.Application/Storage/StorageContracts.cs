namespace DataTrace.Application.Storage;

/// <summary>单个文件与存储根目录的容量上限（字节）。配置节 Storage。</summary>
public sealed class StorageCapacityOptions
{
    public const string SectionName = "Storage";

    public long MaxCurveFileBytes { get; set; } = 32L * 1024 * 1024;
    public long MaxCurveTotalBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    public long MaxArchiveFileBytes { get; set; } = 64L * 1024 * 1024;
    public long MaxArchiveTotalBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    public long MaxSpoolFileBytes { get; set; } = 256L * 1024 * 1024;
    public long MaxSpoolTotalBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>真实磁盘剩余空间保护：发布/预留后磁盘至少还要保留这么多字节。</summary>
    public long MinFreeDiskBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// 独立故障缓存（spool）根目录：为空时使用数据根下 spool；相对路径按数据根解析，
    /// 绝对路径可放到另一块物理盘，避免与月库同盘满/故障时一起失效。纳入备份与容量检测。
    /// </summary>
    public string? SpoolPath { get; set; }

    /// <summary>
    /// 独立物理磁盘应急缓存目录：月库与本地 spool 同时失败时，原始采集请求先落这里再考虑内存保护。
    /// 为空表示未启用本地应急缓存；绝对/UNC 路径按原样使用，相对路径按数据根解析。
    /// </summary>
    public string? EmergencyCachePath { get; set; }

    /// <summary>
    /// 备用网络存储目录（UNC/网络共享）：本地应急缓存不可写、写满或掉线时按顺序回退到这里。
    /// 为空表示未配置备用网络存储。
    /// </summary>
    public string? EmergencyNetworkPath { get; set; }

    /// <summary>每层应急缓存日志容量上限（字节），默认 16MB。</summary>
    public long EmergencyCacheMaxBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>
    /// 每层应急缓存启动时预分配的空间（字节），默认与容量上限一致。
    /// 预分配完成后即使数据盘被写满，应急日志仍可写入已分配的磁盘块，不依赖事后扩容。
    /// </summary>
    public long EmergencyPreallocateBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>是否配置了任意一层应急缓存（独立磁盘或备用网络存储）。</summary>
    public bool HasEmergencyCache
        => !string.IsNullOrWhiteSpace(EmergencyCachePath) || !string.IsNullOrWhiteSpace(EmergencyNetworkPath);

    public StorageCapacityOptions Normalize()
    {
        var defaults = new StorageCapacityOptions();
        var emergencyMax = EmergencyCacheMaxBytes > 0 ? EmergencyCacheMaxBytes : defaults.EmergencyCacheMaxBytes;
        var emergencyPreallocate = EmergencyPreallocateBytes > 0
            ? Math.Min(EmergencyPreallocateBytes, emergencyMax)
            : emergencyMax;
        return new StorageCapacityOptions
        {
            MaxCurveFileBytes = MaxCurveFileBytes > 0 ? MaxCurveFileBytes : defaults.MaxCurveFileBytes,
            MaxCurveTotalBytes = MaxCurveTotalBytes > 0 ? MaxCurveTotalBytes : defaults.MaxCurveTotalBytes,
            MaxArchiveFileBytes = MaxArchiveFileBytes > 0 ? MaxArchiveFileBytes : defaults.MaxArchiveFileBytes,
            MaxArchiveTotalBytes = MaxArchiveTotalBytes > 0 ? MaxArchiveTotalBytes : defaults.MaxArchiveTotalBytes,
            MaxSpoolFileBytes = MaxSpoolFileBytes > 0 ? MaxSpoolFileBytes : defaults.MaxSpoolFileBytes,
            MaxSpoolTotalBytes = MaxSpoolTotalBytes > 0 ? MaxSpoolTotalBytes : defaults.MaxSpoolTotalBytes,
            MinFreeDiskBytes = MinFreeDiskBytes >= 0 ? MinFreeDiskBytes : defaults.MinFreeDiskBytes,
            SpoolPath = string.IsNullOrWhiteSpace(SpoolPath) ? null : SpoolPath.Trim(),
            EmergencyCachePath = string.IsNullOrWhiteSpace(EmergencyCachePath) ? null : EmergencyCachePath.Trim(),
            EmergencyNetworkPath = string.IsNullOrWhiteSpace(EmergencyNetworkPath) ? null : EmergencyNetworkPath.Trim(),
            EmergencyCacheMaxBytes = emergencyMax,
            EmergencyPreallocateBytes = emergencyPreallocate
        };
    }
}

public enum StorageFileKind
{
    Curve,
    Archive,
    Spool
}

/// <summary>文件与数据库记录之间的一致性状态，随写入、提交、扫描与修复更新。</summary>
public enum StorageConsistencyState
{
    /// <summary>文件已落盘、数据库记录尚未提交。</summary>
    Pending,
    /// <summary>文件已落盘且被数据库记录引用。</summary>
    Committed,
    /// <summary>磁盘上存在但没有数据库记录引用。</summary>
    Orphaned,
    /// <summary>数据库记录或清单引用的文件在磁盘上不存在。</summary>
    Missing,
    /// <summary>文件内容与清单哈希或数据库校验值不一致。</summary>
    Corrupted,
    /// <summary>已被人工移入隔离目录。</summary>
    Quarantined
}

public sealed record StorageFileManifestEntry(
    string RelativePath,
    StorageFileKind Kind,
    string BusinessKey,
    DateTime Timestamp,
    long SizeBytes,
    uint Crc32,
    string Sha256,
    StorageConsistencyState State,
    DateTime UpdatedAt,
    string? SourceFormat = null,
    string? SourceEncoding = null,
    string? OriginalFileName = null,
    string? EventIdentity = null);

public sealed record StorageFileIssue(
    StorageFileKind Kind,
    string RelativePath,
    string? BusinessKey,
    string Reason,
    string? ExpectedSha256 = null,
    string? ActualSha256 = null,
    long? ExpectedSize = null,
    long? ActualSize = null);

public sealed record StorageRootUsage(
    StorageFileKind Kind,
    int FileCount,
    long TotalBytes,
    long LimitBytes);

/// <summary>存储根目录容量账本快照：已提交、已预留、真实磁盘剩余与可信状态。</summary>
public sealed record StorageUsageSnapshot(
    StorageFileKind Kind,
    long CommittedBytes,
    long ReservedBytes,
    long TotalLimitBytes,
    long? DiskFreeBytes,
    bool Trusted,
    bool Dirty,
    bool Rebuilt,
    bool Reconciled,
    long DriftBytes,
    int FileCount,
    DateTime? LastReconciledAt)
{
    public long UsedBytes => CommittedBytes + ReservedBytes;
}

/// <summary>容量账本查询与核对服务：启动加载可信清单，缺损/异常退出时从磁盘重建，定期核对人工增删。</summary>
public interface IStorageUsageMonitor
{
    Task<StorageUsageSnapshot> GetUsageAsync(StorageFileKind kind, CancellationToken cancellationToken = default);
    Task<StorageUsageSnapshot> ReconcileAsync(StorageFileKind kind, CancellationToken cancellationToken = default);
}

public sealed class StorageScanReport
{
    public DateTime ScannedAt { get; init; } = DateTime.Now;
    public IReadOnlyList<StorageFileIssue> OrphanFiles { get; init; } = [];
    public IReadOnlyList<StorageFileIssue> MissingFiles { get; init; } = [];
    public IReadOnlyList<StorageFileIssue> CorruptedFiles { get; init; } = [];
    public IReadOnlyList<StorageFileIssue> TemporaryFiles { get; init; } = [];
    public IReadOnlyList<string> DatabaseIssues { get; init; } = [];
    public IReadOnlyList<StorageRootUsage> Roots { get; init; } = [];
    public bool IsClean => OrphanFiles.Count == 0 && MissingFiles.Count == 0
        && CorruptedFiles.Count == 0 && TemporaryFiles.Count == 0 && DatabaseIssues.Count == 0;
}

public enum StorageRepairAction
{
    /// <summary>把孤儿文件移入隔离目录，保留证据。</summary>
    QuarantineOrphan,
    /// <summary>确认无用后永久删除孤儿文件。</summary>
    DeleteOrphan,
    /// <summary>把损坏文件移入隔离目录。</summary>
    QuarantineCorrupted,
    /// <summary>按磁盘内容重算并刷新清单哈希。</summary>
    RehashManifest,
    /// <summary>清理中断写入留下的临时文件。</summary>
    PurgeTemporaryFiles
}

public sealed class StorageRepairRequest
{
    public required StorageRepairAction Action { get; init; }
    /// <summary>仅处理指定相对路径；为空表示处理扫描到的全部对象。</summary>
    public IReadOnlyList<string>? RelativePaths { get; init; }
    /// <summary>只报告将做什么，不实际改动文件。</summary>
    public bool DryRun { get; init; }
}

public sealed record StorageRepairItem(
    StorageFileKind Kind,
    string RelativePath,
    StorageRepairAction Action,
    bool Success,
    bool DryRun,
    string Message);

public sealed class StorageRepairResult
{
    public IReadOnlyList<StorageRepairItem> Items { get; init; } = [];
    public int Succeeded => Items.Count(item => item.Success);
    public int Failed => Items.Count(item => !item.Success);
    /// <summary>自动删除前生成的待删清单文件路径（非干跑且有候选时）。</summary>
    public string? CleanupManifestPath { get; init; }
    /// <summary>因补传队列或质量事件证据仍引用而被保护、未删除的文件。</summary>
    public IReadOnlyList<string> ProtectedPaths { get; init; } = [];
}

public interface IStorageMaintenanceService
{
    Task<StorageScanReport> ScanAsync(CancellationToken cancellationToken = default);
    Task<StorageRepairResult> RepairAsync(StorageRepairRequest request, CancellationToken cancellationToken = default);

    /// <summary>只读一致性检查：不创建目录、不修改清单，只报告缺失/孤儿/校验失败/未完成临时文件。</summary>
    Task<StorageScanReport> ScanReadOnlyAsync(CancellationToken cancellationToken = default) => ScanAsync(cancellationToken);

    Task<StorageScanReport> InspectAsync(CancellationToken cancellationToken = default) => ScanReadOnlyAsync(cancellationToken);
}

/// <summary>跟踪文件与数据库记录的一致性状态（文件写入口记 Pending，数据库提交后记 Committed）。</summary>
public interface IStorageConsistencyTracker
{
    Task MarkCommittedAsync(
        IEnumerable<string> curveRelativePaths,
        IEnumerable<string> archiveRelativePaths,
        CancellationToken cancellationToken = default);

    Task<StorageConsistencyState?> GetStateAsync(
        StorageFileKind kind,
        string relativePath,
        CancellationToken cancellationToken = default);
}

/// <summary>给界面、导出与审计用的业务化文件描述，不暴露物理/相对存储路径。</summary>
public static class StorageDisplay
{
    public static string ArchiveLabel(string? serialNo, DateTime triggerTime)
        => $"原始数据归档 · {triggerTime:yyyy-MM-dd HH:mm:ss}";

    public static string CurveLabel(string? curveCode, int positionIndex)
        => string.IsNullOrWhiteSpace(curveCode)
            ? $"曲线数据 · 位置 {positionIndex}"
            : $"曲线数据 {curveCode} · 位置 {positionIndex}";

    public static string SpoolLabel(string? serialNo, string? stationCode, DateTime createdAt)
        => $"补传缓存 · {stationCode ?? "未知工站"} · {createdAt:yyyy-MM-dd HH:mm:ss}";
}
