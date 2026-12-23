namespace DataTrace.Infrastructure.Persistence;

/// <summary>SQLite 规模边界：单机/单客户/中小规模产线的建议上限。</summary>
public sealed record SqliteScaleBoundary(
    int MaxStations = 20,
    int MaxPlcConnections = 8,
    int DailyCollectedItems = 100_000,
    long MonthlyRecords = 3_000_000,
    long CurveFiles = 2_000_000,
    int MaxConcurrentQueries = 8,
    int RetentionYears = 3)
{
    public static SqliteScaleBoundary Default { get; } = new();
}

/// <summary>当前部署的规模快照。</summary>
public sealed record DatabaseScaleSnapshot(
    int StationCount,
    int PlcConnectionCount,
    int DailyCollectedItems,
    long MonthlyRecords,
    long CurveFiles,
    int ConcurrentQueries,
    int RetentionYears);

public enum DatabaseScaleVerdict
{
    WithinBoundary = 0,
    NearBoundary = 1,
    Exceeded = 2
}

public sealed record DatabaseScaleDimension(string Name, double Utilization, bool Exceeded, string Detail);

public sealed record DatabaseScaleAssessment(
    DatabaseScaleVerdict Verdict,
    IReadOnlyList<DatabaseScaleDimension> Dimensions,
    IReadOnlyList<string> Recommendations)
{
    public bool ShouldConsiderServerDatabase => Verdict == DatabaseScaleVerdict.Exceeded
                                                || Recommendations.Any(r => r.Contains("PostgreSQL", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// SQLite 规模边界评估：超过建议边界时明确提示准备 PostgreSQL / SQL Server 适配层，
/// 而不是在单机 SQLite 上继续放大。
/// </summary>
public static class SqliteScaleAssessor
{
    public static DatabaseScaleAssessment Assess(DatabaseScaleSnapshot snapshot, SqliteScaleBoundary? boundary = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        boundary ??= SqliteScaleBoundary.Default;
        var dimensions = new List<DatabaseScaleDimension>
        {
            Dimension("工站数量", snapshot.StationCount, boundary.MaxStations),
            Dimension("PLC 连接数", snapshot.PlcConnectionCount, boundary.MaxPlcConnections),
            Dimension("每日采集件数", snapshot.DailyCollectedItems, boundary.DailyCollectedItems),
            Dimension("单月记录数量", snapshot.MonthlyRecords, boundary.MonthlyRecords),
            Dimension("曲线文件数量", snapshot.CurveFiles, boundary.CurveFiles),
            Dimension("并发查询数量", snapshot.ConcurrentQueries, boundary.MaxConcurrentQueries),
            Dimension("保留年限", snapshot.RetentionYears, boundary.RetentionYears)
        };

        var exceeded = dimensions.Any(d => d.Exceeded);
        var near = dimensions.Any(d => d.Utilization >= 0.8);
        var recommendations = new List<string>();
        if (exceeded)
        {
            recommendations.Add("已超出 SQLite 建议规模边界：准备 PostgreSQL 或 SQL Server 适配层，并评估历史月库归档策略");
        }
        else if (near)
        {
            recommendations.Add("接近 SQLite 建议规模边界：压缩保留年限、优化索引并规划服务器数据库迁移");
        }

        foreach (var dimension in dimensions.Where(d => d.Exceeded))
        {
            recommendations.Add($"{dimension.Name} 超出边界：{dimension.Detail}");
        }

        return new DatabaseScaleAssessment(
            exceeded ? DatabaseScaleVerdict.Exceeded : near ? DatabaseScaleVerdict.NearBoundary : DatabaseScaleVerdict.WithinBoundary,
            dimensions,
            recommendations);
    }

    private static DatabaseScaleDimension Dimension(string name, double actual, double limit)
    {
        var utilization = limit <= 0 ? (actual > 0 ? 2 : 0) : actual / limit;
        return new DatabaseScaleDimension(
            name,
            utilization,
            actual > limit,
            $"{actual:0} / {limit:0}（{utilization:P0}）");
    }

    public static IReadOnlyDictionary<string, string> DocumentedBoundaries { get; } = new Dictionary<string, string>
    {
        ["最大工站数量"] = "20",
        ["最大 PLC 数量"] = "8",
        ["每日采集件数"] = "100,000",
        ["单月记录数量"] = "3,000,000",
        ["曲线文件数量"] = "2,000,000",
        ["并发查询数量"] = "8",
        ["保留年限"] = "3 年"
    };
}

/// <summary>数据库方言适配层预留：SQLite 已实现，PostgreSQL / SQL Server 按此契约扩展。</summary>
public interface IDatabaseDialectAdapter
{
    string ProviderName { get; }
    bool SupportsConcurrentWriters { get; }
    bool SupportsServerSideBackup { get; }
    string DescribePragmaOrMaintenancePlan();
}

public sealed class SqliteDialectAdapter : IDatabaseDialectAdapter
{
    public string ProviderName => "SQLite";
    public bool SupportsConcurrentWriters => false;
    public bool SupportsServerSideBackup => false;
    public string DescribePragmaOrMaintenancePlan() => "WAL + synchronous=NORMAL + 按月分库 + 定期 wal_checkpoint/PRAGMA optimize/备份";
}

/// <summary>PostgreSQL 方言适配：可选远端数据库，支持多写入者与服务端备份。</summary>
public sealed class PostgreSqlDialectAdapter : IDatabaseDialectAdapter
{
    public string ProviderName => "PostgreSQL";
    public bool SupportsConcurrentWriters => true;
    public bool SupportsServerSideBackup => true;
    public string DescribePragmaOrMaintenancePlan() => "VACUUM (ANALYZE) + pg_dump/pg_basebackup + WAL 归档；查询使用 keyset 游标分页";
}

/// <summary>SQL Server 方言适配：可选远端数据库，支持多写入者与服务端备份。</summary>
public sealed class SqlServerDialectAdapter : IDatabaseDialectAdapter
{
    public string ProviderName => "SQL Server";
    public bool SupportsConcurrentWriters => true;
    public bool SupportsServerSideBackup => true;
    public string DescribePragmaOrMaintenancePlan() => "ALTER INDEX ... REORGANIZE/REBUILD + UPDATE STATISTICS + BACKUP DATABASE；查询使用 keyset 游标分页";
}
