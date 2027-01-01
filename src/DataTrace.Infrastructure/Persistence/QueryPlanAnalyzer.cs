using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>一条 EXPLAIN QUERY PLAN 检查项。</summary>
public sealed record QueryPlanQuery(string Name, string Scope, string Sql, string Purpose);

public sealed record QueryPlanFinding(
    string Name,
    string Scope,
    string Sql,
    bool UsesIndex,
    bool HasFullScan,
    bool UsesTempBTree,
    IReadOnlyList<string> Details,
    string? Warning);

public sealed record QueryPlanReport(
    DateTime GeneratedAtUtc,
    IReadOnlyList<QueryPlanFinding> Findings,
    IReadOnlyList<string> Warnings)
{
    public bool AllUseIndex => Findings.All(x => x.UsesIndex || !x.HasFullScan);
}

/// <summary>查询性能基线档位：按数据规模记录期望上限（毫秒），用于回归对比。</summary>
public sealed record QueryPerformanceBaseline(
    string Name,
    long RecordCount,
    long MonthlyRecordCount,
    long AlarmCount,
    long CurveReferenceCount,
    int HistoricalMonthDatabases,
    double TargetP95Ms,
    double TargetP99Ms);

public static class QueryPerformanceBaselines
{
    public static IReadOnlyList<QueryPerformanceBaseline> All { get; } =
    [
        new("100万条记录", 1_000_000, 250_000, 50_000, 200_000, 3, 250, 600),
        new("500万条记录", 5_000_000, 500_000, 250_000, 1_000_000, 6, 600, 1500),
        new("1000万条记录", 10_000_000, 1_000_000, 500_000, 2_000_000, 12, 1200, 3000)
    ];

    /// <summary>36 个月千万级历史数据基线（36 个月库，1200 万条记录）。</summary>
    public static QueryPerformanceBaseline ThirtySixMonthBaseline { get; } =
        new("36个月千万级基线", 12_000_000, 350_000, 600_000, 2_400_000, 36, 1500, 3500);

    public static QueryPerformanceBaseline ForRecords(long recordCount)
        => All.FirstOrDefault(x => x.RecordCount == recordCount)
           ?? throw new KeyNotFoundException($"未定义 {recordCount} 条记录的查询性能基线");

    public static IReadOnlyList<string> Evaluate(QueryPerformanceBaseline baseline, double measuredP95Ms, double measuredP99Ms)
    {
        var violations = new List<string>();
        if (measuredP95Ms > baseline.TargetP95Ms)
        {
            violations.Add($"P95 {measuredP95Ms:0.#}ms 超过基线 {baseline.TargetP95Ms:0.#}ms");
        }

        if (measuredP99Ms > baseline.TargetP99Ms)
        {
            violations.Add($"P99 {measuredP99Ms:0.#}ms 超过基线 {baseline.TargetP99Ms:0.#}ms");
        }

        return violations;
    }
}

/// <summary>
/// 自动分析查询计划：对记录分页、托盘追溯、工站/时间筛选、报警、质量异常、MES Outbox、SPC 聚合
/// 定期执行 EXPLAIN QUERY PLAN，并标出全表扫描、临时 B 树与未命中索引告警。
/// </summary>
public static class QueryPlanAnalyzer
{
    public static IReadOnlyList<QueryPlanQuery> RuntimeQueries { get; } =
    [
        new("records-pagination", "runtime",
            "SELECT \"Id\" FROM \"CollectRecords\" ORDER BY \"TriggerTime\" DESC LIMIT 50",
            "记录分页"),
        new("records-duration-pagination", "runtime",
            "SELECT \"Id\" FROM \"CollectRecords\" ORDER BY \"DurationMs\" DESC, \"Id\" DESC LIMIT 50",
            "按耗时分页"),
        new("pallet-trace", "runtime",
            "SELECT \"Id\" FROM \"CollectRecords\" WHERE \"PalletCode\" = @p ORDER BY \"TriggerTime\" DESC LIMIT 100",
            "托盘追溯"),
        new("station-filter", "runtime",
            "SELECT \"Id\" FROM \"CollectRecords\" WHERE \"StationId\" = @s ORDER BY \"TriggerTime\" DESC LIMIT 100",
            "工站筛选"),
        new("time-range", "runtime",
            "SELECT \"Id\" FROM \"CollectRecords\" WHERE \"TriggerTime\" >= @from AND \"TriggerTime\" <= @to ORDER BY \"TriggerTime\" LIMIT 200",
            "时间范围查询"),
        new("spc-aggregate", "runtime",
            "SELECT \"StationId\", COUNT(*) AS C, AVG(\"DurationMs\") AS A FROM \"CollectRecords\" WHERE \"TriggerTime\" >= @from GROUP BY \"StationId\"",
            "SPC 聚合"),
        new("curve-by-record", "runtime",
            "SELECT \"Id\" FROM \"CurveRecords\" WHERE \"CollectRecordId\" = @id",
            "曲线引用"),
        new("session-by-pallet", "runtime",
            "SELECT \"Id\" FROM \"PalletSessions\" WHERE \"PalletCode\" = @p",
            "托盘会话")
    ];

