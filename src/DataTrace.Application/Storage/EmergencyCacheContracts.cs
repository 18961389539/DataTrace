using DataTrace.Application.Runtime;

namespace DataTrace.Application.Storage;

/// <summary>
/// 应急缓存的一层物理落点：独立物理磁盘优先，不可用时按顺序回退到备用网络存储。
/// 日志文件启动时预分配固定空间，写入只需覆盖已分配块并逐条校验哈希。
/// </summary>
public sealed record EmergencyCacheTier(
    string Name,
    string Directory,
    long CapacityBytes,
    long PreallocateBytes,
    bool IsNetwork);

/// <summary>单层应急缓存运行状态：容量、预分配、已用、条数与健康标记。</summary>
public sealed record EmergencyCacheTierStatus(
    string Name,
    string Directory,
    bool IsNetwork,
    long CapacityBytes,
    long PreallocatedBytes,
    long UsedBytes,
    int EntryCount,
    bool Healthy,
    string? LastError);

/// <summary>应急缓存整体状态：诊断、报警与人工核对清单读取同一份快照。</summary>
public sealed record EmergencyCacheSnapshot(
    bool Configured,
    bool AnyHealthy,
    int EntryCount,
    long UsedBytes,
    long CapacityBytes,
    IReadOnlyList<EmergencyCacheTierStatus> Tiers,
    DateTime SampledAt)
{
    public static EmergencyCacheSnapshot Disabled { get; } = new(false, false, 0, 0, 0, [], DateTime.Now);
}

/// <summary>应急缓存条目的补传失败状态（旁车持久化）：失败次数、原因、下次重试时间与人工核对标记。</summary>
public sealed record EmergencyCacheFailureState(
    int Attempts,
    string? LastError,
    DateTimeOffset? LastAttemptAtUtc,
    DateTimeOffset? NextAttemptAtUtc,
    bool RequiresManualReview = false);

/// <summary>应急缓存中的一条原始采集快照（带设备事件号、事件身份、内容哈希与补传失败状态）。</summary>
public sealed record EmergencyCacheEntry(
    string Id,
    string Tier,
    DateTime SavedAtUtc,
    long PayloadBytes,
    string Sha256,
    string SerialNo,
    string? PalletCode,
    string? MonthKey,
    int? StationId,
    long? DeviceEventId,
    string? EventIdentity,
    CollectSaveRequest Request,
    int FailureAttempts = 0,
    string? LastError = null,
    DateTimeOffset? LastAttemptAtUtc = null,
    DateTimeOffset? NextAttemptAtUtc = null,
    bool ReplayManualReviewRequired = false);

/// <summary>应急缓存落盘成功的回执：层名与内容哈希可追溯。</summary>
public sealed record EmergencyCacheSaveResult(
    string Id,
    string Tier,
    DateTime SavedAtUtc,
    long PayloadBytes,
    string Sha256);

/// <summary>应急缓存配置/预分配/日志写入全部不可用。</summary>
public sealed class EmergencyCacheUnavailableException : IOException
{
    public EmergencyCacheUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 月库与本地 spool 同时失败后的最后一道持久化防线：预分配日志、独立物理盘/备用网络多级回退。
/// 只有成功写入并回读校验后才返回；任何失败都必须抛异常，由采集链路转入内存保护并禁止确认 PLC。
/// </summary>
public interface IEmergencyCacheStore
{
    bool IsConfigured { get; }

    Task<EmergencyCacheSaveResult> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EmergencyCacheEntry>> ListEntriesAsync(CancellationToken cancellationToken = default);

    Task<CollectSaveRequest?> ReadOneAsync(string id, CancellationToken cancellationToken = default);

    Task DeleteAsync(string id, CancellationToken cancellationToken = default);

    Task<EmergencyCacheSnapshot> DescribeAsync(CancellationToken cancellationToken = default);

    EmergencyCacheSnapshot Describe();

    Task<EmergencyCacheFailureState> NoteFailureAsync(
        string id,
        string error,
        DateTimeOffset? nextAttemptAtUtc = null,
        bool requireManualReview = false,
        DateTimeOffset? attemptedAtUtc = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(new EmergencyCacheFailureState(
            1,
            error,
            attemptedAtUtc ?? DateTimeOffset.UtcNow,
            nextAttemptAtUtc,
            requireManualReview));

    Task ClearFailureAsync(string id, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
