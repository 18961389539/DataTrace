namespace DataTrace.Application.Runtime;

/// <summary>单个数据库文件（配置库或月库）的清单与最近检查结果。</summary>
public sealed record DatabaseInventoryItem(
    string Kind,
    string? MonthKey,
    string FilePath,
    int SchemaVersion,
    int ExpectedSchemaVersion,
    bool UpgradePending,
    long FileSizeBytes,
    long WalSizeBytes,
    long ShmSizeBytes,
    DateTime? EarliestTriggerTime,
    DateTime? LatestTriggerTime,
    DateTime? EarliestTriggerTimeUtc,
    DateTime? LatestTriggerTimeUtc,
    bool Readable,
    string LastCheckResult,
    DateTime CheckedAt,
    string? Error = null)
{
    public bool Healthy => Readable && !UpgradePending && SchemaVersion == ExpectedSchemaVersion;
}

/// <summary>数据库清单页数据：配置库 + 各月库，结构版本、文件大小、WAL、触发时间范围与待升级状态。</summary>
public sealed record DatabaseInventoryReport(
    DateTime CheckedAt,
    string BusinessTimeZoneId,
    int ExpectedRuntimeSchemaVersion,
    IReadOnlyList<DatabaseInventoryItem> Items)
{
    public int PendingUpgradeCount => Items.Count(item => item.UpgradePending);

    public int UnhealthyCount => Items.Count(item => !item.Healthy);
}

/// <summary>只读检查各数据库文件，不触发升级、不修改月库内容。</summary>
public interface IDatabaseInventoryService
{
    Task<DatabaseInventoryReport> InspectAsync(CancellationToken cancellationToken = default);
}
