using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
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
    short? ConfirmationResultCode = null);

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

    /// <summary>落库前的采集结果码（spool 降级会把记录结果码改成 DatabaseWriteFailed，确认码保持原值）。</summary>
    public required short ConfirmationResultCode { get; init; }

    public bool NeedsMesIntent { get; init; }
}

public enum CollectCommitKind
{
    /// <summary>月库已提交。</summary>
    Committed = 0,

    /// <summary>月库未提交，原始请求已转存本地 spool 待补传。</summary>
    Spooled = 1
}

/// <summary>阶段 10「写入运行库」的产物，携带是否已提交、索引阶段回执与待补偿的索引失败。</summary>
public sealed class CollectCommitOutcome
{
    public required CollectCommitKind Kind { get; init; }
    public required PersistedCollect Result { get; init; }
    public required CollectSaveRequest Request { get; init; }
    public CollectCommitReceipt? Receipt { get; init; }
    public PostCommitStateUpdateException? IndexFailure { get; init; }

    public bool CommittedToDatabase => Kind == CollectCommitKind.Committed;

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
}

/// <summary>会话、落库、补传和 MES 出站。判定结果已经算完。</summary>
public sealed class CollectSessionCoordinator
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger _logger;

    public CollectSessionCoordinator(IServiceScopeFactory scopeFactory, ILogger logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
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
        long? deviceEventId = null)
    {
        var plan = await BuildRecordPlanAsync(
            station, config, palletCode, triggerTime, sw, source, assessment, baseline, cancellationToken,
            confirmationStation, confirmationConnection, sessionDefinition, deviceEventId).ConfigureAwait(false);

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
        long? deviceEventId = null)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
        var serials = scope.ServiceProvider.GetRequiredService<ISerialNumberGenerator>();
        var writer = scope.ServiceProvider.GetRequiredService<ICollectWriter>();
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

        var completeTime = DateTime.Now;
        var configurationRevisionId = (sessionDefinition ?? config).ConfigurationRevisionId;
        ShiftWindow.Normalize(config.Settings.ShiftStartHour, config.Settings.ShiftLengthHours, out var shiftStartHour, out var shiftLengthHours);
        var businessZone = BusinessTimeZone.Local;
        var triggerStamp = businessZone.StampFromLocal(triggerTime, shiftStartHour, shiftLengthHours);
        var completeStamp = businessZone.StampFromLocal(completeTime, shiftStartHour, shiftLengthHours);
        var siteId = SiteIdentity.Current;
        var collectionAttemptId = Guid.NewGuid().ToString("N");

        if (station.IsFirstStation)
        {
            var existing = await sessions.FindByPalletAsync(palletCode, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                await writer.MarkSessionAbnormalAsync(existing.MonthKey, existing.SessionId, completeTime, cancellationToken)
                    .ConfigureAwait(false);
                await sessions.RemoveByPalletAsync(palletCode, cancellationToken).ConfigureAwait(false);
                await NoteSupersededAsync(scope.ServiceProvider, palletCode, existing, cancellationToken).ConfigureAwait(false);
            }

            serialNo = await serials.NextAsync(triggerTime, cancellationToken).ConfigureAwait(false);
            monthKey = PersistenceMonth(triggerTime);
            upsertSession = new PalletSession
            {
                SerialNo = serialNo,
                PalletCode = palletCode,
                StartTime = triggerTime,
                StartTimeUtc = triggerStamp.UtcDateTime,
                BusinessTimeZoneId = triggerStamp.TimeZoneId,
                ShiftCode = triggerStamp.ShiftCode,
                UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes,
                DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes,
                Status = SessionStatus.Open,
                RecipeSnapshot = SessionRecipe.Snapshot(
                    config,
                    baseline,
                    triggerStamp.Utc)
            };
            active = new ActiveSessionIndex
            {
                PalletCode = palletCode,
                SerialNo = serialNo,
                MonthKey = monthKey,
                StartTime = triggerTime,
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
                serialNo = $"ORPHAN-{triggerTime:yyyyMMddHHmmssfff}-{station.Id}-{Guid.NewGuid().ToString("N")[..6]}";
                monthKey = PersistenceMonth(triggerTime);
                upsertSession = new PalletSession
                {
                    SerialNo = serialNo,
                    PalletCode = palletCode,
                    StartTime = triggerTime,
                    StartTimeUtc = triggerStamp.UtcDateTime,
                    BusinessTimeZoneId = triggerStamp.TimeZoneId,
                    ShiftCode = triggerStamp.ShiftCode,
                    UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes,
                    DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes,
                    Status = SessionStatus.Abnormal
                };
                active = new ActiveSessionIndex
                {
                    PalletCode = palletCode,
                    SerialNo = serialNo,
                    MonthKey = monthKey,
                    StartTime = triggerTime
                };
            }
            else
            {
                serialNo = existing.SerialNo;
                monthKey = existing.MonthKey;
                existingSessionId = existing.SessionId;
                frozenRecipe = existing.RecipeCode;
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

        var recordJudgement = LimitEvaluator.Combine(assessment.Products.Where(p => p.Occupied).Select(p => p.Judgement));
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
            result = ResultCodes.QualityRejected;
        }

        var record = new CollectRecord
        {
            PalletSessionId = existingSessionId,
            SerialNo = serialNo,
            PalletCode = palletCode,
            StationId = station.Id,
            StationCode = station.Code,
            TriggerTime = triggerTime,
            TriggerTimeUtc = triggerStamp.UtcDateTime,
            CompleteTime = completeTime,
            CompleteTimeUtc = completeStamp.UtcDateTime,
            BusinessTimeZoneId = triggerStamp.TimeZoneId,
            ShiftCode = triggerStamp.ShiftCode,
            UtcOffsetMinutes = triggerStamp.UtcOffsetMinutes,
            DstAdjustmentMinutes = triggerStamp.DstAdjustmentMinutes,
            SiteId = siteId,
            DeviceEventId = deviceEventId,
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

        var confirming = confirmationStation ?? station;
        var targetConfig = sessionDefinition ?? config;
        var targetConnection = confirmationConnection
            ?? targetConfig.PlcConnections.FirstOrDefault(x => x.Id == confirming.PlcConnectionId)
            ?? config.PlcConnections.FirstOrDefault(x => x.Id == confirming.PlcConnectionId);
        var confirmationFingerprint = targetConnection is { } exactPlc
            ? ConfirmationTargetFingerprint.Of(exactPlc)
            : null;

        // 稳定事件身份：站点编号 + 设备编号 + 事件号 + 采集批次（优先设备侧事件号，缺失时用本地触发批次）。
        var palletIdentity = CollectEventIdentity.NormalizePallet(palletCode);
        var deviceTargetFingerprint = DeviceTargetFingerprint.Of(targetConnection, confirming);
        var eventIdentity = deviceEventId is { } stableDeviceEventId
            ? CollectEventIdentity.ForDeviceEvent(
                palletCode, station.Id, confirming.PlcConnectionId, stableDeviceEventId, serialNo,
                siteId: siteId,
                triggerTimeUtc: triggerStamp.Utc,
                configurationRevisionId: configurationRevisionId,
                collectionAttemptId: collectionAttemptId)
            : CollectEventIdentity.ForLocalBatch(
                palletCode, station.Id, confirming.PlcConnectionId, triggerTime, serialNo,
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
            triggerTime);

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
                rejects)
        };
    }

    private static DateTimeOffset UtcOf(DateTime? utc)
        => utc is { } value
            ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc))
            : DateTimeOffset.UtcNow;

    private static void PublishCommittedEvents(IDomainEventPublisher? publisher, CollectRecordPlan plan, CollectRecord record)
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
            SessionTrace = plan.SessionTrace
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
        using var pieceScope = BeginPieceScope(save.Record.SerialNo);
        var publisher = scope.ServiceProvider.GetService<IDomainEventPublisher>();
        var result = new PersistedCollect(save.Record, save.Curves, save.MonthKey, plan.ConfirmationResultCode);
        try
        {
            if (writer is ICollectStagedWriter staged)
            {
                var receipt = await staged.CommitRecordAsync(save, cancellationToken).ConfigureAwait(false);
                if (!receipt.Duplicate)
                {
                    PublishCommittedEvents(publisher, plan, save.Record);
                }

                return CollectCommitOutcome.Committed(result, save, receipt);
            }

            await writer.SaveAsync(save, cancellationToken).ConfigureAwait(false);
            PublishCommittedEvents(publisher, plan, save.Record);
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
                PersistencePendingMetrics.Record("collect_request", "held_memory");
                _logger.LogError(spoolError, "工站 {Station} 月库与 spool 持久化均失败（{Serial}）", plan.Station.Code, save.Record.SerialNo);
                throw new CollectPersistenceUnavailableException(save, new AggregateException(ex, spoolError));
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
        using var pieceScope = BeginPieceScope(outcome.Result.Record.SerialNo);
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
            PersistencePendingMetrics.Record("session_index", "held_memory");
            _logger.LogError(spoolError, "工站 {Station} 月库提交后修复及 spool 持久化均失败（{Serial}）",
                outcome.Request.Record.StationCode, outcome.Result.Record.SerialNo);
            throw new CollectPersistenceUnavailableException(outcome.Request, new AggregateException(cause, spoolError));
        }
    }

    private IDisposable BeginPieceScope(string serialNo)
        => _logger.BeginScope(new Dictionary<string, object>
        {
            [CollectionLogScope.Serial] = serialNo
        }) ?? NoopDisposable.Instance;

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
                    DateTime.Now,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "托盘 {Pallet} 被下一件盖掉，报警没能记下", palletCode);
        }
    }

    private static string PersistenceMonth(DateTime time) => time.ToString("yyyyMM");

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }
}
