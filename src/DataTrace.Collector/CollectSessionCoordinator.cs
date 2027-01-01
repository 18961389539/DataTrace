using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Application.Traceability;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Events;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

public sealed record PersistedCollect(
    CollectRecord Record,
    IReadOnlyList<CurvePayloadWrite> Curves,
    string MonthKey,
    short? ConfirmationResultCode = null,
    CollectDuplicateMatch? Duplicate = null);

/// <summary>
/// 重复设备事件命中已提交记录后的结果：返回原月库键、记录 ID、流水、结果码与确认状态；
/// 托盘/配方/关键载荷与本次不一致时标记冲突并阻止自动确认。
/// </summary>
public sealed record CollectDuplicateMatch(
    string OriginalMonthKey,
    long RecordId,
    string SerialNo,
    short ResultCode,
    Judgement Judgement,
    string PalletCode,
    string RecipeCode,
    bool Confirmed,
    string ConfirmationStatus,
    bool Conflict,
    string? ConflictReason,
    string? DifferenceSummary);

public sealed class CollectPersistenceUnavailableException : IOException
{
    public CollectPersistenceUnavailableException(CollectSaveRequest request, Exception innerException)
        : base("月库和本地 spool 均未能持久化本次采集", innerException) => Request = request;

    public CollectSaveRequest Request { get; }
}

/// <summary>
/// 阶段 8「生成记录」的产物：已解析会话与流水号、已算好结果码与确认目标，尚未写库。
/// </summary>
public sealed class CollectRecordPlan
{
    public required Station Station { get; init; }
    public required AppConfigurationSnapshot Config { get; init; }
    public required string MonthKey { get; init; }
    public required CollectRecord Record { get; init; }
    public required IReadOnlyList<CurvePayloadWrite> Curves { get; init; }
    public PalletSession? UpsertSession { get; init; }
    public bool CloseSession { get; init; }
    public ActiveSessionIndex? ActiveSession { get; init; }
    public bool RemoveActiveSession { get; init; }
    public long? ConfigurationRevisionId { get; init; }
    public int? ConfirmationPlcConnectionId { get; init; }
    public string? ConfirmationTriggerAddress { get; init; }
    public short? ConfirmationTriggerValue { get; init; }
    public string? ConfirmationConnectionFingerprint { get; init; }
    public long? ConfirmationDeviceEventId { get; init; }
    public string? ConfirmationEventIdAddress { get; init; }
    public string? ConfirmationRequestAddress { get; init; }
    public string? ConfirmationAckAddress { get; init; }

    /// <summary>会话级事件身份/触发值/确认值/设备目标指纹更新（与记录同事务落库）。</summary>
    public SessionEventTrace? SessionTrace { get; init; }
    public string? EventIdentity { get; init; }

    /// <summary>首站替换旧会话的恢复意图（提交后由索引阶段/对账器执行，提交前不改旧索引）。</summary>
    public SessionReplacement? SessionReplacement { get; init; }

    /// <summary>早查到已提交的重复设备事件时非空：不再分配流水、不改会话、不写库/不生成新 MES 意图。</summary>
    public CollectDuplicateMatch? Duplicate { get; init; }

    /// <summary>落库前的采集结果码（spool 降级会把记录结果码改成 DatabaseWriteFailed，确认码保持原值）。</summary>
    public required short ConfirmationResultCode { get; init; }

    public bool NeedsMesIntent { get; init; }
}

public enum CollectCommitKind
{
    /// <summary>月库已提交。</summary>
    Committed = 0,

    /// <summary>月库未提交，原始请求已转存本地 spool 待补传。</summary>
    Spooled = 1,

    /// <summary>重复设备事件：未写新记录，返回已提交的原记录。</summary>
    Duplicate = 2,

    /// <summary>月库与本地 spool 均失败，原始请求已写入预分配应急缓存（独立磁盘/备用网络存储）。</summary>
    EmergencyCached = 3
}

/// <summary>阶段 10「写入运行库」的产物，携带是否已提交、索引阶段回执与待补偿的索引失败。</summary>
public sealed class CollectCommitOutcome
{
    public required CollectCommitKind Kind { get; init; }
    public required PersistedCollect Result { get; init; }
    public required CollectSaveRequest Request { get; init; }
    public CollectCommitReceipt? Receipt { get; init; }
    public PostCommitStateUpdateException? IndexFailure { get; init; }
    public CollectDuplicateMatch? Duplicate { get; init; }

    public bool CommittedToDatabase => Kind == CollectCommitKind.Committed;

    public bool IsEmergencyCached => Kind == CollectCommitKind.EmergencyCached;

    public EmergencyCacheSaveResult? EmergencySave { get; init; }

    public static CollectCommitOutcome Committed(
        PersistedCollect result,
        CollectSaveRequest request,
        CollectCommitReceipt? receipt,
        PostCommitStateUpdateException? indexFailure = null)
        => new()
        {
            Kind = CollectCommitKind.Committed,
            Result = result,
            Request = request,
            Receipt = receipt,
            IndexFailure = indexFailure
        };

    public static CollectCommitOutcome Spooled(PersistedCollect result, CollectSaveRequest request)
        => new()
        {
            Kind = CollectCommitKind.Spooled,
            Result = result,
            Request = request
        };

    public static CollectCommitOutcome EmergencyCached(
        PersistedCollect result,
        CollectSaveRequest request,
        EmergencyCacheSaveResult emergencySave)
        => new()
        {
            Kind = CollectCommitKind.EmergencyCached,
            Result = result,
            Request = request,
            EmergencySave = emergencySave
        };

    public static CollectCommitOutcome DuplicateOutcome(
        PersistedCollect result,
        CollectSaveRequest request,
        CollectDuplicateMatch duplicate,
        CollectCommitReceipt? receipt = null)
        => new()
        {
            Kind = CollectCommitKind.Duplicate,
            Result = result,
            Request = request,
            Receipt = receipt,
            Duplicate = duplicate
        };
}

