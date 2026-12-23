using DataTrace.Domain.Enums;

namespace DataTrace.Application.Quality;

/// <summary>交接班报告核心指标。计划产量来自覆盖该班次且未取消的工单计划数量合计。</summary>
public sealed record ShiftHandoverMetrics(
    int PlannedQuantity,
    int ActualQuantity,
    int GoodQuantity,
    int DefectQuantity,
    int UnresolvedAlarmCount,
    int PendingMesCount)
{
    /// <summary>合格率 = 合格数量 / 实际数量（OK + NG 的已判定件）。</summary>
    public double PassRate => ActualQuantity > 0 ? (double)GoodQuantity / ActualQuantity : 0;
}

/// <summary>生成器产出的重点异常，服务落库时分配 Id 与排序号。</summary>
public sealed record ShiftHandoverAnomalyDraft(
    ShiftHandoverAnomalyKind Kind,
    string Title,
    string Detail,
    string? LinkUrl = null,
    string? LinkLabel = null,
    int Priority = 0);

/// <summary>生成器产出的自动交接事项；SourceKey 用于刷新草稿时保留完成状态。</summary>
public sealed record ShiftHandoverItemDraft(
    string Text,
    string? LinkUrl = null,
    string? LinkLabel = null,
    string? SourceKey = null);

/// <summary>一次班次内容采集的完整结果（不包含人工补充和上一班延续事项）。</summary>
public sealed record GeneratedShiftHandoverContent(
    ShiftHandoverMetrics Metrics,
    string AutoSummary,
    IReadOnlyList<ShiftHandoverAnomalyDraft> Anomalies,
    IReadOnlyList<ShiftHandoverItemDraft> AutoItems);

/// <summary>
/// 只读班次内容生成器：汇总产量、计划、未解除报警、待上传 MES、报警/趋势/不良原因/质量异常重点线索及自动交接建议。
/// </summary>
public interface IShiftHandoverContentGenerator
{
    Task<GeneratedShiftHandoverContent> GenerateAsync(
        DateTime shiftStart,
        DateTime shiftEnd,
        DateTime now,
        CancellationToken cancellationToken = default);
}

public sealed record ShiftHandoverAnomalyDetail(
    long Id,
    ShiftHandoverAnomalyKind Kind,
    string Title,
    string Detail,
    string? LinkUrl,
    string? LinkLabel,
    int SortOrder);

public sealed record ShiftHandoverItemDetail(
    long Id,
    ShiftHandoverItemOrigin Origin,
    ShiftHandoverItemStatus Status,
    string Text,
    string? LinkUrl,
    string? LinkLabel,
    string? SourceKey,
    long? CarriedOverFromReportId,
    string? CarriedOverFromShiftLabel,
    DateTime CreatedAt,
    string CreatedBy,
    DateTime? CompletedAt,
    string? CompletedBy)
{
    public bool IsOpen => Status == ShiftHandoverItemStatus.Open;
    public bool IsCarriedOver => Origin == ShiftHandoverItemOrigin.CarriedOver;
}

public sealed record ShiftHandoverReportDetail(
    long Id,
    string ShiftCode,
    string ShiftLabel,
    string ShiftName,
    DateTime ShiftStart,
    DateTime ShiftEnd,
    ShiftHandoverStatus Status,
    DateTime GeneratedAt,
    string GeneratedBy,
    DateTime UpdatedAt,
    string AutoSummary,
    string ManualSupplement,
    ShiftHandoverMetrics Metrics,
    string? AcknowledgedBy,
    DateTime? AcknowledgedAt,
    string? AcknowledgeNote,
    IReadOnlyList<ShiftHandoverAnomalyDetail> Anomalies,
    IReadOnlyList<ShiftHandoverItemDetail> Items)
{
    public bool IsAcknowledged => Status == ShiftHandoverStatus.Acknowledged;
    public bool CanEdit => Status == ShiftHandoverStatus.Draft;
    public int OpenItemCount => Items.Count(item => item.Status == ShiftHandoverItemStatus.Open);
    public int CompletedItemCount => Items.Count(item => item.Status == ShiftHandoverItemStatus.Completed);
    public int CarriedOverItemCount => Items.Count(item => item.Origin == ShiftHandoverItemOrigin.CarriedOver);
}

