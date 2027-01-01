using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Traceability;

/// <summary>工站路线快照（按工艺顺序），用于产品履历与跳站/漏站分析。</summary>
public sealed record TraceRouteStation(int Id, string Code, string Name, int Sequence);

/// <summary>工站序列异常：跳站、漏站、重复过站。</summary>
public sealed record TraceAnomaly(
    TraceAnomalyKind Kind,
    string StationCode,
    string StationName,
    string Description,
    string? MonthKey = null,
    long? SessionId = null);

/// <summary>单个工站在一次会话中的实际状态。</summary>
public enum TraceStationStatus
{
    /// <summary>已过站（只有一次记录）。</summary>
    Visited = 0,

    /// <summary>待过站：会话仍在进行中，该工站尚未到达。</summary>
    Pending = 1,

    /// <summary>跳站：后续工站已有生产记录，本工站没有。</summary>
    Skipped = 2,

    /// <summary>漏站：会话已结束，该工站全程没有生产记录。</summary>
    Missing = 3,

    /// <summary>正常返工：返工/复测导致的重复过站，不算异常。</summary>
    Rework = 4,

    /// <summary>路线外工站：生产时该工站不在当时的路线里（后来新增或才启用）。</summary>
    OutsideRoute = 5,

    /// <summary>无法确认：历史工艺路线无法还原，既不能判漏站也不能判正常。</summary>
    Unconfirmed = 6
}

/// <summary>一次会话的工站路线判定结果。</summary>
public sealed record TraceStationAssessment(
    int StationId,
    string Code,
    string Name,
    int Sequence,
    TraceStationStatus Status,
    int VisitCount,
    string Description);

/// <summary>一次会话的完整路线判定：还原出来的路线 + 逐工站状态 + 异常清单。</summary>
public sealed record TraceRouteAssessment(
    TraceRouteResolution Route,
    IReadOnlyList<TraceStationAssessment> Stations,
    IReadOnlyList<TraceAnomaly> Anomalies);

/// <summary>产品档案里的单个工站路线状态。</summary>
public sealed record ProductStationRouteItem(
    int StationId,
    string Code,
    string Name,
    int Sequence,
    TraceStationStatus Status,
    int VisitCount,
    string Description);

/// <summary>产品档案里的单次会话路线判定（含路线依据）。</summary>
public sealed record ProductSessionRoute(
    string? MonthKey,
    long? SessionId,
    string RouteSourceText,
    bool RouteConfirmed,
    IReadOnlyList<ProductStationRouteItem> Stations,
    IReadOnlyList<TraceAnomaly> Anomalies);

/// <summary>首次合格结果与最终合格结果汇总，附返工次数与原因。</summary>
public sealed record ProductJudgementSummary(
    Judgement FirstPass,
    Judgement Final,
    int ReworkCount,
    int RetestCount,
    IReadOnlyList<string> ReworkReasons,
    string Explanation);

public sealed record ProductBasicInfo(
    string SerialNo,
    string RecipeCode,
    string RecipeName,
    string WorkOrderCode,
    string WorkOrderModel,
    IReadOnlyList<string> PalletCodes,
    DateTime? StartTime,
    DateTime? EndTime,
    int SessionCount,
    int RecordCount,
    string StatusText,
    ProductJudgementSummary Judgement);

public sealed record ProductStationHistoryItem(
    string MonthKey,
    long RecordId,
    long? SessionId,
    int StationId,
    string StationCode,
    string StationName,
    int Sequence,
    DateTime TriggerTime,
    DateTime CompleteTime,
    int DurationMs,
    short ResultCode,
    string ResultText,
    Judgement Judgement,
    string RecipeCode,
    string? ErrorMessage,
    int TagCount,
    int OutOfLimitCount,
    int CurveCount,
    string ReworkPhase = "首轮");

