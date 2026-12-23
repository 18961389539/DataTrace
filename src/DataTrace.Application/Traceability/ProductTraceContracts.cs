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
    int CurveCount);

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
    string? QualityReason)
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
    string? Remark = null);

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
    Task<IReadOnlyList<TestEquipment>> ListEquipmentAsync(string? stationCode = null, CancellationToken cancellationToken = default);
    Task<TestEquipment> SaveEquipmentAsync(SaveTestEquipmentRequest request, CancellationToken cancellationToken = default);
}
