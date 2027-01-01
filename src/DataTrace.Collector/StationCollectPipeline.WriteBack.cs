using DataTrace.Application.Configuration;
using DataTrace.Application.Alarms;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain;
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
            evidenceCapture.PlcPlan = plan;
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
                evidenceCapture.PlcPlan = historical;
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
            evidenceCapture.EnteredSpool = commit.Kind is CollectCommitKind.Spooled or CollectCommitKind.EmergencyCached;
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
            commit.Result.ConfirmationResultCode,
            spooled: commit.Kind is CollectCommitKind.Spooled or CollectCommitKind.EmergencyCached);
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

            var plcAck = HandshakeAck.PlcValue(connection, resultCode);
            var words = ValueCodec.EncodeInt16(plcAck);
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
}
