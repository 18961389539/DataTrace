using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>每日或按需生成的数据质量报告汇总。</summary>
public class DataQualityReport
{
    public long Id { get; set; }

    /// <summary>业务日期键（yyyy-MM-dd）。</summary>
    public string ReportDate { get; set; } = "";

    public DateTime GeneratedAtUtc { get; set; }
    public DateTime WindowStartUtc { get; set; }
    public DateTime WindowEndUtc { get; set; }

    /// <summary>触发来源：Scheduled / Manual。</summary>
    public string TriggerSource { get; set; } = "Scheduled";

    public double OverallScore { get; set; } = 100.0;
    public int TotalRecordsScanned { get; set; }
    public int TotalIssuesDetected { get; set; }
    public int OpenIssueCount { get; set; }
    public int QuarantinedCount { get; set; }
    public int RepairedCount { get; set; }
    public int IgnoredCount { get; set; }
    public string Summary { get; set; } = "";

    public ICollection<DataQualityScoreEntry> Scores { get; set; } = new List<DataQualityScoreEntry>();
}

/// <summary>按产线或工站维度统计的质量分数快照。</summary>
public class DataQualityScoreEntry
{
    public long Id { get; set; }
    public long ReportId { get; set; }
    public DataQualityReport? Report { get; set; }

    public DataQualityScoreScope ScopeType { get; set; }
    public string LineName { get; set; } = "";
    public int? StationId { get; set; }
    public string? StationCode { get; set; }
    public string? StationName { get; set; }

    public double Score { get; set; } = 100.0;
    public int ScannedCount { get; set; }
    public int IssueCount { get; set; }
    public string BreakdownJson { get; set; } = "{}";
}

/// <summary>
/// 数据质量异常记录：独立存储于配置库，与原始月库采集记录物理隔离。
/// 隔离、修复与忽略仅更新本表状态或执行非破坏性运维补偿，绝不直接修改原始采集记录。
/// </summary>
public class DataQualityIssue
{
    public long Id { get; set; }

    /// <summary>幂等去重指纹（类型 + 来源关键标识）。</summary>
    public string Fingerprint { get; set; } = "";

    public DataQualityIssueKind Kind { get; set; }
    public DataQualitySeverity Severity { get; set; }
    public DataQualityIssueStatus Status { get; set; } = DataQualityIssueStatus.Open;

    public string Title { get; set; } = "";
    public string Description { get; set; } = "";

    // 来源定位字段
    public string LineName { get; set; } = "";
    public int? StationId { get; set; }
    public string? StationCode { get; set; }
    public int? TagId { get; set; }
    public string? TagName { get; set; }
    public string? MonthKey { get; set; }
    public long? CollectRecordId { get; set; }
    public long? PalletSessionId { get; set; }
    public string? SerialNo { get; set; }
    public string? PalletCode { get; set; }
    public long? CurveRecordId { get; set; }
    public long? MesOutboxItemId { get; set; }
    public string? ArchivePath { get; set; }
    public DateTime? SourceTimeUtc { get; set; }

    /// <summary>结构化来源详情 JSON（期望值、实际值、时间差、文件路径等）。</summary>
    public string SourceDetailJson { get; set; } = "{}";

    public DateTime DetectedAtUtc { get; set; }
    public DateTime LastSeenAtUtc { get; set; }
    public int OccurrenceCount { get; set; } = 1;

    public long? FirstReportId { get; set; }
    public long? LastReportId { get; set; }

    // 处置与审计快照
    public string? DispositionBy { get; set; }
    public DateTime? DispositionAtUtc { get; set; }
    public string? DispositionReason { get; set; }
    public string? RepairAction { get; set; }
    public string? BeforeSnapshotJson { get; set; }
    public string? AfterSnapshotJson { get; set; }
}
