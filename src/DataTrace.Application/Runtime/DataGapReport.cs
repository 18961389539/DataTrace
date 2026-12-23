namespace DataTrace.Application.Runtime;

/// <summary>
/// 待人工确认的数据缺口项：无法证明是否可靠落库的原始事件、仅内存保护请求、
/// 应急缓存/待确认人工核对与破损隔离缓存，统一列出设备事件号、快照哈希与人工核对要求。
/// </summary>
public sealed record DataGapItem(
    string GapId,
    string Category,
    int? StationId,
    string StationCode,
    string SerialNo,
    string? PalletCode,
    string? MonthKey,
    DateTime? TriggerTime,
    long? DeviceEventId,
    string? EventIdentity,
    string? SnapshotSha256,
    string? Source,
    string? Reason,
    string Requirement,
    string SuggestedAction,
    DateTime RecordedAt);

/// <summary>待人工确认数据缺口清单：诊断、页面与导出共用同一份结果。</summary>
public sealed record DataGapReport(
    DateTime GeneratedAt,
    IReadOnlyList<DataGapItem> Items,
    int MemoryOnlyCount,
    int UnprovenDeviceEventCount,
    int EmergencyCachedCount,
    int ManualReviewPendingCount,
    int QuarantinedCount,
    string Summary)
{
    public bool IsClean => Items.Count == 0;

    public int PendingManualConfirmation => Items.Count;
}

/// <summary>数据缺口清单生成与导出。</summary>
public interface IDataGapReportService
{
    Task<DataGapReport> BuildAsync(CancellationToken cancellationToken = default);

    /// <summary>生成可直接人工核对的 CSV 文本（含表头，字段已转义）。</summary>
    Task<string> ExportCsvAsync(CancellationToken cancellationToken = default);

    /// <summary>把 CSV 写入指定目录（默认为数据根下 _meta/gap-reports），返回完整文件路径。</summary>
    Task<string> ExportToFileAsync(string? directory = null, CancellationToken cancellationToken = default);
}
