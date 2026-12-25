namespace DataTrace.Application.Runtime;

/// <summary>采集积压/待处理的五类状态，诊断与启动对账共用同一套口径。</summary>
public enum CollectionBacklogState
{
    /// <summary>月库与缓存均失败，原始请求只在内存保护队列（跨掉电不保留）。</summary>
    MemoryOnly = 0,

    /// <summary>已落本地缓存，尚未入库。</summary>
    Spooled = 1,

    /// <summary>月库已提交，仅提交后索引/状态修复未完成。</summary>
    CommittedRepair = 2,

    /// <summary>已入库，等待设备响应码确认。</summary>
    PendingDeviceAck = 3,

    /// <summary>需人工核对：人工留证、破损缓存隔离、无法证明的设备事件等。</summary>
    ManualReview = 4
}

/// <summary>一条积压/待处理项：按工站、最老时长、失败阶段、原流水与修复结果可追溯。</summary>
public sealed record CollectionBacklogItem(
    CollectionBacklogState State,
    int? StationId,
    string StationCode,
    string? SerialNo,
    string? PalletCode,
    string? MonthKey,
    long? RecordId,
    DateTime? OccurredAt,
    string? FailureStage,
    string? OriginalSerial,
    string? RepairResult,
    string? Reason,
    string? SpoolFile = null,
    long? DeviceEventId = null,
    string? EventIdentity = null);

/// <summary>按工站与状态聚合的积压摘要：最老积压、失败阶段、原流水与最近修复结果。</summary>
public sealed record StationBacklogSummary(
    int? StationId,
    string StationCode,
    CollectionBacklogState State,
    int Count,
    DateTime? OldestAt,
    string? OldestSerial,
    string? FailureStage,
    string? LastRepairResult);

public sealed class CollectionBacklogOverview
{
    public DateTime GeneratedAt { get; init; } = DateTime.Now;
    public IReadOnlyList<CollectionBacklogItem> Items { get; init; } = [];
    public IReadOnlyList<StationBacklogSummary> Stations { get; init; } = [];

    public int CountOf(CollectionBacklogState state) => Items.Count(item => item.State == state);

    public bool HasMemoryHold => Items.Any(item => item.State == CollectionBacklogState.MemoryOnly);

    public DateTime? OldestOf(CollectionBacklogState state)
        => Items.Where(item => item.State == state && item.OccurredAt is not null)
            .Select(item => item.OccurredAt)
            .Min();
}

/// <summary>五类积压与按工站摘要的统一查询入口。</summary>
public interface ICollectionBacklogService
{
    Task<CollectionBacklogOverview> BuildAsync(CancellationToken cancellationToken = default);
}

/// <summary>补传吞吐限制：限制单轮条数与条间节拍，并在实时采集活跃时让路。</summary>
public sealed class SpoolReplayOptions
{
    public const string SectionName = "Spool:Replay";

    /// <summary>单轮最多补传条数；0 表示不限（仍受批次与让路约束）。</summary>
    public int MaxEntriesPerRun { get; set; } = 200;

    /// <summary>批次大小（1–256）。</summary>
    public int BatchSize { get; set; } = 16;

    /// <summary>两条之间的最小间隔毫秒，避免补传抢占数据库/磁盘与采集；0 表示不额外等待。</summary>
    public int DelayBetweenEntriesMs { get; set; } = 0;

    /// <summary>检测到实时采集进行中时让路：延迟后结束本轮，下一轮再继续。</summary>
    public bool YieldToRealtime { get; set; } = true;

    /// <summary>应急缓存单条补传连续数据错误达到此次数后转人工核对（默认 5 次）。</summary>
    public int EmergencyMaxFailureCount { get; set; } = 5;

    /// <summary>应急缓存单条数据错误退避基数秒数（默认 5 秒，指数退避）。</summary>
    public int EmergencyBaseBackoffSeconds { get; set; } = 5;

    /// <summary>应急缓存退避上限秒数（默认 300 秒）。</summary>
    public int EmergencyMaxBackoffSeconds { get; set; } = 300;

