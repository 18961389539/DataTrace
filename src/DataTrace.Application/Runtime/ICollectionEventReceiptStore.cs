using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;

namespace DataTrace.Application.Runtime;

public sealed record CollectionEventReceiveResult(
    CollectionEventReceipt Receipt,
    bool IsDuplicate);

/// <summary>
/// 持久化事件接收表存储接口：统一管理设备事件从接收、判定、落库、回写到确认的全生命周期状态，
/// 支持跨月按统一事件身份检索，不依赖流水号或月库自增 ID 判定事件身份。
/// </summary>
public interface ICollectionEventReceiptStore
{
    /// <summary>
    /// 原子登记或命中已有事件接收记录（先查跨月历史，再按当前月库唯一索引幂等写入）。
    /// </summary>
    Task<CollectionEventReceiveResult> TryReceiveAsync(
        CollectionEventReceipt receipt,
        CancellationToken cancellationToken = default);

    /// <summary>跨月按统一事件身份检索（绝不按流水号或月库 ID 单独查询）。</summary>
    Task<CollectionEventReceipt?> FindByEventIdentityAsync(
        string eventIdentity,
        CancellationToken cancellationToken = default);

    /// <summary>推进至「判定」状态。</summary>
    Task MarkEvaluatedAsync(
        string monthKey,
        string eventIdentity,
        string palletCode,
        string serialNo,
        short resultCode,
        CancellationToken cancellationToken = default);

    /// <summary>推进至「落库」状态。</summary>
    Task MarkPersistedAsync(
        string monthKey,
        string eventIdentity,
        long? collectRecordId,
        long? palletSessionId,
        string serialNo,
        short resultCode,
        CancellationToken cancellationToken = default);

    /// <summary>推进至「回写」状态并记录确认状态。</summary>
    Task MarkWriteBackAsync(
        string monthKey,
        string eventIdentity,
        CollectionEventConfirmationStatus confirmationStatus,
        string? error = null,
        CancellationToken cancellationToken = default);

    /// <summary>推进至「确认」终态。</summary>
    Task MarkConfirmedAsync(
        string monthKey,
        string eventIdentity,
        DateTime confirmedAtUtc,
        CancellationToken cancellationToken = default);

    /// <summary>列出最近事件接收与处理状态（供诊断页展示）。</summary>
    Task<IReadOnlyList<CollectionEventReceipt>> ListRecentAsync(
        int take = 50,
        CancellationToken cancellationToken = default);

    /// <summary>列出尚未到达确认终态的可恢复事件（供重启后恢复/重试）。</summary>
    Task<IReadOnlyList<CollectionEventReceipt>> ListRecoverableAsync(
        CancellationToken cancellationToken = default);
}
