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
using System.Text.Json;
using System.Collections.Concurrent;

namespace DataTrace.Collector;

public sealed class StationCollectPipeline : IMemoryHoldSource
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRuntimeStatusHub _status;
    private readonly ICollectEventBus _events;
    private readonly ICurveBaselineCache _baselines;
    private readonly IPendingWriteBackStore _pending;
    private readonly ICollectFailureEvidenceStore _evidence;
    private readonly ILogger<StationCollectPipeline> _logger;
    private readonly FileSourceReader _files;
    private readonly CollectSessionCoordinator _sessions;
    private readonly ConcurrentDictionary<int, HeldPersistence> _heldPersistence = new();
    private readonly ConcurrentDictionary<int, CollectExecutionTrace> _lastTraces = new();
    private readonly CollectStageRunner _stages;
    private readonly PlcWriteGuardRegistry _writeGuards;
    private readonly object _planGate = new();
    private readonly Dictionary<(int Version, long? RevisionId, int StationId, int ConnectionId), StationAcquisitionPlan> _plans = new();

    public StationCollectPipeline(
        IServiceScopeFactory scopeFactory,
        IRuntimeStatusHub status,
        ICollectEventBus events,
        ICurveBaselineCache baselines,
        ICollectArchiveStore archives,
        IPendingWriteBackStore pending,
        ICollectFailureEvidenceStore evidence,
        ILogger<StationCollectPipeline> logger,
        PlcWriteGuardRegistry? writeGuards = null)
    {
        _scopeFactory = scopeFactory;
        _status = status;
        _events = events;
        _baselines = baselines;
        _pending = pending;
        _evidence = evidence;
        _logger = logger;
        _writeGuards = writeGuards ?? new PlcWriteGuardRegistry();
        _files = new FileSourceReader(archives, logger);
        _sessions = new CollectSessionCoordinator(scopeFactory, logger);
        _stages = new CollectStageRunner(logger);
    }

    /// <summary>统一 PLC 写入审计（测试与诊断用）。</summary>
    public PlcWriteAuditLog WriteAudit => _writeGuards.Audit;

    /// <summary>最近一次采集的阶段轨迹（诊断与测试用），未执行过时返回 false。</summary>
    public bool TryGetLastTrace(int stationId, out CollectExecutionTrace trace)
        => _lastTraces.TryGetValue(stationId, out trace!);

    public async Task ExecuteAsync(
        Station station,
        PlcConnection connection,
        AppConfigurationSnapshot config,
        PlcRequestQueue queue,
        CancellationToken cancellationToken)
    {
        var trace = new CollectExecutionTrace(station.Code, connection.Id);
        await using var diagnosticsScope = _scopeFactory.CreateAsyncScope();
        var diagnostics = diagnosticsScope.ServiceProvider.GetService<ICollectorDiagnostics>();
        diagnostics?.BeginCollection(station.Code, DateTime.Now);
        try
        {
            await ExecuteCoreAsync(station, connection, config, queue, cancellationToken, trace).ConfigureAwait(false);
        }
        finally
        {
            diagnostics?.EndCollection(station.Code);
            _lastTraces[station.Id] = trace;
        }
    }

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
        var triggerTime = DateTime.Now;
        var sw = Stopwatch.StartNew();
        // 采集开始时冻结 PLC 指向与工站目标；写回前发现配置被改动则拒绝旧确认落到新目标。
        var expectedConnectionFingerprint = ConfirmationTargetFingerprint.Of(connection);
        var expectedTargetFingerprint = DeviceTargetFingerprint.Of(connection, station);

        // 一次采集一个日志作用域：读取、判定、落库、故障、回写这几段散在四个类里，
        // 以前各自的日志只带工站码，同一工站连续两件就分不清哪行属于哪一件。
        // 作用域是 AsyncLocal 的，各工站的采集任务并发跑也互不串味。
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            [CollectionLogScope.Station] = station.Code,
            [CollectionLogScope.Trigger] = triggerTime.ToString("HH:mm:ss.fff"),
            [CollectionLogScope.Correlation] = trace.CorrelationId
        });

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
            error = "月库与本地 spool 均无法保存本次采集；触发位保持不变，原始采集请求已留在有界内存保护队列，恢复后只重试保存，不重读设备、不分配新流水、不回写响应码。";
            ex.Request.RequiresWriteBack = true;
            ex.Request.RequiresManualReviewOnPersistence = true;
            unpersistedRequest = ex.Request;
            var retained = _heldPersistence.TryAdd(station.Id, new HeldPersistence(ex.Request, triggerTime));
            storageHeld = true;
            suppressWriteBack = true;
            evidenceCapture.EnteredMemoryHold = true;
            if (!retained)
                error = "月库与本地 spool 均无法保存本次采集，且工站已有内存保护请求；本件未确认，需立即检查。";
            _logger.LogCritical(ex, "工站 {Station} 双持久化失败，触发位保持，流水 {Serial} 原始请求受保护={Protected}",
                station.Code, ex.Request.Record.SerialNo, retained);
            await RecordUnprovenDeviceEventAsync(station, ex.Request, deviceEventId ?? ex.Request.ConfirmationDeviceEventId).ConfigureAwait(false);
        }

        async Task RecordUnprovenDeviceEventAsync(Station station, CollectSaveRequest request, long? observedEventId)
        {
            var plcRetains = DeviceEventProtocol.Enabled(station);
            var evt = new UnprovenDeviceEvent(
                Guid.NewGuid().ToString("N"),
                station.Id,
                station.Code,
                request.Record.SerialNo,
                request.Record.PalletCode,
                request.MonthKey,
                observedEventId ?? request.ConfirmationDeviceEventId,
                plcRetains,
                "月库与本地故障缓存同时失败，原始采集请求仅留在内存保护队列；掉电后无法恢复未落盘原值。",
                request.Record.TriggerTime,
                DateTime.Now);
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
                        $"工站 {station.Code} 内存保护：流水 {request.Record.SerialNo} 原始请求尚未持久化；{(plcRetains ? evt.ReviewRequirement : evt.ReviewRequirement)}",
                        station.Id,
                        CollectRecordMonthKey: request.MonthKey,
                        CollectRecordId: request.Record.Id > 0 ? request.Record.Id : null),
                        DateTime.Now,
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

            outcome = await CollectAndSaveAsync(station, connection, config, queue, triggerTime, sw, cancellationToken, deviceEventId, trace, evidenceCapture)
                .ConfigureAwait(false);
            saved = outcome.Record;
            resultCode = saved.ResultCode;
            error = saved.ErrorMessage;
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
        }
        else
        {
            var confirmationCode = DeviceEventProtocol.Enabled(station) ? outcome?.ConfirmationResultCode ?? resultCode : resultCode;
            if (outcome?.Spooled == true)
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
                pair.Value.Request.RequiresManualReviewOnPersistence))
            .OrderBy(item => item.HeldSince)
            .ToList();

    /// <summary>
    /// A trigger read from the poll round is supplied as current device-state evidence. The original
    /// request is retried without any PLC acquisition or acknowledgement, regardless of trigger value.
    /// </summary>
    public async Task RetryHeldPersistenceAsync(int stationId, short observedTriggerValue, CancellationToken cancellationToken)
    {
        if (!_heldPersistence.TryGetValue(stationId, out var held) || DateTime.UtcNow < held.NextAttemptAtUtc)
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
        held.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(seconds);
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

    private async Task<CollectOutcome> CollectAndSaveAsync(
        Station station,
        PlcConnection connection,
        AppConfigurationSnapshot config,
        PlcRequestQueue queue,
        DateTime triggerTime,
        Stopwatch sw,
        CancellationToken cancellationToken,
        long? deviceEventId,
        CollectExecutionTrace trace,
        EvidenceCapture evidenceCapture)
    {
        // 阶段 3：读取 PLC（含托盘码解码与冻结配置下的历史点位重读）。
        var acquisition = await _stages.RunAsync(CollectStage.PlcRead, async ct =>
        {
            var plan = AcquisitionPlan(config, station, connection, queue);
            var stageSw = Stopwatch.StartNew();
            var buffers = await StationBlockReader.ReadAsync(plan, queue, ct).ConfigureAwait(false);
            evidenceCapture.PlcBuffers = buffers;
            var palletCode = StationSampleDecoder.PalletCode(station, connection, plan.Plan, buffers);
            if (!PalletCodeValidator.IsValid(palletCode, out var palletError))
            {
                return PlcAcquisition.Invalid(palletCode, palletError);
            }

            stageSw.Restart();
            var frozen = station.IsFirstStation
                ? FrozenSelection.ForFirstStation(config, _baselines.Current)
                : await LookupFrozenSelectionAsync(config, palletCode, ct).ConfigureAwait(false);
            CollectMetrics.RecordStage(CollectMetrics.StageFrozenLookup, stageSw, station.Code, connection.Id.ToString());

            // 快照损坏不能静默换规则：宁可本站故障留证，由人核查后恢复。
            if (frozen.Kind == SessionRecipe.SelectionKind.Corrupted)
            {
                _logger.LogError("工站 {Station} {Error}", station.Code, frozen.Error);
                throw new InvalidDataException(frozen.Error!);
            }

            var evaluatedStation = station;
            var evaluatedConnection = connection;
            var evaluatedPlan = plan;
            var evaluatedBuffers = buffers;
            if (frozen.Kind == SessionRecipe.SelectionKind.Frozen && frozen.FrozenConfiguration is { } frozenConfig)
            {
                evaluatedStation = frozenConfig.Stations.FirstOrDefault(x => x.Id == station.Id)
                    ?? throw new InvalidDataException("冻结配置中不存在当前工站，判定已阻塞");
                evaluatedConnection = frozenConfig.PlcConnections.FirstOrDefault(x => x.Id == evaluatedStation.PlcConnectionId)
                    ?? throw new InvalidDataException("冻结配置中不存在工站 PLC，判定已阻塞");
                if (!SameEndpoint(connection, evaluatedConnection))
                    throw new InvalidDataException("工站 PLC 品牌或连接端点已与在制快照不一致，无法安全读取历史点位，判定已阻塞");

                var historical = AcquisitionPlan(frozenConfig, evaluatedStation, evaluatedConnection, queue);
                stageSw.Restart();
                evaluatedBuffers = await StationBlockReader.ReadAsync(historical, queue, ct).ConfigureAwait(false);
                evidenceCapture.PlcBuffers = evaluatedBuffers;
                var historicalPallet = StationSampleDecoder.PalletCode(evaluatedStation, evaluatedConnection, historical.Plan, evaluatedBuffers);
                if (!string.Equals(historicalPallet, palletCode, StringComparison.Ordinal))
                    throw new InvalidDataException("当前 PLC 配置与在制快照解码出的托盘码不一致，判定已阻塞");
                evaluatedPlan = historical;
            }

            return PlcAcquisition.Valid(palletCode, frozen, evaluatedStation, evaluatedConnection, evaluatedPlan, evaluatedBuffers);
        }, cancellationToken, trace, station.Code, connection.Id.ToString()).ConfigureAwait(false);

        if (!acquisition.PalletValid)
        {
            return Live(station, Unrecorded(station, config, acquisition.PalletCode, triggerTime,
                ResultCodes.InvalidPalletCode, acquisition.Error!));
        }

        var evaluatedStation = acquisition.Station!;
        var evaluatedConnection = acquisition.Connection!;
        var evaluatedPlan = acquisition.Plan!;
        var evaluatedBuffers = acquisition.Buffers!;
        var frozen = acquisition.Frozen!;
        var palletCode = acquisition.PalletCode;
        evidenceCapture.PalletCode = palletCode;

        // 阶段 4：读取文件或 JSON（仅文件源工站执行；解析失败返回业务失败码，不抛异常）。
        FileSourceRead? source = null;
        if (evaluatedStation.Tags.Any(t => t.Enabled && t.Source == TagDataSource.JsonFile))
        {
            source = await _stages.RunAsync(CollectStage.FileSourceRead, async ct =>
            {
                var stageSw = Stopwatch.StartNew();
                var read = await _files.ReadAsync(evaluatedStation, triggerTime, palletCode, ct).ConfigureAwait(false);
                CollectMetrics.RecordStage(CollectMetrics.StageFileSource, stageSw, station.Code, connection.Id.ToString());
                if (read.Error is null)
                {
                    evidenceCapture.FileArchivePath = read.ArchivePath;
                    evidenceCapture.FileArchiveSize = read.ArchiveSize;
                    evidenceCapture.FileArchiveCrc = read.ArchiveCrc;
                }
                return read;
            }, cancellationToken, trace, station.Code).ConfigureAwait(false);
            if (source.Error is not null)
            {
                return Live(station, Unrecorded(station, config, palletCode, triggerTime, source.ErrorCode, source.Error));
            }
        }
        else
        {
            _stages.Skip(CollectStage.FileSourceRead, trace, station.Code, "工站无启用的文件源点位");
        }

        // 阶段 5-7：字段解码 → 质量判定 → 曲线处理（纯计算阶段，指标口径仍合并记为 evaluate）。
        var evaluationSw = Stopwatch.StartNew();
        var decoded = _stages.Run(CollectStage.FieldDecode,
            () => StationFieldDecoder.Decode(evaluatedStation, evaluatedConnection, evaluatedPlan.Plan, evaluatedBuffers, source),
            cancellationToken, trace, station.Code);
        var evaluationState = _stages.Run(CollectStage.QualityEvaluation,
            () => QualityEvaluator.Evaluate(evaluatedStation, decoded, frozen.Recipe, frozen.FrozenLimits),
            cancellationToken, trace, station.Code);
        var baseline = CollectEvaluator.ResolveBaseline(
            _baselines, frozen.FrozenBaseline, frozen.FrozenLimits,
            baselineIsFrozen: frozen.Kind != SessionRecipe.SelectionKind.LegacyFallback);
        var assessment = _stages.Run(CollectStage.CurveProcessing,
            () => CurveProcessor.Process(evaluatedStation, evaluatedConnection, decoded, frozen.Recipe, baseline, evaluationState),
            cancellationToken, trace, station.Code);


        if (deviceEventId is { } initialEvent
            && await DeviceEventProtocol.ReadIdentityAsync(queue, station.EventIdAddress, cancellationToken).ConfigureAwait(false) != initialEvent)
            throw new InvalidDataException("采集期间设备事件号改变，拒绝保存混合事件数据；保留设备触发供现场核对");

        var persistSw = Stopwatch.StartNew();

        // 阶段 8：生成记录。
        var plan = await _stages.RunAsync(CollectStage.RecordBuild,
            ct => _sessions.BuildRecordPlanAsync(
                evaluatedStation, config, palletCode, triggerTime, sw, source, assessment, frozen.FrozenBaseline,
                ct, station, connection, frozen.FrozenConfiguration, deviceEventId),
            cancellationToken, trace, station.Code).ConfigureAwait(false);

        if (plan.Duplicate is { } plannedDuplicate)
        {
            // 早查到已提交的重复设备事件：不改会话/不分配新流水/不写新记录/不生成新 MES 意图。
            _stages.Skip(CollectStage.MesIntentBuild, trace, station.Code, "重复设备事件返回原记录，不生成新 MES 意图");
            _stages.Skip(CollectStage.RuntimeDbWrite, trace, station.Code,
                $"重复设备事件命中原记录 {plannedDuplicate.RecordId}（{plannedDuplicate.OriginalMonthKey}）");
            _stages.Skip(CollectStage.SessionIndexWrite, trace, station.Code, "重复设备事件不改在制索引");
            return Live(station, plan.Record, [], plan.MonthKey, plannedDuplicate.ResultCode, duplicate: plannedDuplicate);
        }

        // 阶段 9：生成 MES 意图（仅末站/启用 MES/结果满足条件；意图对象随阶段 10 原子提交）。
        MesOutboxIntent? mesOutbox = null;
        if (plan.NeedsMesIntent)
        {
            mesOutbox = await _stages.RunAsync(CollectStage.MesIntentBuild,
                ct => _sessions.BuildMesIntentAsync(plan, ct),
                cancellationToken, trace, station.Code).ConfigureAwait(false);
        }
        else
        {
            _stages.Skip(CollectStage.MesIntentBuild, trace, station.Code, "非末站或 MES 未启用/结果不满足上报条件");
        }

        var save = CollectSessionCoordinator.AssembleRequest(plan, mesOutbox);

        // 阶段 10：写入运行库（提交点；超时视为提交结果未知，按双持久化失败保护）。
        CollectCommitOutcome commit;
        try
        {
            commit = await _stages.RunAsync(CollectStage.RuntimeDbWrite,
                ct => _sessions.CommitRecordStageAsync(plan, save, ct),
                cancellationToken, trace, station.Code).ConfigureAwait(false);
            evidenceCapture.EnteredSpool = commit.Kind == CollectCommitKind.Spooled;
        }
        catch (CollectStageFailedException ex) when (ex.TimedOut)
        {
            throw new CollectPersistenceUnavailableException(save, ex);
        }

        // 阶段 11：写入会话索引（失败转补偿：意图重放/转存 spool；再失败进入内存保护）。
        if (commit.CommittedToDatabase)
        {
            try
            {
                await _stages.RunAsync(CollectStage.SessionIndexWrite,
                    async ct => await _sessions.CompleteSessionIndexStageAsync(commit, ct).ConfigureAwait(false),
                    cancellationToken, trace, station.Code).ConfigureAwait(false);
            }
            catch (CollectStageFailedException ex)
            {
                await _sessions.CompensateSessionIndexAsync(commit, ex.Cause, CancellationToken.None).ConfigureAwait(false);
            }
        }
        else
        {
            _stages.Skip(CollectStage.SessionIndexWrite, trace, station.Code, "月库未提交（已转存 spool），无在制索引需要更新");
        }


        if (commit.Kind == CollectCommitKind.Duplicate)
        {
            return Live(station, commit.Result.Record, [], commit.Result.MonthKey,
                commit.Result.ConfirmationResultCode, duplicate: commit.Result.Duplicate ?? commit.Duplicate);
        }

        return Live(station, commit.Result.Record, commit.Result.Curves, commit.Result.MonthKey,
            commit.Result.ConfirmationResultCode, spooled: commit.Kind == CollectCommitKind.Spooled);
    }

    private StationAcquisitionPlan AcquisitionPlan(
        AppConfigurationSnapshot config,
        Station station,
        PlcConnection connection,
        PlcRequestQueue queue)
    {
        lock (_planGate)
        {
            var key = (config.Version, config.ConfigurationRevisionId, station.Id, connection.Id);
            if (_plans.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var compiled = StationAcquisitionPlanner.Compile(station, connection, queue.Driver);
            if (_plans.Count >= 256)
                _plans.Clear();
            _plans[key] = compiled;
            return compiled;
        }
    }

    private static bool SameEndpoint(PlcConnection current, PlcConnection frozen)
        => current.Id == frozen.Id
            && current.Brand == frozen.Brand
            && string.Equals(current.Host, frozen.Host, StringComparison.OrdinalIgnoreCase)
            && current.Port == frozen.Port;

    private static CollectRecord Unrecorded(
        Station station,
        AppConfigurationSnapshot config,
        string palletCode,
        DateTime triggerTime,
        short resultCode,
        string error)
        => new()
        {
            PalletCode = palletCode,
            StationId = station.Id,
            StationCode = station.Code,
            TriggerTime = triggerTime,
            CompleteTime = DateTime.Now,
            ResultCode = resultCode,
            Judgement = Judgement.Ng,
            ErrorMessage = error,
            RecipeCode = RecipeCode(config)
        };

    /// <summary>后续工站的判定限值来源：读在制索引的冻结快照并解析成选择结果。</summary>
    private async Task<FrozenSelection> LookupFrozenSelectionAsync(
        AppConfigurationSnapshot config,
        string palletCode,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var sessions = scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
            var existing = await sessions.FindByPalletAsync(palletCode, cancellationToken).ConfigureAwait(false);
            return existing is null
                ? FrozenSelection.ForFirstStation(config)
                : SessionRecipe.SelectFrozen(config, firstStation: false, existing.RecipeCode, existing.RecipeSnapshot);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 读取在制型号失败绝不能静默改用当前型号：那等于在配置库故障时
            // 用一套没人知道的规则给在制件判定、落库。宁可本站故障留证，
            // 由人核对后重采/补录 —— 配置库恢复后下一轮自然恢复。
            _logger.LogError(ex, "读取在制型号失败（托盘 {Pallet}），本件判定阻塞", palletCode);
            throw new InvalidOperationException("读取在制型号失败，判定已阻塞：请检查配置数据库后重试", ex);
        }
    }

    /// <summary>响应码只做一次写入及读回核对；失败后保留留证，等待人工处理。</summary>
    private readonly record struct WriteBackOutcome(
        int Attempts,
        bool Ok,
        string? Error,
        bool DeviceResultUnknown = false,
        DeviceConfirmationOutcomeKind? ConfirmationKind = null,
        string? RequestEvidence = null,
        string? ReadbackEvidence = null,
        bool Rejected = false,
        bool DeviceStateConflict = false);

    private async Task<WriteBackOutcome> WriteResultAsync(
        Station station,
        PlcConnection connection,
        PlcRequestQueue queue,
        short resultCode,
        long? deviceEventId,
        CancellationToken cancellationToken,
        string? recordKey = null,
        string? expectedConnectionFingerprint = null,
        string? expectedTargetFingerprint = null)
    {
        var stageSw = Stopwatch.StartNew();
        var deviceConfirmSw = Stopwatch.StartNew();
        try
        {
            var fingerprint = ConfirmationTargetFingerprint.Of(connection);
            var targetFingerprint = DeviceTargetFingerprint.Of(connection, station);
            var guardFingerprint = expectedConnectionFingerprint ?? fingerprint;
            var guardTargetFingerprint = expectedTargetFingerprint ?? targetFingerprint;
            if (DeviceEventProtocol.Enabled(station))
            {
                if (deviceEventId is null) return new WriteBackOutcome(0, false, "未取得设备事件号，禁止写条件确认请求");
                var guard = _writeGuards.GetOrCreate(
                    connection, station, PlcWritePurpose.ConditionalConfirmation, guardFingerprint,
                    expectedTargetFingerprint: guardTargetFingerprint);
                var requestWords = DeviceEventProtocol.Request(deviceEventId.Value, resultCode);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var result = await DeviceEventProtocol.ConfirmDetailedAsync(
                        queue,
                        station,
                        deviceEventId.Value,
                        resultCode,
                        timeout.Token,
                        PlcQueuePriority.High,
                        guard,
                        actor: $"collector:{station.Code}",
                        connectionFingerprint: fingerprint,
                        stationId: station.Id,
                        stationCode: station.Code,
                        brand: connection.Brand,
                        recordKey: recordKey,
                        purpose: PlcWritePurpose.ConditionalConfirmation,
                        targetFingerprint: targetFingerprint).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                        throw new OperationCanceledException(cancellationToken);
                    if (result.Ok)
                        return new WriteBackOutcome(result.Kind == DeviceConfirmationOutcomeKind.Rejected ? 0 : 1, true, null, ConfirmationKind: result.Kind);
                    var attempts = result.Kind == DeviceConfirmationOutcomeKind.Rejected ? 0 : 1;
                    var error = result.Error ?? "PLC未返回对应原事件及结果的持久确认回执";
                    var conflict = result.Kind is DeviceConfirmationOutcomeKind.EventChanged or DeviceConfirmationOutcomeKind.Rejected
                                   || (result.Kind == DeviceConfirmationOutcomeKind.AckMismatch && result.AckPresent);
                    return new WriteBackOutcome(
                        attempts,
                        false,
                        error,
                        DeviceResultUnknown: result.Kind == DeviceConfirmationOutcomeKind.ResultUnknown,
                        ConfirmationKind: result.Kind,
                        RequestEvidence: DeviceEventProtocol.DescribeWords(result.RequestWords),
                        ReadbackEvidence: result.AckWords is null ? null : DeviceEventProtocol.DescribeWords(result.AckWords),
                        Rejected: result.Kind == DeviceConfirmationOutcomeKind.Rejected,
                        DeviceStateConflict: conflict);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return UnknownResult(requestWords, null);
                }
                catch (Exception ex)
                {
                    var timeoutHit = timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                    if (timeoutHit)
                        return UnknownResult(requestWords, null, ex.Message);
                    return new WriteBackOutcome(1, false, ex.Message,
                        ConfirmationKind: DeviceConfirmationOutcomeKind.DeviceWriteFailed,
                        RequestEvidence: DeviceEventProtocol.DescribeWords(requestWords));
                }
            }

            if (!queue.Driver.TryParseAddress(station.TriggerAddress, out var address))
            {
                _logger.LogError("工站 {Station} 触发地址无法解析: {Address}", station.Code, station.TriggerAddress);
                return new WriteBackOutcome(0, false, "触发地址无法解析");
            }

            if (address.IsBit)
            {
                _logger.LogError("工站 {Station} 触发地址是位地址，响应码无法写回: {Address}", station.Code, station.TriggerAddress);
                return new WriteBackOutcome(0, false, "触发地址是位地址");
            }

            var words = ValueCodec.EncodeInt16(resultCode);
            var legacyGuard = _writeGuards.GetOrCreate(
                connection, station, PlcWritePurpose.ResultConfirmation, guardFingerprint,
                expectedTargetFingerprint: guardTargetFingerprint);
            var writeRequest = new PlcWriteRequest(
                Actor: $"collector:{station.Code}",
                ConnectionName: connection.Name,
                Address: station.TriggerAddress,
                Words: words,
                EventId: null,
                Reason: "采集结果确认",
                RecordKey: recordKey,
                Purpose: PlcWritePurpose.ResultConfirmation,
                ConnectionFingerprint: fingerprint,
                StationId: station.Id,
                StationCode: station.Code,
                Brand: connection.Brand,
                TargetFingerprint: targetFingerprint);
            var executor = new PlcWriteExecutor(legacyGuard);
            ushort[]? readBackWords = null;
            using var legacyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            legacyTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                // A lost acknowledgement can mean the write took effect on the old part. Never resend
                // a result code: a later trigger may belong to a different event even on the same pallet.
                // 生产结果确认直接影响追溯与下料放行，使用高优先级，避免被普通轮询或心跳压住。
                var execution = await executor.ExecuteAsync(
                    writeRequest,
                    ct => queue.WriteWordsAsync(address, words, PlcQueuePriority.High, ct),
                    readBack: async ct =>
                    {
                        readBackWords = await queue.ReadWordsAsync(address, 1, PlcQueuePriority.High, ct).ConfigureAwait(false);
                        return readBackWords;
                    },
                    stateCheck: async ct =>
                    {
                        try
                        {
                            var current = await queue.ReadWordsAsync(address, 1, PlcQueuePriority.High, ct).ConfigureAwait(false);
                            return current.Length > 0 && unchecked((short)current[0]) == station.TriggerValue;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception)
                        {
                            // 读取阶段已失败时保留既有“仍尝试一次回写”的路径；若写入也不确定，
                            // 后续读回失败会进入人工核对，不会自动重写。
                            return true;
                        }
                    },
                    cancellationToken: legacyTimeout.Token).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                if (execution.Success)
                    return new WriteBackOutcome(1, true, null);

                if (!execution.Validation.Allowed)
                {
                    var rejectedError = $"写入被拒绝（结果确认）：{execution.Error}；原请求=[{DeviceEventProtocol.DescribeWords(words)}]";
                    _logger.LogError("工站 {Station} {Error}", station.Code, rejectedError);
                    return new WriteBackOutcome(
                        0,
                        false,
                        rejectedError,
                        RequestEvidence: DeviceEventProtocol.DescribeWords(words),
                        ReadbackEvidence: readBackWords is null ? null : DeviceEventProtocol.DescribeWords(readBackWords),
                        Rejected: true,
                        DeviceStateConflict: true);
                }

                if (!execution.Executed && !execution.WriteAttempted)
                {
                    var blocked = $"{execution.Error ?? "写入前状态检查未通过"}（触发位已变化，旧设备无法证明仍是原件）；保持人工核对";
                    _logger.LogError("工站 {Station} {Error}", station.Code, blocked);
                    return new WriteBackOutcome(
                        0,
                        false,
                        blocked,
                        RequestEvidence: DeviceEventProtocol.DescribeWords(words),
                        ReadbackEvidence: readBackWords is null ? null : DeviceEventProtocol.DescribeWords(readBackWords),
                        DeviceStateConflict: true);
                }

                var readBackText = readBackWords is null ? "未取得" : DeviceEventProtocol.DescribeWords(readBackWords);
                var error = execution.Error ?? "单次写入后读回不一致；为避免覆盖新事件，不自动重写";
                if (!error.Contains("设备结果未知", StringComparison.Ordinal))
                    error = $"设备结果未知：{error}";
                if (!error.Contains("原请求", StringComparison.Ordinal))
                    error = $"{error}；原请求=[{DeviceEventProtocol.DescribeWords(words)}]；读回=[{readBackText}]";
                if (!error.Contains("不自动重写", StringComparison.Ordinal))
                    error = $"{error}；为避免覆盖新事件，不自动重写";
                _logger.LogError("工站 {Station} 响应码单次写入/核对失败；不自动重写：{Error}", station.Code, error);
                return new WriteBackOutcome(
                    1,
                    false,
                    error,
                    DeviceResultUnknown: true,
                    ConfirmationKind: DeviceConfirmationOutcomeKind.ResultUnknown,
                    RequestEvidence: DeviceEventProtocol.DescribeWords(words),
                    ReadbackEvidence: readBackWords is null ? null : DeviceEventProtocol.DescribeWords(readBackWords),
                    DeviceStateConflict: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return UnknownResult(words, readBackWords);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "工站 {Station} 响应码单次写入/核对失败；不自动重写", station.Code);
                return new WriteBackOutcome(
                    1,
                    false,
                    $"{ex.Message}；不自动重写",
                    RequestEvidence: DeviceEventProtocol.DescribeWords(words),
                    ReadbackEvidence: readBackWords is null ? null : DeviceEventProtocol.DescribeWords(readBackWords));
            }
        }
        finally
        {
            CollectMetrics.RecordStage(
                CollectMetrics.StageDeviceConfirm,
                deviceConfirmSw,
                station.Code,
                connection.Id.ToString());
        }
    }

    private static WriteBackOutcome UnknownResult(IReadOnlyList<ushort> requestWords, IReadOnlyList<ushort>? readBackWords, string? detail = null)
    {
        var requestText = DeviceEventProtocol.DescribeWords(requestWords);
        var readBackText = readBackWords is null ? "未取得" : DeviceEventProtocol.DescribeWords(readBackWords);
        var error = $"设备结果未知：确认超时或响应丢失{(string.IsNullOrWhiteSpace(detail) ? "" : $"（{detail}）")}；原请求=[{requestText}]；读回=[{readBackText}]";
        return new WriteBackOutcome(
            1,
            false,
            error,
            DeviceResultUnknown: true,
            ConfirmationKind: DeviceConfirmationOutcomeKind.ResultUnknown,
            RequestEvidence: requestText,
            ReadbackEvidence: readBackText,
            DeviceStateConflict: true);
    }

    private static string BuildManualReviewReason(WriteBackOutcome writeBack, long? deviceEventId)
    {
        var parts = new List<string>();
        if (writeBack.ConfirmationKind == DeviceConfirmationOutcomeKind.EventChanged)
            parts.Add("设备事件号已变化，停止旧请求");
        else if (writeBack.Rejected)
            parts.Add("写入被策略拒绝");
        else if (writeBack.ConfirmationKind == DeviceConfirmationOutcomeKind.AckMismatch)
            parts.Add("设备回执码不一致");
        else if (deviceEventId is null)
            parts.Add("设备事件身份未知，禁止自动重写");
        else if (writeBack.DeviceResultUnknown)
            parts.Add("设备结果未知");
        else
            parts.Add("设备事件身份未知，禁止自动重写");
        if (writeBack.DeviceResultUnknown && deviceEventId is null)
            parts.Add("设备结果未知");
        if (!string.IsNullOrWhiteSpace(writeBack.RequestEvidence))
            parts.Add($"原请求=[{writeBack.RequestEvidence}]");
        if (!string.IsNullOrWhiteSpace(writeBack.ReadbackEvidence))
            parts.Add($"读回=[{writeBack.ReadbackEvidence}]");
        if (!string.IsNullOrWhiteSpace(writeBack.Error))
            parts.Add(writeBack.Error!);
        return string.Join("；", parts);
    }

    private void SetStatus(
        Station station,
        StationRuntimeState state,
        string? pallet,
        string? serial,
        short? code,
        Judgement judgement,
        string? error,
        int? durationMs,
        IReadOnlyList<StationLiveTag>? tags = null,
        IReadOnlyList<StationLiveCurve>? curves = null,
        string? monthKey = null,
        long? recordId = null,
        int? writeBackAttempts = null,
        bool? writeBackOk = null)
    {
        var previous = _status.Stations.FirstOrDefault(x => x.StationId == station.Id);
        var completed = code is not null;
        var completedAt = completed ? DateTime.Now : previous?.LastCompleteTime;
        _status.UpsertStation(new StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            Sequence = station.Sequence,
            State = state,
            LastPalletCode = pallet ?? previous?.LastPalletCode,
            LastSerialNo = serial ?? previous?.LastSerialNo,
            LastResultCode = code ?? previous?.LastResultCode,
            LastJudgement = judgement != Judgement.None ? judgement : previous?.LastJudgement ?? Judgement.None,
            LastCompleteTime = completedAt,
            LastPieceGap = PieceGap(previous?.LastCompleteTime, completedAt, completed, previous?.LastPieceGap),
            LastDurationMs = durationMs ?? previous?.LastDurationMs,
            LastError = error,
            LastMonthKey = monthKey ?? previous?.LastMonthKey,
            LastRecordId = recordId is > 0 ? recordId : previous?.LastRecordId,
            // 开跑时（Busy 那次调用）不传，于是沿用上一件的回写结果：
            // 采集途中把"上次回写重试 3 次"抹成 0，等于让人以为链路一直很健康。
            LastWriteBackAttempts = writeBackAttempts ?? previous?.LastWriteBackAttempts ?? 0,
            LastWriteBackOk = writeBackOk ?? previous?.LastWriteBackOk ?? false,
            LastTags = tags ?? previous?.LastTags ?? [],
            LastCurves = curves ?? previous?.LastCurves ?? []
        });
    }

    /// <summary>这一件完成时刻减去上一件。没完成、或还没有上一件时，沿用上次的间隔。</summary>
    private static TimeSpan? PieceGap(DateTime? previousComplete, DateTime? completedAt, bool completed, TimeSpan? previousGap)
    {
        if (!completed || previousComplete is not DateTime prior || completedAt is not DateTime now || now <= prior)
        {
            return previousGap;
        }

        return now - prior;
    }

    private static CollectOutcome Live(
        Station station,
        CollectRecord record,
        IReadOnlyList<CurvePayloadWrite>? curves = null,
        string? monthKey = null,
        short? confirmationResultCode = null,
        bool spooled = false,
        CollectDuplicateMatch? duplicate = null)
        => new()
        {
            Record = record,
            Tags = MapTags(station, record.TagValues),
            Curves = MapCurves(curves),
            MonthKey = monthKey ?? PersistenceMonth(record.TriggerTime),
            ConfirmationResultCode = confirmationResultCode,
            Spooled = spooled,
            Duplicate = duplicate
        };

    private static IReadOnlyList<StationLiveTag> MapTags(Station station, IEnumerable<TagValue>? values)
    {
        if (values is null)
        {
            return [];
        }

        var units = station.Tags.ToDictionary(t => t.Id, t => t.Unit);
        return values.Select(v => new StationLiveTag
        {
            Name = v.TagName,
            Display = v.TextValue ?? v.NumericValue?.ToString("0.###") ?? "-",
            Unit = units.GetValueOrDefault(v.TagId),
            NumericValue = v.NumericValue,
            TextValue = v.TextValue,
            LowerLimit = v.LowerLimit,
            UpperLimit = v.UpperLimit,
            WarningLowerLimit = v.WarningLowerLimit,
            WarningUpperLimit = v.WarningUpperLimit,
            OutOfLimit = v.IsOutOfLimit,
            Warning = v.IsWarning
        }).ToList();
    }

    private static IReadOnlyList<StationLiveCurve> MapCurves(IReadOnlyList<CurvePayloadWrite>? writes)
    {
        if (writes is null || writes.Count == 0)
        {
            return [];
        }

        return writes.Select(write =>
        {
            var y = write.Payload.Series.FirstOrDefault(s => s.Role == SeriesRole.Y)
                    ?? write.Payload.Series.FirstOrDefault();
            return new StationLiveCurve
            {
                Name = write.Record.CurveName,
                // 跨记录稳定的曲线标识：卡片曲线标签按它保持选中态（曲线定义 Id + 产品位）。
                Key = $"{write.Record.CurveDefinitionId}:{write.Record.PositionIndex}",
                // 无效浮点保留在原始曲线文件用于追溯，但不能进入实时 JSON 状态，
                // 否则 SignalR 序列化会失败且看板也无法绘制可信曲线。
                Values = y is not null && y.Values.All(float.IsFinite) ? y.Values.ToArray() : [],
                Judgement = write.Judgement,
                JudgementReason = write.JudgementReason
            };
        }).ToList();
    }

    private sealed class PlcAcquisition
    {
        public bool PalletValid { get; init; }
        public string PalletCode { get; init; } = "";
        public string? Error { get; init; }
        public FrozenSelection? Frozen { get; init; }
        public Station? Station { get; init; }
        public PlcConnection? Connection { get; init; }
        public StationAcquisitionPlan? Plan { get; init; }
        public ushort[][]? Buffers { get; init; }

        public static PlcAcquisition Invalid(string palletCode, string error)
            => new() { PalletValid = false, PalletCode = palletCode, Error = error };

        public static PlcAcquisition Valid(
            string palletCode,
            FrozenSelection frozen,
            Station station,
            PlcConnection connection,
            StationAcquisitionPlan plan,
            ushort[][] buffers)
            => new()
            {
                PalletValid = true,
                PalletCode = palletCode,
                Frozen = frozen,
                Station = station,
                Connection = connection,
                Plan = plan,
                Buffers = buffers
            };
    }

    /// <summary>采集过程中的留证捕获容器：随流水线推进逐步填充，失败时一次性快照成 <see cref="CollectFailureEvidence"/>。</summary>
    private sealed class EvidenceCapture
    {
        public ushort[][]? PlcBuffers { get; set; }
        public string? FileArchivePath { get; set; }
        public long? FileArchiveSize { get; set; }
        public uint? FileArchiveCrc { get; set; }
        public bool EnteredSpool { get; set; }
        public bool EnteredMemoryHold { get; set; }
        public string? PalletCode { get; set; }
    }

    private sealed class CollectOutcome
    {
        public required CollectRecord Record { get; init; }
        public IReadOnlyList<StationLiveTag> Tags { get; init; } = [];
        public IReadOnlyList<StationLiveCurve> Curves { get; init; } = [];
        public string MonthKey { get; init; } = "";
        public short? ConfirmationResultCode { get; init; }
        public bool Spooled { get; init; }
        public CollectDuplicateMatch? Duplicate { get; init; }
    }

    private static string PersistenceMonth(DateTime time) => time.ToString("yyyyMM");

    /// <summary>本次判定所用的型号编码；未选择型号时为空串。</summary>
    private static string RecipeCode(AppConfigurationSnapshot config) => config.ActiveRecipe?.Code ?? "";

}