    public static IReadOnlyList<QueryPlanQuery> ConfigQueries { get; } =
    [
        new("alarm-query", "config",
            "SELECT \"Id\" FROM \"AlarmIncidents\" WHERE \"Status\" = @s AND \"RaisedAt\" >= @from ORDER BY \"RaisedAt\" DESC LIMIT 50",
            "报警查询"),
        new("quality-incident-query", "config",
            "SELECT \"Id\" FROM \"QualityIncidents\" WHERE \"Status\" = @s AND \"UpdatedAt\" >= @from ORDER BY \"UpdatedAt\" DESC LIMIT 50",
            "质量异常查询"),
        new("mes-outbox-query", "config",
            "SELECT \"Id\" FROM \"MesOutbox\" WHERE \"Status\" = @s AND \"NextAttemptAt\" <= @now ORDER BY \"CreatedAt\" LIMIT 50",
            "MES Outbox 查询"),
        new("active-session-index", "config",
            "SELECT \"PalletCode\" FROM \"ActiveSessions\" WHERE \"PalletCode\" = @p",
            "活跃会话索引")
    ];

    public static QueryPlanReport Analyze(DbContext db, IEnumerable<QueryPlanQuery>? queries = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var selected = (queries ?? RuntimeQueries).ToList();
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != System.Data.ConnectionState.Open;
        if (shouldClose)
        {
            connection.Open();
        }

        try
        {
            var findings = new List<QueryPlanFinding>();
            foreach (var query in selected)
            {
                findings.Add(AnalyzeOne(connection, query));
            }

            return new QueryPlanReport(DateTime.UtcNow, findings, findings.Where(x => x.Warning is not null).Select(x => $"{x.Name}: {x.Warning}").ToList());
        }
        finally
        {
            if (shouldClose)
            {
                connection.Close();
            }
        }
    }

    private static QueryPlanFinding AnalyzeOne(DbConnection connection, QueryPlanQuery query)
    {
        var details = new List<string>();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + query.Sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var detail = reader.FieldCount > 3 ? reader.GetValue(3)?.ToString() : reader.GetValue(reader.FieldCount - 1)?.ToString();
                if (!string.IsNullOrWhiteSpace(detail))
                {
                    details.Add(detail!);
                }
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            details.Add($"执行查询计划失败：{ex.Message}");
            return new QueryPlanFinding(query.Name, query.Scope, query.Sql, false, true, false, details,
                $"查询计划执行失败：{ex.Message}");
        }

        var combined = string.Join(" | ", details);
        var usesIndex = combined.Contains("USING INDEX", StringComparison.OrdinalIgnoreCase)
                        || combined.Contains("USING COVERING INDEX", StringComparison.OrdinalIgnoreCase);
        var hasScan = combined.Contains("SCAN ", StringComparison.OrdinalIgnoreCase)
                      && !combined.Contains("SCAN CONSTANT ROW", StringComparison.OrdinalIgnoreCase);
        var tempTree = combined.Contains("TEMP B-TREE", StringComparison.OrdinalIgnoreCase);
        string? warning = null;
        if (hasScan && !usesIndex)
        {
            warning = "查询存在全表扫描且未命中索引，建议补充组合索引或收窄条件";
        }
        else if (tempTree)
        {
            warning = "查询使用临时 B 树排序/分组，数据量大时需关注延迟";
        }

        return new QueryPlanFinding(query.Name, query.Scope, query.Sql, usesIndex, hasScan, tempTree, details, warning);
    }

    public static int CountIndexes(DbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != System.Data.ConnectionState.Open;
        if (shouldClose)
        {
            connection.Open();
        }

        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_autoindex_%'";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
        finally
        {
            if (shouldClose)
            {
                connection.Close();
            }
        }
    }
}
