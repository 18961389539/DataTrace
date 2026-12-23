namespace DataTrace.Application.Storage;

/// <summary>存储保存期限规则的适用范围。</summary>
public enum StorageRetentionScope
{
    Default = 0,
    Customer = 1,
    Line = 2,
    DataType = 3
}

/// <summary>可配置保存期限的数据类型。</summary>
public enum StorageDataType
{
    MonthDatabase = 0,
    Curve = 1,
    Archive = 2,
    AuditArchive = 3,
    ArchivedMonth = 4,
    Backup = 5
}

public enum StorageForecastStatus
{
    Unknown = 0,
    Healthy = 1,
    Warning = 2,
    Critical = 3
}

public enum StorageTierOperation
{
    Archive = 0,
    Restore = 1
}

/// <summary>单条保存期限规则：按客户、产线或数据类型覆盖默认保留天数。</summary>
public sealed class StorageRetentionRule
{
    public StorageRetentionScope Scope { get; set; } = StorageRetentionScope.DataType;

    /// <summary>匹配目标：数据类型名称，或客户编号/产线名称；默认规则可用空或 *。</summary>
    public string Target { get; set; } = "";

    /// <summary>保留天数；0 表示沿用上一级或默认值。</summary>
    public int RetentionDays { get; set; }

    /// <summary>超过多少天后允许进入归档层；0 表示不按此规则自动归档。</summary>
    public int ArchiveAfterDays { get; set; }
}

/// <summary>存储生命周期配置：容量预测、自动分级归档、低负载维护与按客户/产线/数据类型保留策略。</summary>
public sealed class StorageLifecycleOptions
{
    public const string SectionName = "StorageLifecycle";

    /// <summary>是否允许后台自动把超过热数据窗口的历史月库归档。</summary>
    public bool AutoTieringEnabled { get; set; }

    /// <summary>热数据保留月数（含当前月），超过的月份进入归档层。</summary>
    public int HotMonths { get; set; } = 3;

    /// <summary>归档根目录；留空使用数据根下 storage-archive，相对路径按数据根解析。</summary>
    public string ArchiveDirectory { get; set; } = "";

    /// <summary>是否允许后台按保存期限清理归档层过期月份。</summary>
    public bool AutoPurgeArchivedEnabled { get; set; }

    /// <summary>是否允许低负载窗口自动执行数据库维护。</summary>
    public bool MaintenanceEnabled { get; set; } = true;

    /// <summary>低负载维护窗口开始时间 HH:mm。</summary>
    public string MaintenanceWindowStart { get; set; } = "03:00";

    /// <summary>低负载维护窗口结束时间 HH:mm。</summary>
    public string MaintenanceWindowEnd { get; set; } = "05:00";

    public int MaintenanceIntervalHours { get; set; } = 24;

    /// <summary>容量预测纳入的历史月数。</summary>
    public int ForecastHistoryMonths { get; set; } = 12;

    public int ForecastWarningDays { get; set; } = 30;
    public int ForecastCriticalDays { get; set; } = 7;

    /// <summary>默认保留天数（未命中任何规则时使用）；默认 3 年。</summary>
    public int DefaultRetentionDays { get; set; } = 365 * 3;

    /// <summary>按客户、产线、数据类型覆盖的保存期限规则。</summary>
    public List<StorageRetentionRule> RetentionRules { get; set; } = [];

    public string CustomerId { get; set; } = "";
    public string LineName { get; set; } = "";