/// <summary>会话、落库、补传和 MES 出站。判定结果已经算完。</summary>
public sealed class CollectSessionCoordinator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    public CollectSessionCoordinator(
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public Task<PersistedCollect> PersistAsync(
        Station station,
        AppConfigurationSnapshot config,
        string palletCode,
        DateTime triggerTime,
        Stopwatch sw,
        FileSourceRead? source,
        CollectAssessment assessment,
        CancellationToken cancellationToken)
        => PersistAsync(station, config, palletCode, triggerTime, sw, source, assessment, null, cancellationToken);

    /// <summary>
    /// 非分阶段调用入口（旧调用方与单元测试）：内部按阶段顺序串联
    /// 生成记录 → 生成 MES 意图 → 写入运行库 → 写入会话索引（含补偿）。
    /// </summary>
    public async Task<PersistedCollect> PersistAsync(
        Station station,
        AppConfigurationSnapshot config,
        string palletCode,
        DateTime triggerTime,
        Stopwatch sw,
        FileSourceRead? source,
        CollectAssessment assessment,
        CurveBaselineSnapshot? baseline,
        CancellationToken cancellationToken,
        Station? confirmationStation = null,
        PlcConnection? confirmationConnection = null,
        AppConfigurationSnapshot? sessionDefinition = null,
        long? deviceEventId = null,
        DateTime? plcClockWallTime = null)
    {
        var plan = await BuildRecordPlanAsync(
            station, config, palletCode, triggerTime, sw, source, assessment, baseline, cancellationToken,
            confirmationStation, confirmationConnection, sessionDefinition, deviceEventId, plcClockWallTime).ConfigureAwait(false);

        if (plan.Duplicate is { } duplicate)
        {
            return new PersistedCollect(
                plan.Record,
                [],
                plan.MonthKey,
                duplicate.ResultCode,
                duplicate);
        }

        MesOutboxIntent? mesOutbox = null;
        if (plan.NeedsMesIntent)
        {
            mesOutbox = await BuildMesIntentAsync(plan, cancellationToken).ConfigureAwait(false);
        }

        var save = AssembleRequest(plan, mesOutbox);
        var outcome = await CommitRecordStageAsync(plan, save, cancellationToken).ConfigureAwait(false);
        if (outcome.CommittedToDatabase)
        {
            try
            {
                await CompleteSessionIndexStageAsync(outcome, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                await CompensateSessionIndexAsync(outcome, ex, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return outcome.Result;
    }

    /// <summary>阶段 8：解析在制会话/跳站、分配流水号、生成记录与结果码（不写库）。</summary>
    public async Task<CollectRecordPlan> BuildRecordPlanAsync(
        Station station,
        AppConfigurationSnapshot config,
        string palletCode,
        DateTime triggerTime,
        Stopwatch sw,
        FileSourceRead? source,
        CollectAssessment assessment,
        CurveBaselineSnapshot? baseline,
        CancellationToken cancellationToken,
        Station? confirmationStation = null,
        PlcConnection? confirmationConnection = null,
        AppConfigurationSnapshot? sessionDefinition = null,
        long? deviceEventId = null,
        DateTime? plcClockWallTime = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
        var serials = scope.ServiceProvider.GetRequiredService<ISerialNumberGenerator>();
        var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();

        string serialNo;
        string monthKey;
        PalletSession? upsertSession = null;
        ActiveSessionIndex? active = null;
        long existingSessionId = 0;
        var close = false;
        var removeActive = false;
        var processAbnormal = false;
        string? processError = null;
        string? frozenRecipe = null;
        int? workOrderId = null;
        string? workOrderCode = null;
        string? workOrderModel = null;
        string? workOrderRecipeCode = null;
        DateTime? workOrderBoundAt = null;

        var serverNowUtc = _clock.GetUtcNow().UtcDateTime;
        var configurationRevisionId = (sessionDefinition ?? config).ConfigurationRevisionId;
        ShiftWindow.Normalize(config.Settings.ShiftStartHour, config.Settings.ShiftLengthHours, out var shiftStartHour, out var shiftLengthHours);
        // 固定产线业务时区：已确认则始终按配置换算，不再随宿主时区漂移；未确认时继承旧安装环境时区。
        var legacyZone = scope.ServiceProvider.GetService<IBusinessTimeZoneProvider>()?.Current;
        var businessZone = BusinessTimeZone.Resolve(config.Settings.BusinessTimeZoneId, legacyZone);
        var triggerStamp = businessZone.StampFromClock(triggerTime, shiftStartHour, shiftLengthHours);
        var completeStamp = businessZone.StampFromUtc(new DateTimeOffset(serverNowUtc, TimeSpan.Zero), shiftStartHour, shiftLengthHours);
        DateTime? plcClockTimeUtc = plcClockWallTime is { } plcWall
            ? new PlcWallClock(plcWall).ToUtc(businessZone).UtcDateTime
            : null;
        var triggerTimeSource = plcClockTimeUtc.HasValue ? TimeSource.PlcClock : TimeSource.ServerUtc;
        // 持久化统一纯 UTC；业务墙钟仅用于流水号日期前缀与月库分库键。
        var businessTriggerTime = triggerStamp.Local;
        var triggerUtc = triggerStamp.UtcDateTime;
        var completeUtc = completeStamp.UtcDateTime;
        var siteId = SiteIdentity.Current;
        var collectionAttemptId = Guid.NewGuid().ToString("N");

        var confirming = confirmationStation ?? station;
        var targetConfig = sessionDefinition ?? config;
        var targetConnection = confirmationConnection
            ?? targetConfig.PlcConnections.FirstOrDefault(x => x.Id == confirming.PlcConnectionId)
            ?? config.PlcConnections.FirstOrDefault(x => x.Id == confirming.PlcConnectionId);
        var confirmationFingerprint = targetConnection is { } exactPlc
            ? ConfirmationTargetFingerprint.Of(exactPlc)
            : null;
        var deviceTargetFingerprint = DeviceTargetFingerprint.Of(targetConnection, confirming);

        SessionReplacement? sessionReplacement = null;
        string? deviceBatch = null;
        if (deviceEventId is { } stableEventId)
        {
            // 有稳定设备事件号：在分配流水、改会话之前先按 站点+设备+设备批次+工站+事件号 跨月查重。
            var resolution = await ResolveDeviceEventAsync(
                query, siteId, confirming.PlcConnectionId, station.Id, deviceTargetFingerprint,
                stableEventId, cancellationToken).ConfigureAwait(false);
            deviceBatch = resolution.DeviceBatch;
            if (resolution.Duplicate is { } located)
            {
                var duplicate = await CreateDuplicateMatchAsync(
                    scope.ServiceProvider, query, located, palletCode, station, config, targetConfig,
                    assessment, stableEventId, deviceBatch, cancellationToken).ConfigureAwait(false);
                return new CollectRecordPlan
                {
                    Station = station,
                    Config = config,
                    MonthKey = located.MonthKey,
                    Record = located.Record,
                    Curves = [],
                    Duplicate = duplicate,
                    ConfigurationRevisionId = configurationRevisionId,
                    ConfirmationPlcConnectionId = confirming.PlcConnectionId,
                    ConfirmationTriggerAddress = confirming.TriggerAddress,
                    ConfirmationTriggerValue = confirming.TriggerValue,
                    ConfirmationConnectionFingerprint = confirmationFingerprint,
                    ConfirmationDeviceEventId = stableEventId,
                    ConfirmationEventIdAddress = confirming.EventIdAddress,
                    ConfirmationRequestAddress = confirming.ConfirmationRequestAddress,
                    ConfirmationAckAddress = confirming.ConfirmationAckAddress,
                    EventIdentity = located.Record.EventIdentity,
                    ConfirmationResultCode = located.Record.ResultCode
                };
            }
        }

        if (station.IsFirstStation)
        {
            var existing = await sessions.FindByPalletAsync(palletCode, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                // 旧会话与新索引保持原状直到新记录提交；提交后由替换意图标异常并切换索引。
                sessionReplacement = new SessionReplacement(
                    existing.MonthKey,
                    existing.SessionId,
                    existing.SerialNo,
                    palletCode);
            }

            serialNo = await serials.NextAsync(businessTriggerTime, cancellationToken).ConfigureAwait(false);
            monthKey = businessZone.MonthKey(triggerStamp.Utc);
            // 精确绑定：首站锁定当前工单稳定标识与快照；台账模式或未选工单保持为空。
            var workOrderReader = scope.ServiceProvider.GetService<ICurrentWorkOrderReader>();
            if (workOrderReader is not null)
            {
                var binding = await workOrderReader.GetCurrentExactAsync(cancellationToken).ConfigureAwait(false);
                if (binding is not null)
                {
                    workOrderId = binding.WorkOrderId;
                    workOrderCode = binding.WorkOrderCode;
                    workOrderModel = binding.Model;
                    workOrderRecipeCode = binding.RecipeCode;
                    workOrderBoundAt = triggerUtc;
                }
            }

            upsertSession = new PalletSession
            {
                SerialNo = serialNo,
                PalletCode = palletCode,
                StartTime = triggerUtc,
                StartTimeUtc = triggerUtc,
                StartTimeSource = triggerTimeSource,
                BusinessTimeZoneId = triggerStamp.TimeZoneId,
                ShiftCode = triggerStamp.ShiftCode,
                UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes,
                DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes,
                Status = SessionStatus.Open,
                WorkOrderId = workOrderId,
                WorkOrderCodeSnapshot = workOrderCode,
                WorkOrderModelSnapshot = workOrderModel,
                WorkOrderRecipeCodeSnapshot = workOrderRecipeCode,
                WorkOrderBoundAt = workOrderBoundAt,
                RecipeSnapshot = SessionRecipe.Snapshot(
                    config,
                    baseline,
                    triggerStamp.Utc),
                RouteSnapshot = BuildRouteSnapshot(config)
            };
            active = new ActiveSessionIndex
            {
                PalletCode = palletCode,
                SerialNo = serialNo,
                MonthKey = monthKey,
                StartTime = triggerUtc,
                RecipeCode = config.ActiveRecipe?.Code ?? "",
                // 首站固化当时的判定依据：全线启用点位的生效限值（默认 + 型号覆盖解析结果）
                // 加型号身份。没选型号也是一套明确的冻结状态，中途选型/改限值都不影响已开件。
                RecipeSnapshot = upsertSession.RecipeSnapshot
            };
        }
        else
        {
            var existing = await sessions.FindByPalletAsync(palletCode, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                processAbnormal = true;
                processError = "未找到在制托盘会话（可能跳站）";
                // 孤儿流水号必须自带唯一性：SerialNo 有唯一索引，多个孤儿托盘同秒触发
                // 若只有秒级时间戳，第二条会撞库失败且重试永远撞同一个号，
                // 还可能阻塞随后正常件的会话落库。毫秒 + 工站 + 随机段三重区分，
                // ORPHAN 前缀保留给查询/展示的异常标识语义。
                serialNo = $"ORPHAN-{businessTriggerTime:yyyyMMddHHmmssfff}-{station.Id}-{Guid.NewGuid().ToString("N")[..6]}";
                monthKey = businessZone.MonthKey(triggerStamp.Utc);
                upsertSession = new PalletSession
                {
                    SerialNo = serialNo,
                    PalletCode = palletCode,
                    StartTime = triggerUtc,
                    StartTimeUtc = triggerUtc,
                    StartTimeSource = triggerTimeSource,
                    BusinessTimeZoneId = triggerStamp.TimeZoneId,
                    ShiftCode = triggerStamp.ShiftCode,
                    UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes,
                    DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes,
                    Status = SessionStatus.Abnormal,
                    RouteSnapshot = BuildRouteSnapshot(config)
                };
                active = new ActiveSessionIndex
                {
                    PalletCode = palletCode,
                    SerialNo = serialNo,
                    MonthKey = monthKey,
                    StartTime = triggerUtc
                };
            }
            else
            {
                serialNo = existing.SerialNo;
                monthKey = existing.MonthKey;
                existingSessionId = existing.SessionId;
                frozenRecipe = existing.RecipeCode;
                // 后续站沿用首站锁定的工单快照，绝不按当前工单重新绑定。
                var boundSession = await query.GetSessionAsync(existing.MonthKey, existing.SessionId, cancellationToken)
                    .ConfigureAwait(false);
                if (boundSession is not null)
                {
                    workOrderId = boundSession.WorkOrderId;
                    workOrderCode = boundSession.WorkOrderCodeSnapshot;
                    workOrderModel = boundSession.WorkOrderModelSnapshot;
                    workOrderRecipeCode = boundSession.WorkOrderRecipeCodeSnapshot;
                    workOrderBoundAt = boundSession.WorkOrderBoundAt;
                }
                active = new ActiveSessionIndex
                {
                    PalletCode = existing.PalletCode,
                    SerialNo = existing.SerialNo,
                    SessionId = existing.SessionId,
                    MonthKey = existing.MonthKey,
                    StartTime = existing.StartTime,
                    RecipeCode = SessionRecipe.RecordCodeForSession(existing.RecipeCode, existing.RecipeSnapshot, config.ActiveRecipe),
                    RecipeSnapshot = existing.RecipeSnapshot
                };
                var previous = (sessionDefinition ?? config).Stations
                    .Where(s => s.Enabled && s.Sequence < station.Sequence)
                    .Select(s => s.Id)
                    .ToList();
                if (previous.Count > 0)
                {
                    var history = await query.GetSessionRecordsAsync(existing.MonthKey, existing.SessionId, cancellationToken)
                        .ConfigureAwait(false);
                    var visited = history.Select(h => h.StationId).ToHashSet();
                    if (previous.Any(id => !visited.Contains(id)))
                    {
                        processAbnormal = true;
                        processError = "检测到跳站";
                    }
                }
            }
        }

        if (station.IsLastStation)
        {
            close = true;
            removeActive = true;
        }

        var occupiedProducts = assessment.Products.Where(p => p.Occupied).ToList();
        var recordJudgement = LimitEvaluator.Combine(occupiedProducts.Select(p => p.Judgement));
        short result = ResultCodes.Success;
        if (assessment.ValidationError)
        {
            result = ResultCodes.DataValidationFailed;
            recordJudgement = Judgement.Ng;
        }
        else if (processAbnormal)
        {
            result = ResultCodes.ProcessAbnormal;
            recordJudgement = Judgement.Ng;
        }
        else if (assessment.QualityRejected || recordJudgement == Judgement.Ng)
        {
            // 多穴位线部分 NG 仍放行托盘；只有在位件全部 NG 才回写质量不合格。
            var anyOk = occupiedProducts.Any(p => p.Judgement == Judgement.Ok);
            result = station.PositionCount > 1 && anyOk
                ? ResultCodes.Success
                : ResultCodes.QualityRejected;
        }

        await AssignPieceSerialsAsync(
            query, assessment.Products, station, palletCode, serialNo, businessTriggerTime,
            existingSessionId, monthKey, cancellationToken).ConfigureAwait(false);

        var record = new CollectRecord
        {
            PalletSessionId = existingSessionId,
            SerialNo = serialNo,
            PalletCode = palletCode,
            StationId = station.Id,
            StationCode = station.Code,
            TriggerTime = triggerUtc,
            TriggerTimeUtc = triggerUtc,
            CompleteTime = completeUtc,
            CompleteTimeUtc = completeUtc,
            TriggerTimeSource = triggerTimeSource,
            PlcClockTimeUtc = plcClockTimeUtc,
            ServerTimeUtc = serverNowUtc,
            BusinessTimeZoneId = triggerStamp.TimeZoneId,
            ShiftCode = triggerStamp.ShiftCode,
            UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes,
            DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes,
            SiteId = siteId,
            DeviceEventId = deviceEventId,
            DeviceId = deviceEventId is null ? null : confirming.PlcConnectionId,
            DeviceBatch = deviceBatch,
            CollectionAttemptId = collectionAttemptId,
            // Stopwatch 基于单调时钟（Stopwatch.GetTimestamp），不受系统时钟回拨/NTP 调整影响。
            DurationMs = (int)Math.Min(int.MaxValue, Math.Max(0, sw.ElapsedMilliseconds)),
            ResultCode = result,
            Judgement = recordJudgement,
            ErrorMessage = assessment.ValidationMessage ?? processError,
            RecipeCode = station.IsFirstStation
                ? SessionRecipe.RecordCode(true, frozenRecipe, config.ActiveRecipe)
                : SessionRecipe.RecordCodeForSession(frozenRecipe, active?.RecipeSnapshot, config.ActiveRecipe),
            ArchivePath = source?.ArchivePath ?? "",
            ArchiveFileSize = source?.ArchiveSize ?? 0,
            ArchiveCrc32 = source?.ArchiveCrc ?? 0,
            WorkOrderId = workOrderId,
            WorkOrderCodeSnapshot = workOrderCode,
            WorkOrderModelSnapshot = workOrderModel,
            WorkOrderRecipeCodeSnapshot = workOrderRecipeCode,
            WorkOrderBoundAt = workOrderBoundAt,
            ExplanationJson = assessment.Explanations.Count == 0
                ? null
                : RuleExplanation.SerializeList(assessment.Explanations),
            Products = assessment.Products,
            TagValues = assessment.TagValues
        };
        if (active is not null)
        {
            active.RecipeCode = record.RecipeCode;
            active.LastStationId = station.Id;
            active.LastStationCode = station.Code;
            active.LastActivityAt = record.CompleteTime;
        }

        // 稳定事件身份：站点编号 + 设备编号 + 事件号 + 采集批次（优先设备侧事件号，缺失时用本地触发批次）。
        var palletIdentity = CollectEventIdentity.NormalizePallet(palletCode);
        var eventIdentity = deviceEventId is { } stableDeviceEventId
            ? CollectEventIdentity.ForDeviceEvent(
                palletCode, station.Id, confirming.PlcConnectionId, stableDeviceEventId, serialNo,
                siteId: siteId,
                triggerTimeUtc: triggerStamp.Utc,
                configurationRevisionId: configurationRevisionId,
                collectionAttemptId: collectionAttemptId,
                deviceBatch: deviceBatch)
            : CollectEventIdentity.ForLocalBatch(
                palletCode, station.Id, confirming.PlcConnectionId, businessTriggerTime, serialNo,
                siteId: siteId,
                configurationRevisionId: configurationRevisionId,
                collectionAttemptId: collectionAttemptId);
        var eventIdentityText = eventIdentity.Format();
        record.EventIdentity = eventIdentityText;

        if (upsertSession is not null)
        {
            upsertSession.PalletIdentity = palletIdentity;
            upsertSession.EventIdentity = eventIdentityText;
            upsertSession.TriggerValue = confirming.TriggerValue;
            upsertSession.AckValue = result;
            upsertSession.DeviceTargetFingerprint = deviceTargetFingerprint;
            if (upsertSession.StartTimeUtc is null)
            {
                upsertSession.StartTimeUtc = triggerStamp.UtcDateTime;
                upsertSession.BusinessTimeZoneId = triggerStamp.TimeZoneId;
                upsertSession.ShiftCode = triggerStamp.ShiftCode;
                upsertSession.UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes;
                upsertSession.DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes;
            }
        }

        var sessionTrace = new SessionEventTrace(
            existingSessionId > 0 ? existingSessionId : 0,
            palletIdentity,
            eventIdentityText,
            confirming.TriggerValue,
            result,
            deviceTargetFingerprint,
            businessTriggerTime);

        return new CollectRecordPlan
        {
            Station = station,
            Config = config,
            MonthKey = monthKey,
            Record = record,
            Curves = assessment.Curves,
            UpsertSession = upsertSession,
            CloseSession = close,
            ActiveSession = active,
            RemoveActiveSession = removeActive,
            ConfigurationRevisionId = configurationRevisionId,
            ConfirmationPlcConnectionId = confirming.PlcConnectionId,
            ConfirmationTriggerAddress = confirming.TriggerAddress,
            ConfirmationTriggerValue = confirming.TriggerValue,
            ConfirmationConnectionFingerprint = confirmationFingerprint,
            ConfirmationDeviceEventId = deviceEventId,
            ConfirmationEventIdAddress = confirming.EventIdAddress,
            ConfirmationRequestAddress = confirming.ConfirmationRequestAddress,
            ConfirmationAckAddress = confirming.ConfirmationAckAddress,
            SessionTrace = sessionTrace,
            EventIdentity = eventIdentityText,
            SessionReplacement = sessionReplacement,
            ConfirmationResultCode = result,
            NeedsMesIntent = station.IsLastStation
                && config.Settings.MesEnabled
                && result is ResultCodes.Success or ResultCodes.QualityRejected
        };
    }

    /// <summary>阶段 9：仅末站且满足条件时生成 MES 出站意图（带稳定 EventId，随运行库事务原子提交）。</summary>
    public async Task<MesOutboxIntent> BuildMesIntentAsync(CollectRecordPlan plan, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
        var record = plan.Record;
        var rejects = await RejectsAsync(query, plan.MonthKey, record, cancellationToken).ConfigureAwait(false);
        return new MesOutboxIntent
        {
            // 稳定事件号：同一件/同一事件的 MES 意图在重试、补传、并发创建中保持同一 EventId，
            // 由数据库唯一索引保证只创建一条 Outbox 记录。
            EventId = StableMesEventId(record),
            MonthKey = plan.MonthKey,
            PalletSessionId = record.PalletSessionId,
            SerialNo = record.SerialNo,
            PalletCode = record.PalletCode,
            CreatedAt = record.CompleteTime,
            PayloadJson = MesPayload.Build(
                record.SerialNo,
                record.PalletCode,
                plan.Station.Code,
                record.RecipeCode,
                record.Judgement.ToString(),
                record.CompleteTime,
                rejects,
                record.WorkOrderId,
                record.WorkOrderCodeSnapshot,
                record.WorkOrderModelSnapshot,
                record.WorkOrderBoundAt)
        };
    }

    private DateTimeOffset UtcOf(DateTime? utc)
        => utc is { } value
            ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
            : _clock.GetUtcNow();

    private void PublishCommittedEvents(IDomainEventPublisher? publisher, CollectRecordPlan plan, CollectRecord record)
    {
        if (publisher is null)
        {
            return;
        }

        var occurred = UtcOf(record.CompleteTimeUtc);
        publisher.TryPublish(new PalletEnteredStationEvent
        {
            OccurredAtUtc = occurred,
            SiteId = record.SiteId,
            Actor = "collector",
            SerialNo = record.SerialNo,
            PalletCode = record.PalletCode,
            StationId = record.StationId,
            StationCode = record.StationCode,
            RecipeCode = record.RecipeCode,
            EventIdentity = record.EventIdentity,
            ConfigurationRevisionId = plan.ConfigurationRevisionId
        });
        publisher.TryPublish(new PalletLeftStationEvent
        {
            OccurredAtUtc = occurred,
            SiteId = record.SiteId,
            Actor = "collector",
            SerialNo = record.SerialNo,
            PalletCode = record.PalletCode,
            StationId = record.StationId,
            StationCode = record.StationCode,
            ResultCode = record.ResultCode,
            Judgement = record.Judgement,
            DurationMs = record.DurationMs,
            EventIdentity = record.EventIdentity,
            ConfigurationRevisionId = plan.ConfigurationRevisionId
        });
        if (CollectionOutcomeRules.IsSucceeded(record.ResultCode))
        {
            publisher.TryPublish(new CollectionSucceededEvent
            {
                OccurredAtUtc = occurred,
                SiteId = record.SiteId,
                Actor = "collector",
                RecordId = record.Id,
                SerialNo = record.SerialNo,
                PalletCode = record.PalletCode,
                StationId = record.StationId,
                StationCode = record.StationCode,
                ResultCode = record.ResultCode,
                Judgement = record.Judgement,
                EventIdentity = record.EventIdentity,
                ConfigurationRevisionId = plan.ConfigurationRevisionId
            });
        }
        else
        {
            publisher.TryPublish(new CollectionFailedEvent
            {
                OccurredAtUtc = occurred,
                SiteId = record.SiteId,
                Actor = "collector",
                RecordId = record.Id > 0 ? record.Id : null,
                SerialNo = record.SerialNo,
                PalletCode = record.PalletCode,
                StationId = record.StationId,
                StationCode = record.StationCode,
                ResultCode = record.ResultCode,
                ErrorMessage = record.ErrorMessage,
                EventIdentity = record.EventIdentity,
                ConfigurationRevisionId = plan.ConfigurationRevisionId
            });
        }
    }

    private static string StableMesEventId(CollectRecord record)
    {
        var source = !string.IsNullOrWhiteSpace(record.EventIdentity)
            ? record.EventIdentity
            : $"{record.SerialNo}|{record.PalletCode}|{record.StationId}|{record.TriggerTime:O}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return "mes-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    /// <summary>按计划组装最终落库请求（可挂上 MES 意图）。</summary>
    public static CollectSaveRequest AssembleRequest(CollectRecordPlan plan, MesOutboxIntent? mesOutbox)
        => new()
        {
            MonthKey = plan.MonthKey,
            UpsertSession = plan.UpsertSession,
            CloseSession = plan.CloseSession,
            Record = plan.Record,
            Curves = plan.Curves,
            MesOutbox = mesOutbox,
            ConfigurationRevisionId = plan.ConfigurationRevisionId,
            ActiveSession = plan.ActiveSession,
            RemoveActiveSession = plan.RemoveActiveSession,
            ConfirmationPlcConnectionId = plan.ConfirmationPlcConnectionId,
            ConfirmationTriggerAddress = plan.ConfirmationTriggerAddress,
            ConfirmationTriggerValue = plan.ConfirmationTriggerValue,
            ConfirmationConnectionFingerprint = plan.ConfirmationConnectionFingerprint,
            ConfirmationDeviceEventId = plan.ConfirmationDeviceEventId,
            ConfirmationEventIdAddress = plan.ConfirmationEventIdAddress,
            ConfirmationRequestAddress = plan.ConfirmationRequestAddress,
            ConfirmationAckAddress = plan.ConfirmationAckAddress,
            SessionTrace = plan.SessionTrace,
            SessionReplacement = plan.SessionReplacement
        };

    /// <summary>
    /// 阶段 10：提交月库事务。支持分阶段写入器时只做提交、索引更新留给阶段 11；
    /// 否则回退到 <see cref="ICollectWriter.SaveAsync"/> 一步完成（提交后索引失败转交阶段 11 补偿）。
    /// 提交失败按既有策略转存 spool；spool 也失败抛出 <see cref="CollectPersistenceUnavailableException"/>。
    /// </summary>
    public async Task<CollectCommitOutcome> CommitRecordStageAsync(
        CollectRecordPlan plan,
        CollectSaveRequest save,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        using var pieceScope = BeginPieceScope(
            save.Record.SerialNo,
            save.Record.PalletCode,
            save.Record.StationCode,
            save.Record.DeviceEventId,
            save.MesOutbox?.EventId);
        var publisher = scope.ServiceProvider.GetService<IDomainEventPublisher>();
        var result = new PersistedCollect(save.Record, save.Curves, save.MonthKey, plan.ConfirmationResultCode, plan.Duplicate);
        if (plan.Duplicate is { } plannedDuplicate)
        {
            return CollectCommitOutcome.DuplicateOutcome(
                new PersistedCollect(plan.Record, [], plan.MonthKey, plannedDuplicate.ResultCode, plannedDuplicate),
                save,
                plannedDuplicate);
        }

        try
        {
            if (writer is ICollectStagedWriter staged)
            {
                var receipt = await staged.CommitRecordAsync(save, cancellationToken).ConfigureAwait(false);
                if (receipt.Duplicate)
                {
                    // 并发竞争被数据库唯一约束拦住：返回原记录与原确认状态，绝不用本次重算结果去确认。
                    var existing = receipt.ExistingRecord;
                    var located = existing is null
                        ? null
                        : new LocatedCollectRecord(receipt.ExistingMonthKey ?? save.MonthKey, existing);
                    if (located is not null)
                    {
                        var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
                        var duplicate = await CreateDuplicateMatchFromRecordAsync(
                            scope.ServiceProvider, query, located, save.Record, plan.Station, plan.Config,
                            plan.ConfirmationDeviceEventId ?? 0, save.Record.DeviceBatch, cancellationToken)
                            .ConfigureAwait(false);
                        var original = new PersistedCollect(
                            existing!,
                            [],
                            located.MonthKey,
                            existing!.ResultCode,
                            duplicate);
                        return CollectCommitOutcome.DuplicateOutcome(original, save, duplicate, receipt);
                    }

                    var fallback = new CollectDuplicateMatch(
                        receipt.ExistingMonthKey ?? save.MonthKey,
                        receipt.ExistingRecordId ?? 0,
                        receipt.ExistingSerialNo ?? save.Record.SerialNo,
                        receipt.ExistingResultCode ?? save.Record.ResultCode,
                        receipt.ExistingJudgement ?? save.Record.Judgement,
                        save.Record.PalletCode,
                        save.Record.RecipeCode,
                        receipt.ExistingConfirmed,
                        receipt.ExistingConfirmationStatus ?? "待确认",
                        Conflict: true,
                        ConflictReason: "并发重复事件未能读取原记录内容，已阻止自动确认",
                        DifferenceSummary: null);
                    var fallbackResult = new PersistedCollect(
                        save.Record, [], fallback.OriginalMonthKey, fallback.ResultCode, fallback);
                    return CollectCommitOutcome.DuplicateOutcome(fallbackResult, save, fallback, receipt);
                }

                PublishCommittedEvents(publisher, plan, save.Record);
                if (plan.SessionReplacement is { } replacement)
                {
                    await NoteSupersededAsync(scope.ServiceProvider, save.Record.PalletCode, replacement, cancellationToken)
                        .ConfigureAwait(false);
                }

                await RecordCollectSideEffectsAsync(scope.ServiceProvider, plan, save, cancellationToken)
                    .ConfigureAwait(false);
                return CollectCommitOutcome.Committed(result, save, receipt);
            }

            await writer.SaveAsync(save, cancellationToken).ConfigureAwait(false);
            PublishCommittedEvents(publisher, plan, save.Record);
            if (plan.SessionReplacement is { } fallbackReplacement)
            {
                await NoteSupersededAsync(scope.ServiceProvider, save.Record.PalletCode, fallbackReplacement, cancellationToken)
                    .ConfigureAwait(false);
            }

            await RecordCollectSideEffectsAsync(scope.ServiceProvider, plan, save, cancellationToken)
                .ConfigureAwait(false);
            return CollectCommitOutcome.Committed(result, save, receipt: null);
        }
        catch (PostCommitStateUpdateException ex)
        {
            // 月库已提交，仅提交后索引更新失败：交给会话索引阶段/补偿处理，不改写记录结果码。
            return CollectCommitOutcome.Committed(result, save, receipt: null, indexFailure: ex);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "工站 {Station} 写库失败（{Serial}），转入本地缓存", plan.Station.Code, save.Record.SerialNo);
            string spoolFile;
            try
            {
                var spool = scope.ServiceProvider.GetRequiredService<ISpoolStore>();
                // 文件名同时记进日志：补传那边只有文件名，"写库失败"与"补传成功/失败"这两行
                // 除了它再没有别的共同字段，事后想对上只能靠时间戳。
                spoolFile = await spool.SaveAsync(save, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception spoolError) when (spoolError is not OperationCanceledException)
            {
                var emergency = await TrySaveEmergencyAsync(scope.ServiceProvider, save, "collect_request", cancellationToken)
                    .ConfigureAwait(false);
                if (emergency.Result is { } emergencySave)
                {
                    save.RequiresManualReviewOnPersistence = true;
                    PersistencePendingMetrics.Record("collect_request", "emergency_cached");
                    _logger.LogCritical(
                        spoolError,
                        "工站 {Station} 月库与本地 spool 均失败（双重存储故障），原始请求已写入应急缓存（层 {Tier}，文件 {EmergencyId}，流水 {Serial}）",
                        plan.Station.Code, emergencySave.Tier, emergencySave.Id, save.Record.SerialNo);
                    await RaiseDualStorageFailureAlarmAsync(
                        scope.ServiceProvider, save, plan.Station.Code, emergencySave.Tier, emergencySave.Id)
                        .ConfigureAwait(false);
                    save.Record.ResultCode = ResultCodes.DatabaseWriteFailed;
                    save.Record.ErrorMessage = ex.Message;
                    publisher.TryPublish(new CollectionFailedEvent
                    {
                        OccurredAtUtc = UtcOf(save.Record.CompleteTimeUtc),
                        SiteId = save.Record.SiteId,
                        Actor = "collector",
                        RecordId = save.Record.Id > 0 ? save.Record.Id : null,
                        SerialNo = save.Record.SerialNo,
                        PalletCode = save.Record.PalletCode,
                        StationId = save.Record.StationId,
                        StationCode = save.Record.StationCode,
                        ResultCode = ResultCodes.DatabaseWriteFailed,
                        ErrorMessage = ex.Message,
                        EventIdentity = save.Record.EventIdentity,
                        ConfigurationRevisionId = plan.ConfigurationRevisionId
                    });
                    return CollectCommitOutcome.EmergencyCached(
                        new PersistedCollect(save.Record, save.Curves, save.MonthKey, plan.ConfirmationResultCode),
                        save,
                        emergencySave);
                }

                PersistencePendingMetrics.Record("collect_request", "held_memory");
                _logger.LogError(spoolError, "工站 {Station} 月库与 spool 持久化均失败（{Serial}）", plan.Station.Code, save.Record.SerialNo);
                var failure = emergency.Error is null
                    ? new AggregateException(ex, spoolError)
                    : new AggregateException(ex, spoolError, emergency.Error);
                throw new CollectPersistenceUnavailableException(save, failure);
            }

            PersistencePendingMetrics.Record("collect_request", "spooled");
            _logger.LogWarning("已转存本地缓存 {SpoolFile}（{Serial}），补传循环会重试", spoolFile, save.Record.SerialNo);
            save.Record.ResultCode = ResultCodes.DatabaseWriteFailed;
            save.Record.ErrorMessage = ex.Message;
            publisher.TryPublish(new CollectionFailedEvent
            {
                OccurredAtUtc = UtcOf(save.Record.CompleteTimeUtc),
                SiteId = save.Record.SiteId,
                Actor = "collector",
                RecordId = save.Record.Id > 0 ? save.Record.Id : null,
                SerialNo = save.Record.SerialNo,
                PalletCode = save.Record.PalletCode,
                StationId = save.Record.StationId,
                StationCode = save.Record.StationCode,
                ResultCode = ResultCodes.DatabaseWriteFailed,
                ErrorMessage = ex.Message,
                EventIdentity = save.Record.EventIdentity,
                ConfigurationRevisionId = plan.ConfigurationRevisionId
            });
            return CollectCommitOutcome.Spooled(
                new PersistedCollect(save.Record, save.Curves, save.MonthKey, plan.ConfirmationResultCode),
                save);
        }
    }

    /// <summary>
    /// 阶段 11：提交后在配置库更新在制索引并清理事务内意图。
    /// 旧写入器在上一阶段已同步完成索引更新（无回执、无索引失败）时本方法为空操作。
    /// </summary>
    public async Task CompleteSessionIndexStageAsync(CollectCommitOutcome outcome, CancellationToken cancellationToken)
    {
        if (outcome.Kind == CollectCommitKind.Duplicate)
        {
            return;
        }

        if (outcome.IndexFailure is { } failure)
        {
            throw failure;
        }

        if (outcome.Receipt is not { } receipt)
        {
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        if (writer is not ICollectStagedWriter staged)
        {
            throw new InvalidOperationException("写入器返回了分阶段回执，但当前实例不支持分阶段完成会话索引");
        }

        await staged.CompleteSessionIndexAsync(outcome.Request, receipt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 阶段 11 的补偿：索引更新失败时把已提交请求转存 spool 待补传（与既有行为一致）；
    /// spool 也失败则抛出 <see cref="CollectPersistenceUnavailableException"/> 触发内存保护与人工核对。
    /// </summary>
    public async Task CompensateSessionIndexAsync(
        CollectCommitOutcome outcome,
        Exception cause,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var spool = scope.ServiceProvider.GetRequiredService<ISpoolStore>();
        using var pieceScope = BeginPieceScope(
            outcome.Result.Record.SerialNo,
            outcome.Result.Record.PalletCode,
            outcome.Result.Record.StationCode,
            outcome.Result.Record.DeviceEventId,
            outcome.Request.MesOutbox?.EventId);
        outcome.Request.PostCommitRepairPending = true;
        try
        {
            var spoolFile = await spool.SaveAsync(outcome.Request, cancellationToken).ConfigureAwait(false);
            PersistencePendingMetrics.Record("session_index", "spooled");
            _logger.LogWarning(
                cause,
                "工站 {Station} 记录已入库（{Serial}），会话索引更新失败，已转存 {SpoolFile} 待补传",
                outcome.Request.Record.StationCode,
                outcome.Result.Record.SerialNo,
                spoolFile);
        }
        catch (Exception spoolError) when (spoolError is not OperationCanceledException)
        {
            var emergency = await TrySaveEmergencyAsync(scope.ServiceProvider, outcome.Request, "session_index", cancellationToken)
                .ConfigureAwait(false);
            if (emergency.Result is { } emergencySave)
            {
                PersistencePendingMetrics.Record("session_index", "emergency_cached");
                _logger.LogCritical(
                    spoolError,
                    "工站 {Station} 记录已入库但索引修复转存失败，已写入应急缓存（层 {Tier}，文件 {EmergencyId}，流水 {Serial}）",
                    outcome.Request.Record.StationCode, emergencySave.Tier, emergencySave.Id, outcome.Result.Record.SerialNo);
                await RaiseDualStorageFailureAlarmAsync(
                    scope.ServiceProvider, outcome.Request, outcome.Request.Record.StationCode, emergencySave.Tier, emergencySave.Id)
                    .ConfigureAwait(false);
                return;
            }

            PersistencePendingMetrics.Record("session_index", "held_memory");
            _logger.LogError(spoolError, "工站 {Station} 月库提交后修复及 spool 持久化均失败（{Serial}）",
                outcome.Request.Record.StationCode, outcome.Result.Record.SerialNo);
            var failure = emergency.Error is null
                ? new AggregateException(cause, spoolError)
                : new AggregateException(cause, spoolError, emergency.Error);
            throw new CollectPersistenceUnavailableException(outcome.Request, failure);
        }
    }

    /// <summary>
    /// 三通道落盘：月库与 spool 之后尝试预分配应急缓存（独立磁盘 → 备用网络存储）。
    /// 未配置应急缓存返回 (null, null)，保持原有双持久化失败语义与异常。
    /// </summary>
    private async Task<(EmergencyCacheSaveResult? Result, Exception? Error)> TrySaveEmergencyAsync(
        IServiceProvider services,
        CollectSaveRequest request,
        string stage,
        CancellationToken cancellationToken)
    {
        var emergency = services.GetService<IEmergencyCacheStore>();
        if (emergency is null || !emergency.IsConfigured)
        {
            return (null, null);
        }

        try
        {
            var result = await emergency.SaveAsync(request, cancellationToken).ConfigureAwait(false);
            return (result, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogCritical(ex, "应急缓存写入失败（阶段 {Stage}，流水 {Serial}），全部持久化通道均不可用",
                stage, request.Record.SerialNo);
            return (null, ex);
        }
    }

    private async Task RaiseDualStorageFailureAlarmAsync(
        IServiceProvider services,
        CollectSaveRequest request,
        string stationCode,
        string emergencyTier,
        string emergencyId)
    {
        try
        {
            var incidents = services.GetService<IAlarmIncidents>();
            if (incidents is null)
            {
                return;
            }

            await incidents.RaiseAsync(new LineAlarm(
                $"dual-storage:{request.Record.StationId}",
                LineAlarmKind.DualStorageFailure,
                $"工站 {stationCode} 月库与本地 spool 均失败（双重存储故障），流水 {request.Record.SerialNo} 已转存应急缓存 {emergencyTier}/{emergencyId}；需最高等级处理并人工核对。",
                request.Record.StationId,
                Severity: AlarmSeverity.Critical,
                CollectRecordMonthKey: request.MonthKey,
                CollectRecordId: request.Record.Id > 0 ? request.Record.Id : null),
                _clock.GetUtcNow().UtcDateTime,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogCritical(ex, "工站 {Station} 双重存储故障最高等级报警写入失败", stationCode);
        }
    }

    private IDisposable BeginPieceScope(
        string serialNo,
        string? palletCode = null,
        string? stationCode = null,
        long? deviceEventId = null,
        string? mesMessageId = null)
        => CollectionLogScope.Begin(
            _logger,
            serialNo: serialNo,
            palletCode: palletCode,
            stationCode: stationCode,
            deviceEventId: deviceEventId,
            mesMessageId: mesMessageId);

    /// <summary>
    /// Retry persistence for the exact request captured before a dual-storage failure.
    /// This method never reacquires PLC data and never writes a result code.
    /// </summary>
    public async Task<bool> PersistHeldRequestAsync(CollectSaveRequest request, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var barrier = scope.ServiceProvider.GetRequiredService<IDataMaintenanceBarrier>();
        await using var lease = await barrier.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
        var writer = scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        var spool = scope.ServiceProvider.GetRequiredService<ISpoolStore>();
        var pending = scope.ServiceProvider.GetRequiredService<IPendingWriteBackStore>();

        request.RequiresWriteBack = true;
        request.RequiresManualReviewOnPersistence = true;
        try
        {
            var eventIdentity = request.Record.EventIdentity;
            var alreadyExists = !string.IsNullOrWhiteSpace(eventIdentity)
                ? await query.ExistsByEventIdentityAsync(request.MonthKey, eventIdentity, cancellationToken).ConfigureAwait(false)
                : await query.ExistsCollectAsync(request.MonthKey, request.Record.SerialNo,
                    request.Record.StationId, request.Record.TriggerTime, cancellationToken).ConfigureAwait(false);
            if (alreadyExists)
            {
                if (request.Record.Id <= 0)
                {
                    var existingId = !string.IsNullOrWhiteSpace(eventIdentity)
                        ? await query.FindRecordIdByEventIdentityAsync(request.MonthKey, eventIdentity, cancellationToken).ConfigureAwait(false)
                        : null;
                    existingId ??= await query.FindCollectRecordIdAsync(request.MonthKey, request.Record.SerialNo,
                        request.Record.StationId, request.Record.TriggerTime, cancellationToken).ConfigureAwait(false);
                    request.Record.Id = existingId
                        ?? throw new InvalidOperationException("已检测到采集记录，但无法恢复其数据库 ID；保持保护并等待重试");
                }
                request.PostCommitRepairPending = true;
                await writer.RepairPostCommitStateAsync(request, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await writer.SaveAsync(request, cancellationToken).ConfigureAwait(false);
            }

            await pending.RequireManualReviewByRecordIdAsync(request.MonthKey, request.Record.Id,
                "月库与本地缓存曾同时不可用；设备事件身份未经确认，等待现场人工核对",
                cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (Exception databaseError) when (databaseError is not OperationCanceledException)
        {
            try
            {
                await spool.SaveAsync(request, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception spoolError) when (spoolError is not OperationCanceledException)
            {
                var emergency = await TrySaveEmergencyAsync(scope.ServiceProvider, request, "held_request", cancellationToken)
                    .ConfigureAwait(false);
                if (emergency.Result is { } emergencySave)
                {
                    PersistencePendingMetrics.Record("held_request", "emergency_cached");
                    _logger.LogCritical(
                        spoolError,
                        "原始采集请求持久化重试仍失败，已转存应急缓存（层 {Tier}，文件 {EmergencyId}，流水 {Serial}）；仍需人工核对设备事件身份",
                        emergencySave.Tier, emergencySave.Id, request.Record.SerialNo);
                    await RaiseDualStorageFailureAlarmAsync(
                        scope.ServiceProvider, request, request.Record.StationCode, emergencySave.Tier, emergencySave.Id)
                        .ConfigureAwait(false);
                    return true;
                }

                PersistencePendingMetrics.Record("held_request", "still_held_memory");
                _logger.LogError(new AggregateException(databaseError, spoolError),
                    "原始采集请求持久化重试仍失败，流水 {Serial} 保留在内存保护队列", request.Record.SerialNo);
                return false;
            }
        }
    }

    private static async Task<IReadOnlyList<MesRejectPoint>> RejectsAsync(
        ICollectQuery query,
        string monthKey,
        CollectRecord record,
        CancellationToken cancellationToken)
    {
        try
        {
            if (record.PalletSessionId > 0)
            {
                var history = await query.GetSessionRecordsAsync(monthKey, record.PalletSessionId, cancellationToken)
                    .ConfigureAwait(false);
                if (history.Count > 0)
                {
                    if (!history.Any(item => item.StationId == record.StationId && item.TriggerTime == record.TriggerTime))
                    {
                        history = history.Append(record).ToList();
                    }

                    return MesPayload.FromRecords(history);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 历史读不到时仍把这一站已经算好的判废点送出去。
        }

        return MesPayload.FromRecords([record]);
    }

    private Task NoteSupersededAsync(
        IServiceProvider services,
        string palletCode,
        SessionReplacement replacement,
        CancellationToken cancellationToken)
        => NoteSupersededAsync(
            services,
            palletCode,
            new ActiveSessionIndex
            {
                PalletCode = replacement.PalletCode,
                SerialNo = replacement.OldSerialNo,
                MonthKey = replacement.OldMonthKey,
                SessionId = replacement.OldSessionId
            },
            cancellationToken);

    private async Task NoteSupersededAsync(
        IServiceProvider services,
        string palletCode,
        ActiveSessionIndex abandoned,
        CancellationToken cancellationToken)
    {
        try
        {
            var incidents = services.GetRequiredService<IAlarmIncidents>();
            var serial = string.IsNullOrWhiteSpace(abandoned.SerialNo) ? "（无序列号）" : abandoned.SerialNo.Trim();
            await incidents.RaiseAsync(
                    new LineAlarm(
                        LineAlarmKeys.SessionSuperseded(abandoned.SessionId),
                        LineAlarmKind.SessionSuperseded,
                        $"托盘 {palletCode} 还没走完末站，又从首站进入。上一件 {serial} 已标为异常。"),
                    _clock.GetUtcNow().UtcDateTime,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "托盘 {Pallet} 被下一件盖掉，报警没能记下", palletCode);
        }
    }

    private async Task<CollectDuplicateMatch> CreateDuplicateMatchFromRecordAsync(
        IServiceProvider services,
        ICollectQuery query,
        LocatedCollectRecord located,
        CollectRecord newRecord,
        Station station,
        AppConfigurationSnapshot config,
        long deviceEventId,
        string? deviceBatch,
        CancellationToken cancellationToken)
    {
        var assessment = new CollectAssessment
        {
            TagValues = newRecord.TagValues.ToList(),
            Products = newRecord.Products.ToList(),
            Curves = [],
            ValidationError = newRecord.ResultCode == ResultCodes.DataValidationFailed,
            QualityRejected = newRecord.ResultCode == ResultCodes.QualityRejected
        };
        return await CreateDuplicateMatchAsync(
            services, query, located, newRecord.PalletCode, station, config, config,
            assessment, deviceEventId, deviceBatch, cancellationToken).ConfigureAwait(false);
    }

    private sealed record DeviceEventResolution(string DeviceBatch, LocatedCollectRecord? Duplicate);

    private static async Task<DeviceEventResolution> ResolveDeviceEventAsync(
        ICollectQuery query,
        string siteId,
        int deviceId,
        int stationId,
        string deviceTargetFingerprint,
        long deviceEventId,
        CancellationToken cancellationToken)
    {
        var prefix = deviceTargetFingerprint.Length >= 12
            ? deviceTargetFingerprint[..12].ToLowerInvariant()
            : deviceTargetFingerprint.ToLowerInvariant();
        var baseBatch = $"d{deviceId}-{prefix}";
        var latest = await query.FindLatestDeviceEventAsync(siteId, deviceId, stationId, cancellationToken)
            .ConfigureAwait(false);
        var currentBatch = latest?.DeviceBatch is { Length: > 0 } latestBatch
                           && latestBatch.StartsWith(baseBatch + "-", StringComparison.Ordinal)
            ? latestBatch
            : null;

        if (currentBatch is not null)
        {
            var duplicate = await query.FindDeviceEventRecordAsync(
                siteId, deviceId, currentBatch, stationId, deviceEventId, cancellationToken).ConfigureAwait(false);
            if (duplicate is not null)
            {
                return new DeviceEventResolution(currentBatch, duplicate);
            }

            // 事件号比同批次最近已提交事件还小：设备计数归零/回绕，换可追溯的新批次。
            if (latest!.DeviceEventId is { } lastEventId && deviceEventId < lastEventId)
            {
                return new DeviceEventResolution(NextDeviceBatch(currentBatch), null);
            }

            return new DeviceEventResolution(currentBatch, null);
        }

        var firstBatch = baseBatch + "-b1";
        var existing = await query.FindDeviceEventRecordAsync(
            siteId, deviceId, firstBatch, stationId, deviceEventId, cancellationToken).ConfigureAwait(false);
        return new DeviceEventResolution(firstBatch, existing);
    }

    private static string NextDeviceBatch(string batch)
    {
        var marker = batch.LastIndexOf("-b", StringComparison.Ordinal);
        if (marker >= 0
            && int.TryParse(batch[(marker + 2)..], out var sequence)
            && sequence > 0)
        {
            return $"{batch[..(marker + 2)]}{sequence + 1}";
        }

        return batch + "-b2";
    }

    private async Task<CollectDuplicateMatch> CreateDuplicateMatchAsync(
        IServiceProvider services,
        ICollectQuery query,
        LocatedCollectRecord located,
        string palletCode,
        Station station,
        AppConfigurationSnapshot config,
        AppConfigurationSnapshot targetConfig,
        CollectAssessment assessment,
        long deviceEventId,
        string? deviceBatch,
        CancellationToken cancellationToken)
    {
        var existing = located.Record;
        var conflicts = new List<string>();
        var diffs = new List<string>();

        var originalPallet = (existing.PalletCode ?? "").Trim();
        var currentPallet = (palletCode ?? "").Trim();
        if (!string.Equals(originalPallet, currentPallet, StringComparison.Ordinal))
        {
            conflicts.Add($"托盘码不一致（原 {originalPallet} / 本次 {currentPallet}）");
            diffs.Add($"托盘={originalPallet}->{currentPallet}");
        }

        var currentRecipe = station.IsFirstStation
            ? SessionRecipe.RecordCode(true, null, config.ActiveRecipe)
            : existing.RecipeCode;
        if (!string.Equals(existing.RecipeCode ?? "", currentRecipe ?? "", StringComparison.Ordinal))
        {
            conflicts.Add($"配方不一致（原 {existing.RecipeCode} / 本次 {currentRecipe}）");
            diffs.Add($"配方={existing.RecipeCode}->{currentRecipe}");
        }

        var occupiedNow = assessment.Products.Where(p => p.Occupied).ToList();
        var newJudgement = LimitEvaluator.Combine(occupiedNow.Select(p => p.Judgement));
        short newResult = ResultCodes.Success;
        if (assessment.ValidationError)
        {
            newResult = ResultCodes.DataValidationFailed;
            newJudgement = Judgement.Ng;
        }
        else if (assessment.QualityRejected || newJudgement == Judgement.Ng)
        {
            var anyOk = occupiedNow.Any(p => p.Judgement == Judgement.Ok);
            newResult = station.PositionCount > 1 && anyOk
                ? ResultCodes.Success
                : ResultCodes.QualityRejected;
        }

        if (newResult != existing.ResultCode || newJudgement != existing.Judgement)
        {
            conflicts.Add($"判定不一致（原 {existing.ResultCode}/{existing.Judgement} / 本次 {newResult}/{newJudgement}）");
            diffs.Add($"判定={existing.ResultCode}/{existing.Judgement}->{newResult}/{newJudgement}");
        }

        var existingTags = existing.TagValues.ToDictionary(x => x.TagName, StringComparer.Ordinal);
        var newTags = assessment.TagValues.ToDictionary(x => x.TagName, StringComparer.Ordinal);
        var tagDiffs = new List<string>();
        foreach (var name in existingTags.Keys.Union(newTags.Keys, StringComparer.Ordinal))
        {
            existingTags.TryGetValue(name, out var oldValue);
            newTags.TryGetValue(name, out var newValue);
            if (oldValue is null)
            {
                tagDiffs.Add($"{name}=新增({FormatTagValue(newValue)})");
                continue;
            }

            if (newValue is null)
            {
                tagDiffs.Add($"{name}=缺失(原 {FormatTagValue(oldValue)})");
                continue;
            }

            var same = oldValue.NumericValue is { } oldNum && newValue.NumericValue is { } newNum
                ? Math.Abs(oldNum - newNum) <= 1e-9
                : string.Equals(oldValue.TextValue ?? "", newValue.TextValue ?? "", StringComparison.Ordinal);
            if (!same)
            {
                tagDiffs.Add($"{name}={FormatTagValue(oldValue)}->{FormatTagValue(newValue)}");
            }
        }

        if (tagDiffs.Count > 0)
        {
            var detail = string.Join("、", tagDiffs.Take(8));
            if (tagDiffs.Count > 8) detail += $" 等 {tagDiffs.Count} 项";
            conflicts.Add($"关键测量值不一致：{detail}");
            diffs.AddRange(tagDiffs.Take(8));
        }

        var conflict = conflicts.Count > 0;
        var conflictReason = conflict ? string.Join("；", conflicts) : null;
        var differenceSummary = diffs.Count == 0 ? null : string.Join("；", diffs);

        var pendingStore = services.GetService<IPendingWriteBackStore>();
        var pending = pendingStore is null
            ? null
            : await pendingStore.FindByRecordIdAsync(located.MonthKey, existing.Id, cancellationToken).ConfigureAwait(false);
        bool confirmed;
        string confirmationStatus;
        if (pending is not null)
        {
            confirmed = pending.ConfirmedAt is not null;
            confirmationStatus = pending.ManualReviewRequired
                ? "人工核对"
                : confirmed ? "已确认" : "待确认";
        }
        else
        {
            var session = existing.PalletSessionId > 0
                ? await query.GetSessionAsync(located.MonthKey, existing.PalletSessionId, cancellationToken).ConfigureAwait(false)
                : null;
            confirmed = session?.LastConfirmedAt is not null;
            confirmationStatus = confirmed ? "已确认" : "已确认/无待确认";
        }

        if (conflict)
        {
            var trace = $"重复设备事件冲突：{conflictReason}；保留原记录 {existing.Id}（流水 {existing.SerialNo}，结果码 {existing.ResultCode}，确认状态 {confirmationStatus}），本次设备批次 {deviceBatch} 事件号 {deviceEventId}";
            _logger.LogWarning("工站 {Station} {Trace}", station.Code, trace);
            if (pendingStore is not null)
            {
                try
                {
                    await pendingStore.RequireManualReviewByRecordIdAsync(
                        located.MonthKey, existing.Id, trace, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "重复事件冲突留证失败：记录 {RecordId}", existing.Id);
                }
            }

            try
            {
                var incidents = services.GetService<IAlarmIncidents>();
                if (incidents is not null)
                {
                    await incidents.RaiseAsync(
                        new LineAlarm(
                            LineAlarmKeys.DuplicateEventConflict(located.MonthKey, existing.Id),
                            LineAlarmKind.DuplicateEventConflict,
                            trace,
                            StationId: station.Id,
                            RecipeCode: existing.RecipeCode,
                            DeviceId: deviceBatch,
                            RawValue: differenceSummary,
                            CollectRecordMonthKey: located.MonthKey,
                            CollectRecordId: existing.Id),
                        _clock.GetUtcNow().UtcDateTime,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "重复事件冲突报警记录失败：记录 {RecordId}", existing.Id);
            }
        }
        else
        {
            _logger.LogInformation(
                "工站 {Station} 重复设备事件命中已提交记录 {RecordId}（月库 {MonthKey}，流水 {Serial}，结果码 {ResultCode}，确认状态 {Status}），返回原结果",
                station.Code, existing.Id, located.MonthKey, existing.SerialNo, existing.ResultCode, confirmationStatus);
        }

        return new CollectDuplicateMatch(
            located.MonthKey,
            existing.Id,
            existing.SerialNo,
            existing.ResultCode,
            existing.Judgement,
            existing.PalletCode ?? "",
            existing.RecipeCode ?? "",
            confirmed,
            confirmationStatus,
            conflict,
            conflictReason,
            differenceSummary);
    }

    private static string FormatTagValue(TagValue? value)
    {
        if (value is null) return "∅";
        return value.NumericValue is { } number
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : value.TextValue ?? "";
    }

    private static async Task AssignPieceSerialsAsync(
        ICollectQuery query,
        IReadOnlyList<ProductRecord> products,
        Station station,
        string palletCode,
        string traySerial,
        DateTime businessTriggerTime,
        long existingSessionId,
        string monthKey,
        CancellationToken cancellationToken)
    {
        var previous = new Dictionary<int, string>();
        var serialTime = businessTriggerTime;
        var sessionCavityCount = station.PositionCount;
        if (existingSessionId > 0 && !string.IsNullOrWhiteSpace(monthKey))
        {
            var history = await query.GetSessionRecordsAsync(monthKey, existingSessionId, cancellationToken)
                .ConfigureAwait(false);
            CollectRecord? first = null;
            foreach (var record in history.OrderBy(item => item.TriggerTime).ThenBy(item => item.Id))
            {
                first ??= record;
                foreach (var product in record.Products)
                {
                    if (!string.IsNullOrWhiteSpace(product.SerialNo))
                    {
                        previous.TryAdd(product.PositionIndex, product.SerialNo);
                    }
                }
            }

            if (first is not null)
            {
                var utc = first.TriggerTimeUtc ?? first.TriggerTime;
                serialTime = first.UtcOffsetMinutes is { } offset
                    ? utc.AddMinutes(offset)
                    : utc;
                sessionCavityCount = Math.Max(sessionCavityCount, first.Products.Count);
            }
        }

        var multiPiece = sessionCavityCount > 1 || previous.Count > 1 || station.PositionCount > 1;
        foreach (var product in products)
        {
            if (previous.TryGetValue(product.PositionIndex, out var existingSerial))
            {
                product.SerialNo = existingSerial;
            }
            else if (multiPiece)
            {
                product.SerialNo = CavityLayout.PieceSerial(
                    serialTime, palletCode, product.PositionIndex, Math.Max(station.PositionCount, sessionCavityCount));
            }
            else
            {
                product.SerialNo = traySerial;
            }
        }
    }

    private async Task RecordCollectSideEffectsAsync(
        IServiceProvider services,
        CollectRecordPlan plan,
        CollectSaveRequest save,
        CancellationToken cancellationToken)
    {
        var store = services.GetService<ILineRecordStore>();
        if (store is null)
        {
            return;
        }

        try
        {
            var hits = StationNgStatistics.Detect(save.Record.TagValues);
            if (hits.Count > 0)
            {
                await store.RecordNgHitsAsync(
                        plan.Station.Id,
                        plan.Station.Code,
                        hits,
                        save.Record.CompleteTime,
                        save.Record.PalletCode,
                        save.Record.Products.FirstOrDefault(p => p.Occupied)?.SerialNo ?? save.Record.SerialNo,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var tag in plan.Station.Tags.Where(PlcParameterWatch.ShouldTrack))
            {
                var value = save.Record.TagValues.FirstOrDefault(item => item.TagId == tag.Id);
                if (value is null)
                {
                    continue;
                }

                await store.ObserveParameterAsync(
                        plan.Station.Id,
                        plan.Station.Code,
                        tag.Id,
                        tag.Name,
                        tag.Address,
                        PlcParameterWatch.FormatValue(value.NumericValue, value.TextValue),
                        save.Record.CompleteTime,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "工站 {Station} 采集后汇总履历/NG 失败", plan.Station.Code);
        }
    }

    private static string BuildRouteSnapshot(AppConfigurationSnapshot config)
        => TraceRouteSnapshotJson.Serialize(config.Stations
            .Where(station => station.Enabled)
            .OrderBy(station => station.Sequence)
            .ThenBy(station => station.Id)
            .Select(station => new TraceRouteStation(station.Id, station.Code, station.Name, station.Sequence)));

    private static string PersistenceMonth(DateTime time) => time.ToString("yyyyMM");

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
