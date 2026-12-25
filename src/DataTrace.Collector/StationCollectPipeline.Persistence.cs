using DataTrace.Application.Configuration;
using DataTrace.Application.Alarms;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace DataTrace.Collector;

public sealed partial class StationCollectPipeline : IMemoryHoldSource
{
    public bool HasHeldPersistence(int stationId) => _heldPersistence.ContainsKey(stationId);

    /// <summary>内存保护队列快照：诊断五类积压、独立报警与启动对账共用。</summary>
    public IReadOnlyList<MemoryHoldSnapshot> SnapshotHeldPersistence()
        => _heldPersistence
            .Select(pair => new MemoryHoldSnapshot(
                pair.Key,
                pair.Value.Request.Record.StationCode,
                pair.Value.Request.Record.SerialNo,
                pair.Value.Request.Record.PalletCode,
                pair.Value.Request.MonthKey,
                pair.Value.Request.Record.TriggerTime,
                pair.Value.HeldSince,
                pair.Value.FailureStage,
                pair.Value.Attempts,
                pair.Value.Request.RequiresManualReviewOnPersistence,
                pair.Value.Request.ConfirmationDeviceEventId,
                pair.Value.Request.Record.EventIdentity))
            .OrderBy(item => item.HeldSince)
            .ToList();