    public StorageLifecycleOptions Normalize()
    {
        var defaults = new StorageLifecycleOptions();
        var hotMonths = HotMonths > 0 ? HotMonths : defaults.HotMonths;
        var warning = ForecastWarningDays > 0 ? ForecastWarningDays : defaults.ForecastWarningDays;
        var critical = ForecastCriticalDays > 0 ? Math.Min(ForecastCriticalDays, warning) : defaults.ForecastCriticalDays;
        return new StorageLifecycleOptions
        {
            AutoTieringEnabled = AutoTieringEnabled,
            HotMonths = hotMonths,
            ArchiveDirectory = string.IsNullOrWhiteSpace(ArchiveDirectory) ? "" : ArchiveDirectory.Trim(),
            AutoPurgeArchivedEnabled = AutoPurgeArchivedEnabled,
            MaintenanceEnabled = MaintenanceEnabled,
            MaintenanceWindowStart = NormalizeTime(MaintenanceWindowStart, "03:00"),
            MaintenanceWindowEnd = NormalizeTime(MaintenanceWindowEnd, "05:00"),
            MaintenanceIntervalHours = MaintenanceIntervalHours > 0 ? MaintenanceIntervalHours : defaults.MaintenanceIntervalHours,
            ForecastHistoryMonths = ForecastHistoryMonths > 0 ? Math.Min(ForecastHistoryMonths, 60) : defaults.ForecastHistoryMonths,
            ForecastWarningDays = warning,
            ForecastCriticalDays = critical,
            DefaultRetentionDays = DefaultRetentionDays > 0 ? DefaultRetentionDays : defaults.DefaultRetentionDays,
            RetentionRules = RetentionRules?
                .Where(r => r is not null)
                .Select(r => new StorageRetentionRule
                {
                    Scope = r.Scope,
                    Target = r.Target?.Trim() ?? "",
                    RetentionDays = Math.Max(0, r.RetentionDays),
                    ArchiveAfterDays = Math.Max(0, r.ArchiveAfterDays)
                })
                .ToList() ?? [],
            CustomerId = CustomerId?.Trim() ?? "",
            LineName = LineName?.Trim() ?? ""
        };
    }

    public (TimeOnly Start, TimeOnly End) GetMaintenanceWindow()
    {
        var start = ParseTime(MaintenanceWindowStart, new TimeOnly(3, 0));
        var end = ParseTime(MaintenanceWindowEnd, new TimeOnly(5, 0));
        return (start, end);
    }

    public bool IsWithinMaintenanceWindow(DateTime now)
    {
        var (start, end) = GetMaintenanceWindow();
        var time = TimeOnly.FromDateTime(now);
        if (start == end)
        {
            return true;
        }

        return start < end
            ? time >= start && time < end
            : time >= start || time < end;
    }

    private static string NormalizeTime(string? value, string fallback)
        => TimeOnly.TryParse(value, out var parsed) ? parsed.ToString("HH:mm") : fallback;

    private static TimeOnly ParseTime(string? value, TimeOnly fallback)
        => TimeOnly.TryParse(value, out var parsed) ? parsed : fallback;
}

public sealed record StorageHistoryPoint(string MonthKey, long Bytes, int FileCount);

public sealed class StorageCapacityForecast
{
    public DateTime GeneratedAt { get; init; }
    public string DataRoot { get; init; } = "";
    public long UsedBytes { get; init; }
    public long DiskCapacityBytes { get; init; }
    public long DiskFreeBytes { get; init; }
    public long MonthlyGrowthBytes { get; init; }
    public double DailyGrowthBytes { get; init; }
    public double? DaysUntilFull { get; init; }
    public DateTime? EstimatedFullAt { get; init; }
    public long Projected30DaysBytes { get; init; }
    public long Projected90DaysBytes { get; init; }
    public StorageForecastStatus Status { get; init; }
    public int WarningDays { get; init; }
    public int CriticalDays { get; init; }
    public string Summary { get; init; } = "";
    public IReadOnlyList<StorageHistoryPoint> History { get; init; } = [];
    public IReadOnlyList<string> Recommendations { get; init; } = [];
}

public sealed record ArchivedMonthInfo(
    string MonthKey,
    long Bytes,
    DateTime ArchivedAt,
    IReadOnlyList<string> Items);

public sealed record StorageTierMove(
    string MonthKey,
    StorageTierOperation Operation,
    long Bytes,
    string SourcePath,
    string DestinationPath,
    IReadOnlyList<string> Items);

public sealed class StorageTieringReport
{
    public DateTime ExecutedAt { get; init; }
    public bool DryRun { get; init; }
    public int HotMonths { get; init; }
    public IReadOnlyList<StorageTierMove> Moves { get; init; } = [];
    public IReadOnlyList<string> SkippedMonths { get; init; } = [];
    public IReadOnlyList<ArchivedMonthInfo> Archived { get; init; } = [];
    public long MovedBytes => Moves.Sum(x => x.Bytes);
    public long EstimatedBytes => Moves.Sum(x => x.Bytes);
}