public sealed record ProductMeasurementItem(
    string MonthKey,
    long RecordId,
    long? SessionId,
    string StationCode,
    string StationName,
    DateTime TriggerTime,
    string TagName,
    string? Unit,
    double? NumericValue,
    string? TextValue,
    double? LowerLimit,
    double? UpperLimit,
    bool IsOutOfLimit,
    bool IsWarning,
    string? VerdictSnapshot,
    string? LimitSource,
    string? RuleVersion,
    string? Quality,
    string? QualityReason,
    TagPurpose? Purpose = null)
{
    public string DisplayValue => NumericValue is { } numeric
        ? $"{numeric:0.####}{(string.IsNullOrWhiteSpace(Unit) ? "" : " " + Unit)}"
        : !string.IsNullOrWhiteSpace(TextValue) ? TextValue : "—";

    public string LimitText
    {
        get
        {
            if (LowerLimit is null && UpperLimit is null) return "—";
            var lower = LowerLimit?.ToString("0.####") ?? "-∞";
            var upper = UpperLimit?.ToString("0.####") ?? "+∞";
            return $"{lower} ~ {upper}";
        }
    }
}

public sealed record ProductCurveFeatureItem(
    string SeriesName,
    string Role,
    int PointCount,
    string Summary);

public sealed record ProductCurveItem(
    string MonthKey,
    long RecordId,
    long? SessionId,
    string StationCode,
    string StationName,
    DateTime TriggerTime,
    int CurveDefinitionId,
    string CurveCode,
    string CurveName,
    int PointCount,
    string RelativePath,
    long FileSize,
    IReadOnlyList<ProductCurveFeatureItem> Features);

public sealed record ProductAttachmentItem(
    string MonthKey,
    long RecordId,
    string StationCode,
    string StationName,
    DateTime TriggerTime,
    string Kind,
    string Path,
    long FileSize,
    string Description);

public sealed record ProductAlarmItem(
    long Id,
    string Key,
    string Message,
    AlarmSeverity Severity,
    string StateText,
    DateTime RaisedAt,
    DateTime? LastOccurredAt,
    int OccurrenceCount,
    int? StationId,
    string StationCode,
    string? MonthKey,
    long? RecordId,
    long? QualityIncidentId);

public sealed record ProductQualityIncidentItem(
    long Id,
    string IncidentNumber,
    string Title,
    QualityIncidentStatus Status,
    QualityIncidentSeverity Severity,
    string StationCode,
    string? MonthKey,
    long? RecordId,
    DateTime CreatedAt);

public sealed record MesUploadItem(
    long Id,
    string MonthKey,
    long SessionId,
    string? EventId,
    string SerialNo,
    string PalletCode,
    string StationCode,
    string MessageType,
    MesOutboxStatus Status,
    string StatusText,
    int AttemptCount,
    DateTime CreatedAt,
    DateTime? LastAttemptAt,
    string? LastError,
    string? CustomerReceiptNo);

/// <summary>某条生产记录当时的工艺参数快照（含点位限值/规则版本/配置修订快照）。</summary>
public sealed record ProductProcessSnapshotItem(
    string MonthKey,
    long RecordId,
    long? SessionId,
    string StationCode,
    string StationName,
    DateTime TriggerTime,
    string RecipeCode,
    long? ConfigurationRevisionId,
    string? SessionRecipeSnapshot,
    IReadOnlyList<ProductMeasurementItem> Parameters);

public sealed record EquipmentCalibrationItem(
    TestEquipment Equipment,
    EquipmentCalibrationStatus Status,
    int? DaysUntilDue);

/// <summary>追溯链完整性缺口或异常定位项（可精确到工站、月库、会话、采集记录或绑定事件）。</summary>
public sealed record TraceIntegrityIssue(
    string Category,
    string Severity,
    string StationCode,
    string Reason,
    string? MonthKey = null,
    long? SessionId = null,
    long? RecordId = null,
    long? BindingId = null,
    string? EventIdentity = null);

