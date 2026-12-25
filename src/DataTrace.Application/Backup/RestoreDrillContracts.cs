namespace DataTrace.Application.Backup;

public sealed class RestoreDrillRequest
{
    /// <summary>待演练的备份集目录；为空时自动选择最新一份完整备份集。</summary>
    public string? BackupSetPath { get; init; }

    /// <summary>隔离数据目录；为空时放在数据根目录的 restore-drills/&lt;drillId&gt; 下。</summary>
    public string? IsolatedDataDirectory { get; init; }

    /// <summary>演练结束后是否保留隔离目录和恢复报告文件。</summary>
    public bool KeepIsolatedDirectory { get; init; } = true;
}

public sealed record RestoreDrillStep(string Name, bool Success, string Detail, double DurationMs);

public sealed record RestoredMonthCounts(
    string MonthKey,
    long CollectRecords,
    long PalletSessions,
    long CurveRecords,
    long ProductRecords,
    long TagValues,
    int? RuntimeSchemaVersion);

public sealed class RestoreDrillReport
{
    public string DrillId { get; init; } = "";
    public string BackupSetPath { get; init; } = "";
    public string BackupTaskId { get; init; } = "";
    public string IsolatedDataDirectory { get; init; } = "";
    public string? ReportPath { get; init; }
    public bool Success { get; init; }
    public string? FailureReason { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; init; }

    /// <summary>恢复耗时（RTO 实测值，秒）。</summary>
    public double RtoSeconds { get; init; }

    /// <summary>备份集距离演练开始的时间（RPO，秒）。</summary>
    public double RpoSeconds { get; init; }

    public DateTimeOffset? BackupFinishedAt { get; init; }
    public int BackupFormatVersion { get; init; }
    public string SoftwareVersion { get; init; } = "";
    public string AppVersion { get; init; } = "";
    public int ConfigVersion { get; init; }
    public string? ConfigSchemaVersion { get; init; }
    public int BackupFileCount { get; init; }
    public long BackupSizeBytes { get; init; }

    public bool SignatureVerified { get; init; }
    public string SignatureAlgorithm { get; init; } = "";
    public string SignatureDetail { get; init; } = "";

    public bool ConfigMonthMappingVerified { get; init; }
    public bool SpoolIncluded { get; init; }
    public int SpoolFileCount { get; init; }
    public bool MesOutboxIncluded { get; init; }
    public long MesOutboxTotalCount { get; init; }
    public long MesOutboxPendingCount { get; init; }
    public long MesOutboxDeadLetterCount { get; init; }

    public bool TraceabilityChainVerified { get; init; }
    public string TraceabilityChainDetail { get; init; } = "";

    public double MaxRpoSeconds { get; init; }
    public double MaxRtoSeconds { get; init; }
    public bool RpoSloMet { get; init; }
    public bool RtoSloMet { get; init; }

    public IReadOnlyList<RestoreDrillStep> Steps { get; init; } = [];
    public IReadOnlyList<RestoredMonthCounts> Months { get; init; } = [];

    public long RestoredCollectRecords { get; init; }
    public long RestoredPalletSessions { get; init; }
    public long RestoredCurveRecords { get; init; }
    public long RestoredProductRecords { get; init; }
    public long RestoredTagValues { get; init; }
    public long RestoredStationCount { get; init; }
    public long RestoredTagCount { get; init; }

    public long VerifiedCurveFiles { get; init; }
    public long VerifiedArchiveFiles { get; init; }
    public long MissingOrCorruptFiles { get; init; }
    public bool ExternalFilesConsistent { get; init; }
    public int OrphanFiles { get; init; }
    public int MissingFiles { get; init; }
    public int CorruptedFiles { get; init; }
}

public interface IRestoreDrillService
{
    Task<RestoreDrillReport> RunAsync(RestoreDrillRequest? request = null, CancellationToken cancellationToken = default);
}