public sealed record StorageRetentionEffectiveRule(
    StorageDataType DataType,
    int RetentionDays,
    string Source);

public sealed class StorageRetentionPolicyView
{
    public string CustomerId { get; init; } = "";
    public string LineName { get; init; } = "";
    public int DefaultRetentionDays { get; init; }
    public IReadOnlyList<StorageRetentionRule> Rules { get; init; } = [];
    public IReadOnlyList<StorageRetentionEffectiveRule> EffectiveRules { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];
}

public sealed record StorageRetentionCandidate(
    StorageDataType DataType,
    string MonthKey,
    string Path,
    long Bytes,
    int RetentionDays,
    DateTime ExpiredAt,
    bool Protected,
    string Reason);

public sealed class StorageRetentionExecutionReport
{
    public DateTime ExecutedAt { get; init; }
    public bool DryRun { get; init; }
    public IReadOnlyList<StorageRetentionCandidate> Candidates { get; init; } = [];
    public IReadOnlyList<string> Deleted { get; init; } = [];
    public IReadOnlyList<string> Errors { get; init; } = [];
    public long EstimatedBytes => Candidates.Sum(x => x.Bytes);
}

public sealed record StorageIntegrityFinding(
    string Kind,
    string Severity,
    string Target,
    string Description,
    bool Repairable = false);

public sealed class StorageIntegrityReport
{
    public DateTime CheckedAt { get; init; }
    public IReadOnlyList<StorageIntegrityFinding> Findings { get; init; } = [];
    public int DatabaseCount { get; init; }
    public int CurveCount { get; init; }
    public int ArchiveCount { get; init; }
    public int IndexAssociationCount { get; init; }
    public bool IsHealthy => Findings.Count == 0;
    public int CriticalCount => Findings.Count(x => string.Equals(x.Severity, "Critical", StringComparison.OrdinalIgnoreCase));
    public int HighCount => Findings.Count(x => string.Equals(x.Severity, "High", StringComparison.OrdinalIgnoreCase));
}

public sealed record StorageMaintenanceDatabaseResult(
    string Target,
    string CheckpointResult,
    string OptimizeResult,
    long BytesBefore,
    long BytesAfter);

public sealed class StorageMaintenanceExecution
{
    public DateTime ExecutedAt { get; init; }
    public bool DryRun { get; init; }
    public string Trigger { get; init; } = "";
    public IReadOnlyList<StorageMaintenanceDatabaseResult> Databases { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];
    public long ReclaimedBytes => Databases.Sum(x => Math.Max(0, x.BytesBefore - x.BytesAfter));
}

public sealed record DatabaseProviderCapability(
    string Provider,
    bool Active,
    bool Implemented,
    bool SupportsConcurrentWriters,
    bool SupportsServerSideBackup,
    string MaintenancePlan,
    string Note);

public sealed record DatabaseProviderReport(
    string ActiveProvider,
    string ConnectionSummary,
    bool IsRemoteProviderConfigured,
    IReadOnlyList<DatabaseProviderCapability> Providers,
    IReadOnlyList<string> Warnings);

public interface IStorageGovernanceService
{
    Task<StorageCapacityForecast> ForecastCapacityAsync(CancellationToken cancellationToken = default);
    Task<StorageTieringReport> RunTieringAsync(bool dryRun = false, CancellationToken cancellationToken = default);
    Task<StorageTieringReport> RestoreArchivedMonthAsync(string monthKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ArchivedMonthInfo>> ListArchivedAsync(CancellationToken cancellationToken = default);
    Task<StorageRetentionPolicyView> GetRetentionPolicyAsync(CancellationToken cancellationToken = default);
    Task<StorageRetentionExecutionReport> RunRetentionAsync(bool dryRun = true, CancellationToken cancellationToken = default);
    Task<StorageIntegrityReport> CheckIntegrityAsync(CancellationToken cancellationToken = default);
    Task<StorageMaintenanceExecution> RunMaintenanceAsync(bool dryRun = false, string trigger = "manual", CancellationToken cancellationToken = default);
    DatabaseProviderReport GetProviderReport();
}
