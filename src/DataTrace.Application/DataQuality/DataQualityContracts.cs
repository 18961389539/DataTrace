using DataTrace.Domain.Enums;

namespace DataTrace.Application.DataQuality;

public sealed record DataQualityDetectionOptions(
    int PlcClockSkewThresholdSeconds = 30,
    int StaleOpenSessionHours = 24,
    int MaxIssuesPerKindPerScan = 500);

public sealed record DataQualityIssueFilter(
    string? LineName = null,
    int? StationId = null,
    DataQualityIssueKind? Kind = null,
    DataQualitySeverity? Severity = null,
    DataQualityIssueStatus? Status = null,
    string? Keyword = null,
    int Skip = 0,
    int Take = 100);

public sealed record DataQualityScoreDto(
    DataQualityScoreScope ScopeType,
    string LineName,
    int? StationId,
    string? StationCode,
    string? StationName,
    double Score,
    int ScannedCount,
    int IssueCount,
    int CriticalCount,
    int ErrorCount,
    int WarningCount,
    int InfoCount);

public sealed record DataQualityReportDto(
    long Id,
    string ReportDate,
    DateTime GeneratedAtUtc,
    DateTime WindowStartUtc,
    DateTime WindowEndUtc,
    string TriggerSource,
    double OverallScore,
    int TotalRecordsScanned,
    int TotalIssuesDetected,
    int OpenIssueCount,
    int QuarantinedCount,
    int RepairedCount,
    int IgnoredCount,
    string Summary,
    IReadOnlyList<DataQualityScoreDto> LineScores,
    IReadOnlyList<DataQualityScoreDto> StationScores);

public sealed record DataQualityIssueDto(
    long Id,
    string Fingerprint,
    DataQualityIssueKind Kind,
    DataQualitySeverity Severity,
    DataQualityIssueStatus Status,
    string Title,
    string Description,
    string LineName,
    int? StationId,
    string? StationCode,
    int? TagId,
    string? TagName,
    string? MonthKey,
    long? CollectRecordId,
    long? PalletSessionId,
    string? SerialNo,
    string? PalletCode,
    long? CurveRecordId,
    long? MesOutboxItemId,
    string? ArchivePath,
    DateTime? SourceTimeUtc,
    string SourceDetailJson,
    DateTime DetectedAtUtc,
    DateTime LastSeenAtUtc,
    int OccurrenceCount,
    string? DispositionBy,
    DateTime? DispositionAtUtc,
    string? DispositionReason,
    string? RepairAction,
    string? BeforeSnapshotJson,
    string? AfterSnapshotJson);

public sealed record DataQualityIssuePage(
    IReadOnlyList<DataQualityIssueDto> Items,
    int TotalCount);

public sealed record DataQualityDispositionResult(
    bool Success,
    string Message,
    DataQualityIssueDto? Issue,
    string? BeforeSnapshotJson = null,
    string? AfterSnapshotJson = null);

public interface IDataQualityService
{
    Task<DataQualityReportDto> RunScanAsync(
        DateOnly? reportDate = null,
        string triggerSource = "Manual",
        CancellationToken cancellationToken = default);

    Task<int> EnsureDailyReportsAsync(CancellationToken cancellationToken = default);

    Task<DataQualityReportDto?> GetLatestReportAsync(CancellationToken cancellationToken = default);

    Task<DataQualityReportDto?> GetReportByDateAsync(string reportDate, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DataQualityReportDto>> ListReportsAsync(int take = 30, CancellationToken cancellationToken = default);

    Task<DataQualityIssuePage> QueryIssuesAsync(
        DataQualityIssueFilter? filter = null,
        CancellationToken cancellationToken = default);

    Task<DataQualityIssueDto?> GetIssueAsync(long issueId, CancellationToken cancellationToken = default);

    Task<DataQualityDispositionResult> QuarantineAsync(
        long issueId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default);

    Task<DataQualityDispositionResult> IgnoreAsync(
        long issueId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default);

    Task<DataQualityDispositionResult> RepairAsync(
        long issueId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default);

    Task<string> ExportReportCsvAsync(string? reportDate = null, CancellationToken cancellationToken = default);
}
