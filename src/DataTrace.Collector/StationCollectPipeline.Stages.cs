using DataTrace.Application.Configuration;
using DataTrace.Application.Alarms;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain;
using DataTrace.Domain.Acquisition;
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
    private async Task ExecuteCoreAsync(
        Station station,
        PlcConnection connection,
        AppConfigurationSnapshot config,
        PlcRequestQueue queue,
        CancellationToken cancellationToken,
        CollectExecutionTrace trace)
    {
        await using var operationScope = _scopeFactory.CreateAsyncScope();
        var barrier = operationScope.ServiceProvider.GetRequiredService<IDataMaintenanceBarrier>();
        await using var maintenanceLease = await barrier.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        var triggerTime = _clock.GetUtcNow().UtcDateTime;
        var sw = Stopwatch.StartNew();
        // 采集开始时冻结 PLC 指向与工站目标；写回前发现配置被改动则拒绝旧确认落到新目标。
        var expectedConnectionFingerprint = ConfirmationTargetFingerprint.Of(connection);
        var expectedTargetFingerprint = DeviceTargetFingerprint.Of(connection, station);

        // 一次采集一个日志作用域：读取、判定、落库、故障、回写这几段散在四个类里，
        // 以前各自的日志只带工站码，同一工站连续两件就分不清哪行属于哪一件。
        // 作用域是 AsyncLocal 的，各工站的采集任务并发跑也互不串味。
        using var scope = CollectionLogScope.Begin(
            _logger,
            correlationId: trace.CorrelationId,
            stationCode: station.Code,
            plcName: connection.Name,
            configVersion: config.Version,
            trigger: triggerTime.ToString("HH:mm:ss.fff"));

        short resultCode = ResultCodes.InternalError;
        string? error = null;
        CollectOutcome? outcome = null;
        CollectRecord? saved = null;
        var storageHeld = false;
        var suppressWriteBack = false;
        string? suppressReason = null;
        CollectSaveRequest? unpersistedRequest = null;
        long? deviceEventId = null;
        var evidenceCapture = new EvidenceCapture();
        var receiptStore = operationScope.ServiceProvider.GetService<ICollectionEventReceiptStore>();
        var receiptMonthKey = triggerTime.ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);
        string? receiptEventIdentity = null;
        var protocolVersion = DeviceEventProtocol.Enabled(station)
            ? CollectionEventIdentityKey.DeviceEventProtocolVersion
            : CollectionEventIdentityKey.DefaultProtocolVersion;
        var plcAddressSummary = string.IsNullOrWhiteSpace(station.EventIdAddress)
            ? $"{connection.Host}:{connection.Port}/{station.TriggerAddress}"
            : $"{connection.Host}:{connection.Port}/{station.TriggerAddress}|{station.EventIdAddress}";

        SetStatus(station, StationRuntimeState.Busy, null, null, null, Judgement.None, null, null);

        if (_heldPersistence.TryGetValue(station.Id, out var existingHold))
        {
            SetStatus(station, StationRuntimeState.Fault, existingHold.Request.Record.PalletCode,
                existingHold.Request.Record.SerialNo, ResultCodes.DatabaseWriteFailed,
                existingHold.Request.Record.Judgement,
                "该工站仍有未持久化的原始采集请求；禁止重读设备或分配新流水。",
                existingHold.Request.Record.DurationMs,
                monthKey: existingHold.Request.MonthKey,
                recordId: existingHold.Request.Record.Id > 0 ? existingHold.Request.Record.Id : null,
                writeBackOk: false);
            return;
        }

        async Task ApplyPersistenceUnavailableAsync(CollectPersistenceUnavailableException ex)
        {
            resultCode = ResultCodes.DatabaseWriteFailed;
            error = "月库与本地 spool 均无法保存本次采集，应急缓存亦不可用或未配置；触发位保持不变，原始采集请求已留在有界内存保护队列，恢复后只重试保存，不重读设备、不分配新流水、不回写响应码。";
            ex.Request.RequiresWriteBack = true;
            ex.Request.RequiresManualReviewOnPersistence = true;
            unpersistedRequest = ex.Request;
            var retained = _heldPersistence.TryAdd(station.Id, new HeldPersistence(ex.Request, triggerTime));
            storageHeld = true;
            suppressWriteBack = true;
            evidenceCapture.EnteredMemoryHold = true;
            if (!retained)
                error = "月库与本地 spool 均无法保存本次采集，且工站已有内存保护请求；本件未确认，需立即检查。";
            _logger.LogCritical(ex, "工站 {Station} 双持久化与应急缓存均失败，触发位保持，流水 {Serial} 原始请求受保护={Protected}",
                station.Code, ex.Request.Record.SerialNo, retained);
            await RecordUnprovenDeviceEventAsync(station, ex.Request, deviceEventId ?? ex.Request.ConfirmationDeviceEventId).ConfigureAwait(false);
        }

        async Task RecordUnprovenDeviceEventAsync(Station station, CollectSaveRequest request, long? observedEventId)
        {
            var plcRetains = DeviceEventProtocol.Enabled(station);
            var (snapshotJson, snapshotSha256) = SerializeSnapshot(request);
            var evt = new UnprovenDeviceEvent(
                Guid.NewGuid().ToString("N"),
                station.Id,
                station.Code,
                request.Record.SerialNo,
                request.Record.PalletCode,
                request.MonthKey,
                observedEventId ?? request.ConfirmationDeviceEventId,
                plcRetains,
                "月库、本地 spool 与应急缓存同时失败，原始采集请求仅留在内存保护队列；掉电后无法恢复未落盘原值。",
                request.Record.TriggerTime,
                _clock.GetUtcNow().UtcDateTime,
                EventIdentity: request.Record.EventIdentity,
                DeviceTargetFingerprint: expectedTargetFingerprint,
                ConfigurationRevisionId: config.ConfigurationRevisionId,
                SnapshotSha256: snapshotSha256,
                EmergencyFileId: null,
                EmergencyTier: null,
                SnapshotJson: snapshotJson);
            try
            {
                await using var evidenceScope = _scopeFactory.CreateAsyncScope();
                var store = evidenceScope.ServiceProvider.GetService<IUnprovenDeviceEventStore>();
                if (store is not null)
                {
                    await store.RecordAsync(evt, CancellationToken.None).ConfigureAwait(false);
                }

                var incidents = evidenceScope.ServiceProvider.GetService<IAlarmIncidents>();
                if (incidents is not null)
                {
                    await incidents.RaiseAsync(new LineAlarm(
                        $"memory-hold:{station.Id}",
                        LineAlarmKind.MemoryHold,
                        $"工站 {station.Code} 内存保护：流水 {request.Record.SerialNo} 原始请求尚未持久化；{evt.ReviewRequirement}",
                        station.Id,
                        Severity: AlarmSeverity.Critical,
                        CollectRecordMonthKey: request.MonthKey,
                        CollectRecordId: request.Record.Id > 0 ? request.Record.Id : null),
                        _clock.GetUtcNow().UtcDateTime,
                        CancellationToken.None).ConfigureAwait(false);
                    await incidents.RaiseAsync(new LineAlarm(
                        $"dual-storage:{station.Id}",
                        LineAlarmKind.DualStorageFailure,
                        $"工站 {station.Code} 双重存储故障：月库与本地 spool 均失败且应急缓存不可用，流水 {request.Record.SerialNo} 原始请求仅在内存保护，需最高等级处理并人工核对。",
                        station.Id,
                        Severity: AlarmSeverity.Critical,
                        CollectRecordMonthKey: request.MonthKey,
                        CollectRecordId: request.Record.Id > 0 ? request.Record.Id : null),
                        _clock.GetUtcNow().UtcDateTime,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception evidenceError) when (evidenceError is not OperationCanceledException)
            {
                _logger.LogCritical(evidenceError, "工站 {Station} 无法证明设备事件留痕写入失败；内存保护与人工核对要求仍生效", station.Code);
            }
        }

        try
        {
            if (DeviceEventProtocol.Enabled(station))
            {
                deviceEventId = await _stages.RunAsync(CollectStage.EventIdentityLock, async ct =>
                {
                    if (DeviceEventProtocol.ConfigurationError(station, connection.Brand) is { } protocolError)
                        throw new InvalidDataException(protocolError);
                    return await DeviceEventProtocol.ReadIdentityAsync(queue, station.EventIdAddress, ct).ConfigureAwait(false);
                }, cancellationToken, trace, station.Code, connection.Id.ToString()).ConfigureAwait(false);
            }
            else
            {
                _stages.Skip(CollectStage.EventIdentityLock, trace, station.Code, "未启用设备事件号协议");
            }

            if (receiptStore is not null && deviceEventId is { } lockedEventId)
            {
                receiptEventIdentity = CollectionEventIdentityKey.Build(
                    siteId: null,
                    plcConnectionId: connection.Id,
                    plcAddress: plcAddressSummary,
                    deviceTargetFingerprint: expectedTargetFingerprint,
                    deviceBatch: null,
                    deviceEventId: lockedEventId,
                    stationId: station.Id,
                    palletCode: null,
                    triggerTimeUtc: triggerTime.ToUniversalTime(),
                    protocolVersion: protocolVersion);
                var receiveResult = await receiptStore.TryReceiveAsync(new CollectionEventReceipt
                {
                    EventIdentity = receiptEventIdentity,
                    DeviceEventId = lockedEventId,
                    PlcConnectionId = connection.Id,
                    PlcAddress = plcAddressSummary,
                    DeviceTargetFingerprint = expectedTargetFingerprint,
                    StationId = station.Id,
                    StationCode = station.Code,
                    MonthKey = receiptMonthKey,
                    TriggerTime = triggerTime,
                    TriggerTimeUtc = triggerTime.ToUniversalTime(),
                    ProtocolVersion = protocolVersion,
                    ConfigurationVersion = config.Version,
                    ConfigurationRevisionId = config.ConfigurationRevisionId,
                    ProcessingStatus = CollectionEventProcessingStatus.Received,
                    ConfirmationStatus = CollectionEventConfirmationStatus.Pending
                }, cancellationToken).ConfigureAwait(false);
                receiptMonthKey = receiveResult.Receipt.MonthKey;
            }

            outcome = await CollectAndSaveAsync(station, connection, config, queue, triggerTime, sw, cancellationToken, deviceEventId, trace, evidenceCapture)
                .ConfigureAwait(false);
            saved = outcome.Record;
            resultCode = saved.ResultCode;
            error = saved.ErrorMessage;
            using var pieceCorrelationScope = CollectionLogScope.Begin(
                _logger,
                correlationId: trace.CorrelationId,
                serialNo: saved.SerialNo,
                palletCode: saved.PalletCode,
                stationCode: station.Code,
                plcName: connection.Name,
                deviceEventId: saved.DeviceEventId ?? deviceEventId,
                configVersion: config.Version,
                mesMessageId: saved.Id > 0 ? $"record-{saved.Id}" : null,
                trigger: triggerTime.ToString("HH:mm:ss.fff"));
            if (receiptStore is not null)
            {
                receiptEventIdentity ??= saved.EventIdentity ?? CollectionEventIdentityKey.Build(
                    siteId: saved.SiteId,
                    plcConnectionId: connection.Id,
                    plcAddress: plcAddressSummary,
                    deviceTargetFingerprint: expectedTargetFingerprint,
                    deviceBatch: saved.DeviceBatch,
                    deviceEventId: saved.DeviceEventId ?? deviceEventId,
                    stationId: station.Id,
                    palletCode: saved.PalletCode,
                    triggerTimeUtc: saved.TriggerTimeUtc ?? triggerTime.ToUniversalTime(),
                    protocolVersion: protocolVersion);
                if (outcome.Duplicate is null && saved.Id > 0)
                {
                    await receiptStore.TryReceiveAsync(new CollectionEventReceipt
                    {
                        EventIdentity = receiptEventIdentity,
                        DeviceEventId = saved.DeviceEventId ?? deviceEventId,
                        SiteId = saved.SiteId,
                        DeviceId = saved.DeviceId,
                        DeviceBatch = saved.DeviceBatch,
                        PlcConnectionId = connection.Id,
                        PlcAddress = plcAddressSummary,
                        DeviceTargetFingerprint = expectedTargetFingerprint,
                        StationId = station.Id,
                        StationCode = station.Code,
                        PalletCode = saved.PalletCode,
                        SerialNo = saved.SerialNo,
                        MonthKey = outcome.MonthKey,
                        TriggerTime = saved.TriggerTime,
                        TriggerTimeUtc = saved.TriggerTimeUtc ?? triggerTime.ToUniversalTime(),
                        ProtocolVersion = protocolVersion,
                        ConfigurationVersion = config.Version,
                        ConfigurationRevisionId = config.ConfigurationRevisionId,
                        ProcessingStatus = CollectionEventProcessingStatus.Received,
                        ConfirmationStatus = CollectionEventConfirmationStatus.Pending
                    }, cancellationToken).ConfigureAwait(false);
                    receiptMonthKey = outcome.MonthKey;
                    await receiptStore.MarkEvaluatedAsync(receiptMonthKey, receiptEventIdentity, saved.PalletCode, saved.SerialNo, resultCode, cancellationToken).ConfigureAwait(false);
                    await receiptStore.MarkPersistedAsync(receiptMonthKey, receiptEventIdentity, saved.Id, saved.PalletSessionId, saved.SerialNo, resultCode, cancellationToken).ConfigureAwait(false);
                }
            }
            if (outcome.Duplicate is { } duplicate)
            {
                if (duplicate.Conflict)
                {
                    // 重复事件与已提交记录冲突：保留原流水/判定/确认状态，但禁止自动确认，转人工核对。
                    suppressWriteBack = true;
                    suppressReason = $"重复设备事件冲突，已阻止自动确认：{duplicate.ConflictReason}";
                    error = suppressReason;
                }
                else
                {
                    error = null;
                    _logger.LogInformation(
                        "工站 {Station} 重复设备事件返回原记录 {RecordId}（月库 {MonthKey}，流水 {Serial}，结果码 {ResultCode}，确认状态 {Status}）",
                        station.Code, duplicate.RecordId, duplicate.OriginalMonthKey, duplicate.SerialNo,
                        duplicate.ResultCode, duplicate.ConfirmationStatus);
                }
            }
        }
        catch (CollectPersistenceUnavailableException ex)
        {
            await ApplyPersistenceUnavailableAsync(ex).ConfigureAwait(false);
        }
        catch (CollectStageFailedException stageFailure)
        {
            switch (stageFailure.Cause)
            {
                case CollectPersistenceUnavailableException persistenceEx:
                    await ApplyPersistenceUnavailableAsync(persistenceEx).ConfigureAwait(false);
                    break;
                case PlcDriverException plcEx:
                    resultCode = ResultCodes.PlcReadFailed;
                    error = plcEx.Message;
                    _logger.LogError(plcEx, "工站 {Station} PLC 通讯失败", station.Code);
                    break;
                case InvalidDataException invalidEx:
                    resultCode = ResultCodes.InternalError;
                    error = invalidEx.Message;
                    _logger.LogError(invalidEx, "工站 {Station} 判定依据无效，采集已阻塞", station.Code);
                    break;
                default:
                    if (stageFailure.TimedOut)
                    {
                        resultCode = stageFailure.Policy.FailureResultCode ?? ResultCodes.InternalError;
                        error = stageFailure.Message;
                        _logger.LogError(stageFailure, "工站 {Station} 采集阶段超时：{Error}", station.Code, error);
                    }
                    else
                    {
                        resultCode = ResultCodes.InternalError;
                        error = stageFailure.Cause.Message;
                        _logger.LogError(stageFailure.Cause, "工站 {Station} 采集内部异常", station.Code);
                    }
                    break;
            }
        }
        catch (PlcDriverException ex)
        {
            resultCode = ResultCodes.PlcReadFailed;
            error = ex.Message;
            _logger.LogError(ex, "工站 {Station} PLC 通讯失败", station.Code);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            resultCode = ResultCodes.InternalError;
            error = "采集在设备响应码确认前取消；触发位保持，不写响应码。";
            suppressWriteBack = true;
            _logger.LogWarning("工站 {Station} 采集取消，按安全策略不写 PLC 响应码", station.Code);
        }
        catch (InvalidDataException ex)
        {
            resultCode = ResultCodes.InternalError;
            error = ex.Message;
            _logger.LogError(ex, "工站 {Station} 判定依据无效，采集已阻塞", station.Code);
        }
        catch (Exception ex)
        {
            resultCode = ResultCodes.InternalError;
            error = ex.Message;
            _logger.LogError(ex, "工站 {Station} 采集内部异常", station.Code);
        }
        WriteBackOutcome writeBack;
        if (suppressWriteBack)
        {
            writeBack = new WriteBackOutcome(0, false,
                suppressReason ?? (storageHeld ? "双持久化失败，按安全策略不写 PLC" : "采集取消，按安全策略不写 PLC"));
            _stages.Skip(CollectStage.PlcWriteBack, trace, station.Code, writeBack.Error);
            if (receiptStore is not null && !string.IsNullOrWhiteSpace(receiptEventIdentity))
            {
                await receiptStore.MarkWriteBackAsync(
                    receiptMonthKey,
                    receiptEventIdentity,
                    CollectionEventConfirmationStatus.Suppressed,
                    writeBack.Error,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        else
        {
            if (receiptStore is not null && !string.IsNullOrWhiteSpace(receiptEventIdentity))
            {
                await receiptStore.MarkWriteBackAsync(
                    receiptMonthKey,
                    receiptEventIdentity,
                    CollectionEventConfirmationStatus.Pending,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }

            var confirmationCode = DeviceEventProtocol.Enabled(station) ? outcome?.ConfirmationResultCode ?? resultCode : resultCode;
            if (HandshakeAck.ClearsToZero(connection))
            {
                confirmationCode = HandshakeAck.Cleared;
            }
            else if (outcome?.Spooled == true)
            {
                var proposed = confirmationCode;
                confirmationCode = PlcHandshakeContractTable.ResolveSpoolResultCode(connection.Brand, station, proposed);
                if (confirmationCode != proposed)
                {
                    _logger.LogWarning(
                        "工站 {Station} 数据落入补传缓存，按设备对接表把回写码 {Proposed} 调整为 {Resolved}",
                        station.Code, proposed, confirmationCode);
                }
            }
            try
            {
                writeBack = await _stages.RunAsync(CollectStage.PlcWriteBack, async ct =>
                {
                    var attempt = await WriteResultAsync(station, connection, queue, confirmationCode, deviceEventId, ct,
                        saved?.Id.ToString(), expectedConnectionFingerprint, expectedTargetFingerprint).ConfigureAwait(false);
                    if (!attempt.Ok)
                        throw new CollectStageRejectedException(CollectErrorCategory.PlcCommunication, attempt.Error ?? "响应码回写失败", attempt);
                    return attempt;
                }, cancellationToken, trace, station.Code, connection.Id.ToString()).ConfigureAwait(false);
            }
            catch (CollectStageFailedException ex)
            {
                writeBack = ex.Cause is CollectStageRejectedException { Payload: WriteBackOutcome rejected }
                    ? rejected
                    : new WriteBackOutcome(1, false, ex.TimedOut
                        ? $"响应码写回确认超时（{ex.Policy.Timeout.TotalMilliseconds:0}ms）"
                        : $"响应码回写失败：{ex.Cause.Message}");
            }
        }
        // DurationMs 不在这里赋值：之前在 finally 里改内存对象、库早已写完，等于从没落库。
        // 现在它在 CollectAndSaveAsync 的记录构造时就取好了，这里直接把同一个值报给看板 ——
        // 看板节拍与明细/查询列表显示的是同一个数。
        // 通讯失败、文件读不到、归档失败、回写失败都要人去处理，标成故障。
        // 托盘码非法和判废是业务结果，工站本身没问题。
        var fault = resultCode is ResultCodes.PlcReadFailed or ResultCodes.InternalError or ResultCodes.DatabaseWriteFailed
            or ResultCodes.FileSourceFailed or ResultCodes.ArchiveFailed
            || !writeBack.Ok;
        var statusError = error;
        if (!writeBack.Ok)
        {
            // 尝试 0 次说明连地址都没解析出来（位地址/解析失败），说"尝试 0 次"只会让人以为没重试够。
            var detail = suppressWriteBack
                ? (suppressReason is not null
                    ? $"{suppressReason}；触发位保持且禁止响应码写回"
                    : storageHeld ? "双持久化失败，触发位保持且禁止响应码写回" : "采集取消，触发位保持且禁止响应码写回")
                : (writeBack.Attempts == 0
                    ? $"响应码写回失败：{writeBack.Error}"
                    : $"响应码写回/核对失败（单次写入，尝试 {writeBack.Attempts} 次）：{writeBack.Error}");
            statusError = string.IsNullOrWhiteSpace(error) ? detail : $"{error}；{detail}";
        }

        if (_recordingCoordinator?.IsRecording(connection.Id) == true)
        {
            var rawWords = new Dictionary<string, ushort[]>(StringComparer.OrdinalIgnoreCase);
            if (evidenceCapture.PlcPlan is { } capturedPlan && evidenceCapture.PlcBuffers is { } capturedBuffers)
            {
                for (var b = 0; b < capturedPlan.Plan.Blocks.Count && b < capturedBuffers.Length; b++)
                {
                    var key = capturedPlan.Plan.Blocks[b].StartAddress().Original;
                    rawWords[key] = (ushort[])capturedBuffers[b].Clone();
                }
            }

            _recordingCoordinator.RecordTrigger(new DataTrace.Application.Runtime.CollectionReplay.PlcRecordedTrigger(
                Sequence: 0,
                TimestampOffsetMs: 0,
                ConnectionId: connection.Id,
                StationId: station.Id,
                StationCode: station.Code,
                TriggerAddress: station.TriggerAddress,
                PalletCode: saved?.PalletCode ?? unpersistedRequest?.Record.PalletCode ?? evidenceCapture.PalletCode ?? "",
                SerialNo: saved?.SerialNo ?? unpersistedRequest?.Record.SerialNo ?? "",
                RecipeCode: saved?.RecipeCode ?? unpersistedRequest?.Record.RecipeCode ?? "",
                DeviceEventId: deviceEventId,
                RawWordsByAddress: rawWords,
                RawBitsByAddress: new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase),
                OriginalJudgement: saved?.Judgement ?? unpersistedRequest?.Record.Judgement ?? Judgement.None,
                OriginalResultCode: resultCode,
                DurationMs: (int)sw.ElapsedMilliseconds,
                ErrorMessage: statusError));
        }

        SetStatus(
            station,
            fault ? StationRuntimeState.Fault : StationRuntimeState.Idle,
            saved?.PalletCode ?? unpersistedRequest?.Record.PalletCode,
            saved?.SerialNo ?? unpersistedRequest?.Record.SerialNo,
            resultCode,
            saved?.Judgement ?? Judgement.None,
            statusError,
            saved?.DurationMs,
            outcome?.Tags,
            outcome?.Curves,
            outcome?.MonthKey,
            saved?.Id ?? (unpersistedRequest?.Record.Id > 0 ? unpersistedRequest.Record.Id : null),
            writeBack.Attempts,
            writeBack.Ok);
        if (saved is not null && outcome?.Duplicate is null)
        {
            // 阶段 13：发布实时事件。广播失败只记告警，不影响留证销账/人工核对，也不阻塞后续采集。
            try
            {
                await _stages.RunAsync(CollectStage.RealtimePublish, _ =>
                {
                    _events.Publish(saved);
                    return Task.FromResult(true);
                }, cancellationToken, trace, station.Code).ConfigureAwait(false);
            }
            catch (CollectStageFailedException ex)
            {
                _logger.LogWarning(ex, "工站 {Station} 实时事件发布失败（流水 {Serial}），已落库记录不受影响", station.Code, saved.SerialNo);
            }

            // "待确认"留证在落库事务里就已登记（见 RuntimeStore.SaveAsync，F04）：
            // 精确回读成功才按实际月库销账；任何失败都把留证转为人工核对，禁止自动重写。
            // 之前"finally 里才留证"的写法，提交后到留证前的断电仍会让同一件被重新采集。
            if (writeBack.Ok)
            {
                if (receiptStore is not null && !string.IsNullOrWhiteSpace(receiptEventIdentity))
                {
                    await receiptStore.MarkConfirmedAsync(
                        receiptMonthKey,
                        receiptEventIdentity,
                        DateTime.UtcNow,
                        CancellationToken.None).ConfigureAwait(false);
                }

                if (saved.Id > 0 && !string.IsNullOrWhiteSpace(outcome?.MonthKey))
                {
                    await _pending.DeleteByRecordIdAsync(outcome.MonthKey, saved.Id, CancellationToken.None)
                        .ConfigureAwait(false);
                    try
                    {
                        await using var confirmationScope = _scopeFactory.CreateAsyncScope();
                        var writer = confirmationScope.ServiceProvider.GetService<ICollectWriter>();
                        if (writer is not null && saved.PalletSessionId > 0)
                        {
                            await writer.RecordSessionConfirmationAsync(
                                outcome.MonthKey,
                                saved.PalletSessionId,
                                outcome.ConfirmationResultCode ?? saved.ResultCode,
                                DateTime.Now,
                                CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "工站 {Station} 会话确认时间回填失败（流水 {Serial}），不影响已入账记录", station.Code, saved.SerialNo);
                    }
                }
            }
            else
            {
                var needsManualReview = saved.Id > 0 && outcome is not null && !string.IsNullOrWhiteSpace(outcome.MonthKey)
                    && (deviceEventId is null
                        || outcome.Duplicate?.Conflict == true
                        || writeBack.DeviceResultUnknown
                        || writeBack.Rejected
                        || writeBack.ConfirmationKind is DeviceConfirmationOutcomeKind.EventChanged
                        || writeBack.DeviceStateConflict);
                if (needsManualReview)
                {
                    try
                    {
                        var reason = BuildManualReviewReason(writeBack, deviceEventId);
                        await _pending.RequireManualReviewByRecordIdAsync(
                            outcome!.MonthKey,
                            saved.Id,
                            reason,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogCritical(ex, "工站 {Station} 回写不确定且未能持久标记人工核对；原待确认保护保留", station.Code);
                    }
                }
                if (receiptStore is not null && !string.IsNullOrWhiteSpace(receiptEventIdentity))
                {
                    await receiptStore.MarkWriteBackAsync(
                        receiptMonthKey,
                        receiptEventIdentity,
                        needsManualReview
                            ? CollectionEventConfirmationStatus.ManualReviewRequired
                            : CollectionEventConfirmationStatus.Failed,
                        writeBack.Error,
                        CancellationToken.None).ConfigureAwait(false);
                }
                _logger.LogWarning(
                    "工站 {Station} 回写未确认，留证保持人工核对阻塞：流水 {Serial} 结果 {Result}",
                    station.Code,
                    saved.SerialNo,
                    ResultCodes.Describe(resultCode));
            }
        }
        else
        {
            _stages.Skip(CollectStage.RealtimePublish, trace, station.Code, "无已落库记录可广播");
        }

        // 这一行是整条链路的锚点：现场报"某件丢了 / 某件慢了"时，先用流水号搜到它，
        // 再顺着同一个作用域看它前后那些行（读取、落库、补传、回写）。
        // 正常件也要记：只记异常的话，来查一件正常件时会发现根本没有锚点可搜。
        // 代价是每件一行 —— 而这一轮顺带消掉了每轮好几条 EF Core SQL 行，净日志量是下降的。
        // 这一行的耗时与 dt.collect.e2e_duration 直方图同源（同一个 sw）：
        // 日志给单件的锚点，直方图给监控端聚合 P95/P99。
        CollectMetrics.RecordE2E(sw.Elapsed.TotalMilliseconds, station.Code, resultCode);
        _logger.LogInformation(
            "采集完成 {Serial} 结果 {Result} 判定 {Judgement} 耗时 {DurationMs}ms 回写 {WriteBack}",
            string.IsNullOrWhiteSpace(saved?.SerialNo) ? "（未落库）" : saved.SerialNo,
            ResultCodes.Describe(resultCode),
            saved?.Judgement ?? Judgement.None,
            sw.ElapsedMilliseconds,
            writeBack.Ok ? "单次写入并核对成功" : suppressWriteBack ? "未写 PLC（采集/存储阻塞）" : $"单次写入/核对失败 {writeBack.Attempts}");

        // 统一采集失败留证：失败时一次性快照十项要件，写入审计日志 + 内存环形缓冲。
        if (fault)
        {
            var failedStage = trace.Failures.LastOrDefault();
            var evidence = CollectFailureEvidence.Create(
                station, connection, config, triggerTime,
                resultCode, statusError,
                failureStage: failedStage?.Stage,
                errorCategory: failedStage?.ErrorCategory,
                retryCount: failedStage?.Attempts ?? 0,
                enteredSpool: evidenceCapture.EnteredSpool,
                enteredMemoryHold: evidenceCapture.EnteredMemoryHold,
                plcConfirmed: writeBack.Ok,
                plcConfirmAttempts: writeBack.Attempts,
                rawBuffers: evidenceCapture.PlcBuffers,
                fileArchivePath: evidenceCapture.FileArchivePath,
                fileArchiveSize: evidenceCapture.FileArchiveSize,
                fileArchiveCrc: evidenceCapture.FileArchiveCrc,
                deviceEventId: deviceEventId,
                serialNo: saved?.SerialNo ?? unpersistedRequest?.Record.SerialNo,
                palletCode: saved?.PalletCode ?? unpersistedRequest?.Record.PalletCode ?? evidenceCapture.PalletCode,
                stageTrace: trace.Entries);
            try
            {
                await _evidence.SaveAsync(evidence, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "工站 {Station} 失败留证写入异常（证据已构建）", station.Code);
            }
        }
    }
}
