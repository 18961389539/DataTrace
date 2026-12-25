using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 采集积压五类状态统一汇总：仅内存、已落缓存、已入库待修复、待设备确认、需人工核对。
/// 数据来源均为现有持久化/内存事实源，诊断页、报警与启动对账共用同一份口径。
/// </summary>
public sealed class CollectionBacklogService : ICollectionBacklogService
{
    private readonly ISpoolStore _spool;
    private readonly IPendingWriteBackStore _pending;
    private readonly IMemoryHoldSource? _memoryHold;
    private readonly IUnprovenDeviceEventStore? _unprovenEvents;
    private readonly SpoolQueueMaintenanceService? _spoolMaintenance;
    private readonly IEmergencyCacheStore? _emergencyCache;

    public CollectionBacklogService(
        ISpoolStore spool,
        IPendingWriteBackStore pending,
        IMemoryHoldSource? memoryHold = null,
        IUnprovenDeviceEventStore? unprovenEvents = null,
        SpoolQueueMaintenanceService? spoolMaintenance = null,
        IEmergencyCacheStore? emergencyCache = null)
    {
        _spool = spool;
        _pending = pending;
        _memoryHold = memoryHold;
        _unprovenEvents = unprovenEvents;
        _spoolMaintenance = spoolMaintenance;
        _emergencyCache = emergencyCache;
    }

    public async Task<CollectionBacklogOverview> BuildAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<CollectionBacklogItem>();

        if (_memoryHold is not null)
        {
            try
            {
                foreach (var held in _memoryHold.SnapshotHeldPersistence())
                {
                    items.Add(new CollectionBacklogItem(
                        CollectionBacklogState.MemoryOnly,
                        held.StationId,
                        held.StationCode,
                        held.SerialNo,
                        held.PalletCode,
                        held.MonthKey,
                        null,
                        held.HeldSince,
                        held.FailureStage ?? "memory_hold",
                        held.SerialNo,
                        "仅内存保护，尚未持久化；掉电会丢失",
                        "月库与本地 spool 均不可用",
                        DeviceEventId: held.DeviceEventId,
                        EventIdentity: held.EventIdentity));
                }
            }
            catch
            {
                // 内存快照读取失败不阻断其他分类展示。
            }
        }