/// <summary>班次下拉选项：显示该班次是否已有报告及其状态。</summary>
public sealed record ShiftHandoverShiftOption(
    DateTime ShiftStart,
    DateTime ShiftEnd,
    string ShiftCode,
    string ShiftLabel,
    bool IsCompleted,
    long? ReportId,
    ShiftHandoverStatus? Status,
    string? AcknowledgedBy);

public interface IShiftHandoverService
{
    /// <summary>列出以 now 所在班次为起点、向前回溯的最近 count 个班次及其报告状态（最新在前）。</summary>
    Task<IReadOnlyList<ShiftHandoverShiftOption>> ListShiftsAsync(
        DateTime now,
        int count = 8,
        CancellationToken cancellationToken = default);

    Task<ShiftHandoverReportDetail?> GetByShiftAsync(string shiftCode, CancellationToken cancellationToken = default);

    /// <summary>为指定班次生成草稿；若该班次已有报告则原样返回，不覆盖人工补充与交接事项。</summary>
    Task<ShiftHandoverReportDetail> GenerateDraftAsync(
        DateTime shiftStart,
        DateTime shiftEnd,
        string actor,
        CancellationToken cancellationToken = default);

    /// <summary>后台自动草稿入口：确保刚结束的上一班次已有草稿（已存在则返回原报告）。</summary>
    Task<ShiftHandoverReportDetail?> EnsureCompletedShiftDraftAsync(
        DateTime now,
        string actor = "系统",
        CancellationToken cancellationToken = default);

    /// <summary>重新采集数据刷新草稿指标、摘要、重点异常与自动事项；保留人工补充、人工/延续事项和人工标记的完成状态。</summary>
    Task<ShiftHandoverReportDetail> RefreshDraftAsync(long reportId, string actor, CancellationToken cancellationToken = default);

    Task<ShiftHandoverReportDetail> UpdateManualSupplementAsync(long reportId, string text, string actor, CancellationToken cancellationToken = default);

    Task<ShiftHandoverReportDetail> AddItemAsync(long reportId, string text, string? linkUrl, string actor, CancellationToken cancellationToken = default);

    Task<ShiftHandoverReportDetail> SetItemStatusAsync(long reportId, long itemId, ShiftHandoverItemStatus status, string actor, CancellationToken cancellationToken = default);

    Task<ShiftHandoverReportDetail> DeleteItemAsync(long reportId, long itemId, string actor, CancellationToken cancellationToken = default);

    /// <summary>下一班确认接收。确认后报告锁定；重复确认返回当前报告而不重复改写。</summary>
    Task<ShiftHandoverReportDetail> AcknowledgeAsync(long reportId, string actor, string? note, CancellationToken cancellationToken = default);
}

public static class ShiftHandoverLabels
{
    public static string ShiftCode(DateTime shiftStart) => $"{shiftStart:yyyyMMdd-HHmm}";

    /// <summary>班次名称：白班（06:00–18:00 开始）、夜班或全天班；日期取班次起点日期。</summary>
    public static string ShiftName(DateTime shiftStart, DateTime shiftEnd)
    {
        if ((shiftEnd - shiftStart).TotalHours >= 24)
        {
            return "全天班";
        }

        return shiftStart.Hour is >= 6 and < 18 ? "白班" : "夜班";
    }

    public static string FormatShiftLabel(DateTime shiftStart, DateTime shiftEnd)
        => $"{shiftStart:yyyy-MM-dd} {ShiftName(shiftStart, shiftEnd)}";

    public static string Name(this ShiftHandoverStatus status) => status switch
    {
        ShiftHandoverStatus.Acknowledged => "已确认接收",
        _ => "草稿"
    };

    public static string Name(this ShiftHandoverAnomalyKind kind) => kind switch
    {
        ShiftHandoverAnomalyKind.Alarm => "报警",
        ShiftHandoverAnomalyKind.Trend => "趋势",
        ShiftHandoverAnomalyKind.DefectCause => "不良特征",
        ShiftHandoverAnomalyKind.QualityIncident => "质量异常",
        ShiftHandoverAnomalyKind.Mes => "MES",
        _ => "其他"
    };

    public static string Name(this ShiftHandoverItemOrigin origin) => origin switch
    {
        ShiftHandoverItemOrigin.Manual => "人工",
        ShiftHandoverItemOrigin.CarriedOver => "延续",
        _ => "自动"
    };

    public static string Name(this ShiftHandoverItemStatus status) => status switch
    {
        ShiftHandoverItemStatus.Completed => "已完成",
        _ => "未完成"
    };
}