    /// <summary>
    /// A trigger read from the poll round is supplied as current device-state evidence. The original
    /// request is retried without any PLC acquisition or acknowledgement, regardless of trigger value.
    /// </summary>
    public async Task RetryHeldPersistenceAsync(int stationId, short observedTriggerValue, CancellationToken cancellationToken)
    {
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        if (!_heldPersistence.TryGetValue(stationId, out var held) || nowUtc < held.NextAttemptAtUtc)
            return;

        held.Attempts++;
        var persisted = await _sessions.PersistHeldRequestAsync(held.Request, cancellationToken).ConfigureAwait(false);
        if (persisted)
        {
            _heldPersistence.TryRemove(stationId, out _);
            _status.UpsertStation(new StationRuntimeStatus
            {
                StationId = held.Request.Record.StationId,
                StationCode = held.Request.Record.StationCode,
                State = StationRuntimeState.Fault,
                LastPalletCode = held.Request.Record.PalletCode,
                LastSerialNo = held.Request.Record.SerialNo,
                LastResultCode = ResultCodes.DatabaseWriteFailed,
                LastJudgement = held.Request.Record.Judgement,
                LastCompleteTime = held.Request.Record.CompleteTime,
                LastDurationMs = held.Request.Record.DurationMs,
                LastError = observedTriggerValue == held.Request.ConfirmationTriggerValue
                    ? "原始采集请求已持久化；设备触发位仍处于触发值。已建立人工核对保护，未写响应码。"
                    : $"原始采集请求已持久化；当前触发位为 {observedTriggerValue}，与原触发值不一致。已建立人工核对保护，未写响应码。",
                LastMonthKey = held.Request.MonthKey,
                LastRecordId = held.Request.Record.Id,
                LastWriteBackOk = false
            });
            _logger.LogCritical("工站 {Station} 原始请求已持久化；当前 trigger={Trigger}；未向 PLC 写回，等待人工核对", stationId, observedTriggerValue);
            return;
        }

        var seconds = Math.Min(60, 2 << Math.Min(held.Attempts - 1, 5));
        held.NextAttemptAtUtc = _clock.GetUtcNow().UtcDateTime.AddSeconds(seconds);
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == stationId);
        if (previous is not null)
        {
            previous.State = StationRuntimeState.Fault;
            previous.LastError = $"月库与 spool 仍不可写；原流水 {held.Request.Record.SerialNo} 保存在内存保护队列，当前触发位读值 {observedTriggerValue}；{seconds} 秒后只重试持久化。";
            _status.UpsertStation(previous);
        }
    }

    private sealed class HeldPersistence(CollectSaveRequest request, DateTime heldSince)
    {
        public CollectSaveRequest Request { get; } = request;
        public int Attempts { get; set; }
        public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow.AddSeconds(2);
        public DateTime HeldSince { get; } = heldSince;
        public string FailureStage => "dual_storage_unavailable";
    }

    /// <summary>
    /// 触发命中且留证尚未进入人工核对时，将它持久转为人工阻塞。
    /// 当前 PLC 协议缺少稳定事件号，软件不能证明触发位仍属于原件；这里绝不写旧结果或销账。
    /// </summary>
    public async Task<bool> RetryPendingConfirmationAsync(
        Station station,
        PlcConnection connection,
        AppConfigurationSnapshot config,
        PlcRequestQueue queue,
        PendingWriteBack pending,
        CancellationToken cancellationToken)
    {
        await using var operationScope = _scopeFactory.CreateAsyncScope();
        var barrier = operationScope.ServiceProvider.GetRequiredService<IDataMaintenanceBarrier>();
        await using var maintenanceLease = await barrier.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            [CollectionLogScope.Station] = station.Code,
            [CollectionLogScope.Trigger] = pending.SerialNo
        });

        // 数据库状态（在制索引/旧会话）不能单独证明设备与托盘身份：同一托盘码可能已被新托盘接管，
        // 或设备已更换。旧结果绝不能确认到新托盘 / 新设备上。
        var activeSessions = operationScope.ServiceProvider.GetService<IActiveSessionStore>();
        var query = operationScope.ServiceProvider.GetService<ICollectQuery>();
        string? identityBlockReason = null;
        if (activeSessions is not null)
        {
            var active = await activeSessions.FindByPalletAsync(pending.PalletCode, cancellationToken).ConfigureAwait(false);
            if (active is not null && !string.Equals(active.SerialNo, pending.SerialNo, StringComparison.Ordinal))
            {
                identityBlockReason = "托盘已进入新会话（新托盘码被复用），旧结果不得确认到新托盘";
            }
        }
        if (identityBlockReason is null && query is not null && pending.PalletSessionId > 0)
        {
            var session = await query.GetSessionAsync(pending.MonthKey, pending.PalletSessionId, cancellationToken).ConfigureAwait(false);
            if (session is null || session.Status == SessionStatus.Closed || session.EndTime is not null)
            {
                identityBlockReason = "原会话已关闭或不存在，旧结果不得确认到当前托盘/设备";
            }
            else if (!string.IsNullOrWhiteSpace(session.DeviceTargetFingerprint)
                     && !string.Equals(session.DeviceTargetFingerprint, DeviceTargetFingerprint.Of(connection, station), StringComparison.Ordinal))
            {
                identityBlockReason = "设备目标指纹已变化（设备更换或触发目标变更），旧结果不得确认到新设备";
            }
            else if (!string.IsNullOrWhiteSpace(session.EventIdentity)
                     && !string.IsNullOrWhiteSpace(pending.EventIdAddress)
                     && DeviceEventProtocol.Enabled(station)
                     && pending.DeviceEventId is { } pendingEventId
                     && (!CollectEventIdentity.TryParse(session.EventIdentity, out var parsed)
                         || parsed is null
                         || parsed.EventNumber != pendingEventId))
            {
                identityBlockReason = "会话事件身份与原留证事件号不一致，旧结果不得确认";
            }
        }

        if (identityBlockReason is not null)
        {
            if (!pending.ManualReviewRequired)
            {
                await _pending.RequireManualReviewAsync(pending.MonthKey, pending.Id, identityBlockReason, CancellationToken.None)
                    .ConfigureAwait(false);
                pending.ManualReviewRequired = true;
                pending.ManualReviewReason = identityBlockReason;
                _logger.LogWarning("工站 {Station} 留证 {Serial} 阻塞：{Reason}", station.Code, pending.SerialNo, identityBlockReason);
            }
            SetStatus(station, StationRuntimeState.Fault, pending.PalletCode, pending.SerialNo, pending.ResultCode,
                Judgement.None, identityBlockReason, null, monthKey: pending.MonthKey,
                recordId: pending.CollectRecordId, writeBackOk: false);
            return false;
        }

        if (!pending.ManualReviewRequired && pending.DeviceEventId is not null)
        {
            var targetChanged = pending.PlcConnectionId != connection.Id
                || pending.ConnectionFingerprint != ConfirmationTargetFingerprint.Of(connection)
                || pending.TriggerAddress != station.TriggerAddress || pending.TriggerValue != station.TriggerValue
                || pending.EventIdAddress != station.EventIdAddress
                || pending.ConfirmationRequestAddress != station.ConfirmationRequestAddress
                || pending.ConfirmationAckAddress != station.ConfirmationAckAddress
                || DeviceEventProtocol.ConfigurationError(station, connection.Brand) is not null
                || !DeviceEventProtocol.Enabled(station);
            if (targetChanged)
            {
                const string reason = "原 PLC 目标（连接指纹/站点/事件或确认地址）已变化，禁止把旧事件结果写到新目标，保持人工核对";
                await _pending.RequireManualReviewAsync(pending.MonthKey, pending.Id, reason, CancellationToken.None)
                    .ConfigureAwait(false);
                pending.ManualReviewRequired = true;
                pending.ManualReviewReason = reason;
                _logger.LogWarning("工站 {Station} 留证 {Serial} 阻塞：{Reason}", station.Code, pending.SerialNo, reason);
                SetStatus(station, StationRuntimeState.Fault, pending.PalletCode, pending.SerialNo, pending.ResultCode,
                    Judgement.None, reason, null, monthKey: pending.MonthKey,
                    recordId: pending.CollectRecordId, writeBackOk: false);
                return false;
            }

            var eventId = pending.DeviceEventId.Value;
            var result = await WriteResultAsync(station, connection, queue, pending.ResultCode, eventId, CancellationToken.None, pending.Id.ToString()).ConfigureAwait(false);
            if (result.Ok)
            {
                await _pending.DeleteAsync(pending.MonthKey, pending.Id, cancellationToken).ConfigureAwait(false);
                SetStatus(station, StationRuntimeState.Idle, pending.PalletCode, pending.SerialNo,
                    pending.ResultCode, Judgement.None, null, null, monthKey: pending.MonthKey,
                    recordId: pending.CollectRecordId, writeBackOk: true);
                return true;
            }
            var attempts = pending.Attempts + 1;
            await _pending.RecordFailedAttemptAsync(pending.MonthKey, pending.Id, attempts,
                DateTime.Now.AddSeconds(Math.Min(60, 2 << Math.Min(attempts, 5))), cancellationToken).ConfigureAwait(false);
            var statusError = "条件确认回执尚未核对，保留原事件留证；" + result.Error;
            if (result.DeviceResultUnknown || result.Rejected || result.DeviceStateConflict
                || result.ConfirmationKind is DeviceConfirmationOutcomeKind.EventChanged)
            {
                var reason = BuildManualReviewReason(result, eventId);
                await _pending.RequireManualReviewAsync(pending.MonthKey, pending.Id, reason, CancellationToken.None)
                    .ConfigureAwait(false);
                pending.ManualReviewRequired = true;
                pending.ManualReviewReason = reason;
                statusError = reason;
            }
            SetStatus(station, StationRuntimeState.Fault, pending.PalletCode, pending.SerialNo,
                pending.ResultCode, Judgement.None, statusError,
                null, monthKey: pending.MonthKey, recordId: pending.CollectRecordId, writeBackOk: false);
            return false;
        }

        // 当前驱动契约没有稳定、递增的设备事件号。会话是否 Open、托盘码是否相同、回写寄存器读回，
        // 都不能证明触发位仍对应这次采集（同托盘复用也无法区分）。因此所有未确认留证都进入
        // 持久人工核对状态，绝不把旧结果码写给未知的新件。
        if (!pending.ManualReviewRequired)
        {
            const string reason = "设备协议未提供可校验的稳定事件身份；请现场核对托盘/事件并处理触发位后人工解除";
            await _pending.RequireManualReviewAsync(pending.MonthKey, pending.Id, reason, CancellationToken.None)
                .ConfigureAwait(false);
            pending.ManualReviewRequired = true;
            pending.ManualReviewReason = reason;
            _logger.LogWarning(
                "工站 {Station} 留证 {Serial} 持久阻塞：设备事件身份不可验证，等待人工核对",
                station.Code, pending.SerialNo);
        }
        SetStatus(station, StationRuntimeState.Fault, pending.PalletCode, pending.SerialNo, pending.ResultCode,
            Judgement.None, pending.ManualReviewReason ?? "待人工核对设备事件身份", null,
            monthKey: pending.MonthKey, recordId: pending.CollectRecordId, writeBackOk: false);
        return false;
    }

    private static string DescribeSessionState(PalletSession? session)
        => session is null
            ? "不存在"
            : session.Status == SessionStatus.Closed
                ? $"已关闭（{session.EndTime:HH:mm:ss}）"
                : session.EndTime is not null
                    ? $"已结束（{session.EndTime:HH:mm:ss}）"
                    : session.Status.ToString();
}