        try
        {
            foreach (var entry in await _spool.ListEntriesAsync(cancellationToken).ConfigureAwait(false))
            {
                var state = entry.RequiresManualReview
                    ? CollectionBacklogState.ManualReview
                    : entry.PostCommitRepairPending
                        ? CollectionBacklogState.CommittedRepair
                        : CollectionBacklogState.Spooled;
                var stage = entry.FailureStage
                            ?? (state == CollectionBacklogState.CommittedRepair ? "post_commit_index"
                                : state == CollectionBacklogState.ManualReview ? "persistence_unavailable"
                                : entry.Attempts > 0 ? "replay" : "database_write");
                var repair = entry.RepairResult
                             ?? (state == CollectionBacklogState.CommittedRepair
                                 ? (entry.Attempts > 0 ? $"修复失败 {entry.Attempts} 次：{entry.LastError}" : "已入库待修复")
                                 : state == CollectionBacklogState.ManualReview
                                     ? "已落缓存，但需人工核对"
                                     : entry.Attempts > 0 ? $"补传失败 {entry.Attempts} 次：{entry.LastError}" : "等待补传");
                items.Add(new CollectionBacklogItem(
                    state,
                    entry.StationId,
                    entry.StationCode,
                    entry.SerialNo,
                    entry.PalletCode,
                    entry.MonthKey,
                    null,
                    entry.CreatedAt,
                    stage,
                    entry.SerialNo,
                    repair,
                    entry.LastError,
                    entry.FileName,
                    entry.DeviceEventId,
                    entry.EventIdentity));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            foreach (var pending in await _pending.ListUnconfirmedAsync(cancellationToken).ConfigureAwait(false))
            {
                var manual = pending.ManualReviewRequired;
                items.Add(new CollectionBacklogItem(
                    manual ? CollectionBacklogState.ManualReview : CollectionBacklogState.PendingDeviceAck,
                    pending.StationId,
                    pending.StationCode,
                    pending.SerialNo,
                    pending.PalletCode,
                    pending.MonthKey,
                    pending.CollectRecordId,
                    pending.CreatedAt,
                    manual ? "device_ack_manual_review" : "device_ack",
                    pending.SerialNo,
                    manual ? pending.ManualReviewReason ?? "等待现场人工核对" : "等待设备确认回执",
                    manual ? pending.ManualReviewReason : "设备回执未确认",
                    DeviceEventId: pending.DeviceEventId));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (_unprovenEvents is not null)
        {
            try
            {
                foreach (var evt in await _unprovenEvents.ListAsync(includeResolved: false, cancellationToken).ConfigureAwait(false))
                {
                    items.Add(new CollectionBacklogItem(
                        CollectionBacklogState.ManualReview,
                        evt.StationId,
                        evt.StationCode,
                        evt.SerialNo,
                        evt.PalletCode,
                        evt.MonthKey,
                        null,
                        evt.OccurredAt,
                        "dual_storage_power_loss",
                        evt.SerialNo,
                        evt.ReviewRequirement,
                        evt.Reason,
                        DeviceEventId: evt.DeviceEventId));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (_emergencyCache is not null && _emergencyCache.IsConfigured)
        {
            try
            {
                foreach (var entry in await _emergencyCache.ListEntriesAsync(cancellationToken).ConfigureAwait(false))
                {
                    var request = entry.Request;
                    var manual = request.RequiresManualReviewOnPersistence || entry.ReplayManualReviewRequired;
                    var stage = entry.ReplayManualReviewRequired
                        ? "emergency_cache_replay_manual_review"
                        : manual ? "emergency_cache_manual_review" : "emergency_cache";
                    var repair = entry.ReplayManualReviewRequired
                        ? $"已落应急缓存（{entry.Tier}），补传连续失败 {entry.FailureAttempts} 次，已转人工核对：{entry.LastError}"
                        : entry.FailureAttempts > 0
                            ? $"已落应急缓存（{entry.Tier}），补传失败 {entry.FailureAttempts} 次：{entry.LastError}"
                            : manual
                                ? $"已落应急缓存（{entry.Tier}），需人工核对设备事件身份后销账"
                                : $"已落应急缓存（{entry.Tier}），等待补传";
                    var reason = !string.IsNullOrWhiteSpace(entry.LastError)
                        ? entry.LastError
                        : "月库与本地 spool 同时失败，已转存应急缓存";
                    items.Add(new CollectionBacklogItem(
                        manual ? CollectionBacklogState.ManualReview : CollectionBacklogState.Spooled,
                        entry.StationId,
                        request.Record.StationCode,
                        entry.SerialNo,
                        entry.PalletCode,
                        entry.MonthKey,
                        request.Record.Id > 0 ? request.Record.Id : null,
                        request.Record.TriggerTime,
                        stage,
                        entry.SerialNo,
                        repair,
                        reason,
                        entry.Id,
                        entry.DeviceEventId,
                        entry.EventIdentity));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
            }
        }

        if (_spoolMaintenance is not null)
        {
            try
            {
                foreach (var quarantine in _spoolMaintenance.ListQuarantined())
                {
                    items.Add(new CollectionBacklogItem(
                        CollectionBacklogState.ManualReview,
                        quarantine.StationId,
                        quarantine.StationCode ?? "",
                        quarantine.SerialNo,
                        quarantine.PalletCode,
                        quarantine.MonthKey,
                        quarantine.RecordId,
                        quarantine.QuarantinedAtUtc.LocalDateTime,
                        quarantine.FailureStage ?? "spool_quarantine",
                        quarantine.SerialNo,
                        $"已移入隔离区：{quarantine.QuarantinedFileName}（{quarantine.Kind}）",
                        quarantine.Reason,
                        quarantine.FileName,
                        quarantine.DeviceEventId,
                        quarantine.EventIdentity));
                }
            }
            catch
            {
            }
        }

        var summaries = items
            .GroupBy(item => (item.StationId, item.StationCode, item.State))
            .Select(group =>
            {
                var ordered = group.OrderBy(x => x.OccurredAt ?? DateTime.MaxValue).ToList();
                var oldest = ordered[0];
                var latest = ordered[^1];
                return new StationBacklogSummary(
                    group.Key.StationId,
                    group.Key.StationCode,
                    group.Key.State,
                    ordered.Count,
                    oldest.OccurredAt,
                    oldest.OriginalSerial ?? oldest.SerialNo,
                    latest.FailureStage ?? ordered.Select(x => x.FailureStage).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
                    latest.RepairResult);
            })
            .OrderBy(x => x.State)
            .ThenBy(x => x.StationCode, StringComparer.Ordinal)
            .ThenBy(x => x.StationId)
            .ToList();

        return new CollectionBacklogOverview
        {
            GeneratedAt = DateTime.Now,
            Items = items.OrderBy(x => x.State).ThenBy(x => x.OccurredAt ?? DateTime.MaxValue).ToList(),
            Stations = summaries
        };
    }
}