    /// <summary>数据库整体不可用时暂停应急补传的基数秒数（默认 15 秒）。</summary>
    public int EmergencyStoreOutageBackoffSeconds { get; set; } = 15;

    public SpoolReplayOptions Normalize() => new()
    {
        MaxEntriesPerRun = MaxEntriesPerRun >= 0 ? MaxEntriesPerRun : 200,
        BatchSize = BatchSize is >= 1 and <= 256 ? BatchSize : 16,
        DelayBetweenEntriesMs = DelayBetweenEntriesMs is >= 0 and <= 5000 ? DelayBetweenEntriesMs : 0,
        YieldToRealtime = YieldToRealtime,
        EmergencyMaxFailureCount = EmergencyMaxFailureCount > 0 ? EmergencyMaxFailureCount : 5,
        EmergencyBaseBackoffSeconds = EmergencyBaseBackoffSeconds is >= 0 and <= 3600 ? EmergencyBaseBackoffSeconds : 5,
        EmergencyMaxBackoffSeconds = EmergencyMaxBackoffSeconds is >= 0 and <= 86400 ? EmergencyMaxBackoffSeconds : 300,
        EmergencyStoreOutageBackoffSeconds = EmergencyStoreOutageBackoffSeconds is >= 0 and <= 3600 ? EmergencyStoreOutageBackoffSeconds : 15
    };
}

/// <summary>内存保护队列快照（由采集流水线提供，跨进程重启即丢失）。</summary>
public sealed record MemoryHoldSnapshot(
    int StationId,
    string StationCode,
    string SerialNo,
    string PalletCode,
    string MonthKey,
    DateTime TriggerTime,
    DateTime HeldSince,
    string? FailureStage,
    int Attempts,
    bool RequiresManualReview,
    long? DeviceEventId = null,
    string? EventIdentity = null);

/// <summary>内存保护队列的可观测来源：诊断、独立报警与启动对账读取同一份快照。</summary>
public interface IMemoryHoldSource
{
    IReadOnlyList<MemoryHoldSnapshot> SnapshotHeldPersistence();
}

/// <summary>
/// 双持久化失效（月库与 spool 均失败）时无法落盘原件的设备事件留痕。
/// 不承诺恢复未落盘原值，只记录“存在无法证明的设备事件”，重启后强制人工核对、禁止静默放行。
/// </summary>
public sealed record UnprovenDeviceEvent(
    string Id,
    int StationId,
    string StationCode,
    string SerialNo,
    string PalletCode,
    string MonthKey,
    long? DeviceEventId,
    bool PlcRetainsUnconfirmedEvent,
    string Reason,
    DateTime OccurredAt,
    DateTime RecordedAt,
    DateTime? ResolvedAt = null,
    string? ResolvedBy = null,
    string? ResolutionReason = null,
    string? DeviceStateEvidence = null,
    string? EventIdentity = null,
    string? DeviceTargetFingerprint = null,
    long? ConfigurationRevisionId = null,
    string? SnapshotSha256 = null,
    string? EmergencyFileId = null,
    string? EmergencyTier = null,
    string? SnapshotJson = null)
{
    public bool Resolved => ResolvedAt is not null;

    public bool RequiresManualReview => !Resolved;

    /// <summary>依据 PLC 能否保留未确认事件，给出重启后的人工核对要求。</summary>
    public string ReviewRequirement => PlcRetainsUnconfirmedEvent
        ? "PLC 可保留未确认事件：需按设备事件号人工核对现场状态后再放行"
        : "PLC 无法保留未确认事件：无法证明原设备事件，必须现场人工核对，禁止静默放行";
}

/// <summary>无法证明设备事件的持久化留痕：独立于月库与故障缓存，供重启对账读取与人工销账。</summary>
public interface IUnprovenDeviceEventStore
{
    Task<UnprovenDeviceEvent> RecordAsync(UnprovenDeviceEvent item, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<UnprovenDeviceEvent>> ListAsync(bool includeResolved = false, CancellationToken cancellationToken = default);
    Task<bool> ResolveAsync(string id, string operatorName, string reason, string deviceStateEvidence, DateTime resolvedAt, CancellationToken cancellationToken = default);
}