/// <summary>一物一码追溯链数据完整性量化评分。</summary>
public sealed record ProductTraceIntegrityScore(
    int OverallScore,
    string Grade,
    string CoverageStatement,
    int ExpectedStationCount,
    int CompletedStationCount,
    double RouteCompletionRate,
    int JudgedStationCount,
    IReadOnlyList<string> JudgedStationCodes,
    int CollectOnlyStationCount,
    IReadOnlyList<string> CollectOnlyStationCodes,
    IReadOnlyList<string> MissingStations,
    IReadOnlyList<string> DuplicateStations,
    int ReworkCount,
    int ExpectedAttachmentCount,
    int ActualAttachmentCount,
    double AttachmentCompletenessRate,
    string MesSyncStatus,
    int MesTotalCount,
    int MesSucceededCount,
    int MesFailedCount,
    int MesPendingCount,
    IReadOnlyList<TraceIntegrityIssue> Issues);

/// <summary>一物一码完整产品数字档案。</summary>
public sealed class ProductDigitalDossier
{
    public required string SerialNo { get; init; }
    public required ProductBasicInfo BasicInfo { get; init; }
    public required IReadOnlyList<ProductStationHistoryItem> StationHistory { get; init; }
    public required IReadOnlyList<ProductMeasurementItem> Measurements { get; init; }
    public required IReadOnlyList<ProductCurveItem> Curves { get; init; }
    public required IReadOnlyList<ProductAttachmentItem> Attachments { get; init; }
    public required IReadOnlyList<TraceAnomaly> Anomalies { get; init; }
    public required IReadOnlyList<ProductAlarmItem> Alarms { get; init; }
    public required IReadOnlyList<ProductQualityIncidentItem> QualityIncidents { get; init; }
    public required IReadOnlyList<ProductReworkRecord> ReworkRecords { get; init; }
    public required IReadOnlyList<MesUploadItem> MesUploads { get; init; }
    public required IReadOnlyList<ProductGenealogyBinding> Genealogy { get; init; }
    public required IReadOnlyList<ProductProcessSnapshotItem> ProcessSnapshots { get; init; }
    public required IReadOnlyList<EquipmentCalibrationItem> Equipment { get; init; }

    /// <summary>每次生产会话按当时工艺路线还原出的路线来源、逐站状态与异常。</summary>
    public IReadOnlyList<ProductSessionRoute> SessionRoutes { get; init; } = [];

    /// <summary>按发生时间排列的完整判定变化历史（生产判定 + 每次返工/复测补录）。</summary>
    public IReadOnlyList<ProductJudgementHistoryItem> JudgementHistory { get; init; } = [];

    /// <summary>数据完整性量化评分（工序完成度、判定覆盖、缺失/重复、返工、关联文件、MES 同步与断链定位）。</summary>
    public ProductTraceIntegrityScore? IntegrityScore { get; init; }

    public DateTime GeneratedAt { get; init; } = DateTime.Now;

    public IReadOnlyList<ProductGenealogyBinding> ActiveGenealogy
        => Genealogy.Where(x => x.IsActive).ToList();
}

public sealed record ProductForwardTraceItem(
    string ProductSerialNo,
    int ActiveBindingCount,
    int TotalBindingCount,
    DateTime LatestBoundAt,
    IReadOnlyList<ProductGenealogyBinding> Matches);

public sealed record ProductForwardTraceResult(
    string Keyword,
    int TotalProducts,
    IReadOnlyList<ProductForwardTraceItem> Products);

public sealed record ProductBackwardTraceResult(
    string ProductSerialNo,
    IReadOnlyList<ProductGenealogyBinding> Active,
    IReadOnlyList<ProductGenealogyBinding> History);

public sealed record BindComponentRequest(
    string ProductSerialNo,
    string ComponentSerialNo,
    string ComponentBatchNo,
    string ComponentPartNo,
    string ComponentName,
    string Supplier,
    string StationCode,
    string? Remark,
    string Operator);

public sealed record UnbindComponentRequest(
    long BindingId,
    string Reason,
    string Operator);

public sealed record ReplaceComponentRequest(
    long OldBindingId,
    string Reason,
    string Operator,
    BindComponentRequest NewComponent);

public sealed record AddProductReworkRequest(
    string ProductSerialNo,
    ProductReworkKind Kind,
    string StationCode,
    string Reason,
    string Operator,
    DateTime OccurredAt,
    ProductReworkResult Result = ProductReworkResult.Pending,
    string? CollectMonthKey = null,
    long? CollectRecordId = null,
    string? Remark = null,
    long? SessionId = null,
    bool ConfirmJudgementChange = false);

/// <summary>一次返工/复测登记对应的判定变化记录。</summary>
public sealed record ProductJudgementHistoryItem(
    DateTime OccurredAt,
    DateTime? RegisteredAt,
    string EventType,
    Judgement PreviousFinal,
    Judgement NewFinal,
    string Description,
    string Operator,
    string? StationCode,
    long? SessionId,
    string? CollectMonthKey,
    long? CollectRecordId,
    long? ReworkRecordId)
{
    public bool Changed => PreviousFinal != NewFinal;
}

/// <summary>补录返工/复测会改变最终判定时需要登记人明确确认。</summary>
public sealed class ReworkJudgementChangeConfirmationRequiredException : InvalidOperationException
{
    public ReworkJudgementChangeConfirmationRequiredException(
        string productSerialNo,
        Judgement previousFinal,
        Judgement newFinal,
        string message)
        : base(message)
    {
        ProductSerialNo = productSerialNo;
        PreviousFinal = previousFinal;
        NewFinal = newFinal;
    }

    public string ProductSerialNo { get; }
    public Judgement PreviousFinal { get; }
    public Judgement NewFinal { get; }
}

public sealed record SaveTestEquipmentRequest(
    int Id,
    string Code,
    string Name,
    string StationCode,
    string Model,
    string SerialNumber,
    DateTime? CalibrationDate,
    DateTime? NextCalibrationDueAt,
    string? CalibrationCertificateNo,
    string? CalibrationAgency,
    bool Enabled,
    string? Remark,
    string Operator);

public interface IProductTraceabilityService
{
    Task<ProductDigitalDossier?> GetDossierAsync(string serialNo, CancellationToken cancellationToken = default);
    Task<ProductForwardTraceResult> TraceForwardAsync(string keyword, CancellationToken cancellationToken = default);
    Task<ProductBackwardTraceResult> TraceBackwardAsync(string productSerialNo, CancellationToken cancellationToken = default);
    Task<ProductGenealogyBinding> BindComponentAsync(BindComponentRequest request, CancellationToken cancellationToken = default);
    Task UnbindComponentAsync(UnbindComponentRequest request, CancellationToken cancellationToken = default);
    Task<ProductGenealogyBinding> ReplaceComponentAsync(ReplaceComponentRequest request, CancellationToken cancellationToken = default);
    Task<ProductReworkRecord> AddReworkAsync(AddProductReworkRequest request, CancellationToken cancellationToken = default);

    /// <summary>待复测/返工结论仍为 Pending 的产品登记，供工作台待办汇总。</summary>
    Task<IReadOnlyList<ProductReworkRecord>> ListPendingRetestAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ProductReworkRecord>>([]);

    /// <summary>有待复测/返工产品的在装零部件批次，供质量工作台提示异常批次。</summary>
    Task<IReadOnlyList<string>> ListSuspectComponentBatchesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    Task<IReadOnlyList<TestEquipment>> ListEquipmentAsync(string? stationCode = null, CancellationToken cancellationToken = default);
    Task<TestEquipment> SaveEquipmentAsync(SaveTestEquipmentRequest request, CancellationToken cancellationToken = default);
}
