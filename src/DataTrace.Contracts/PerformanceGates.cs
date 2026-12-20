namespace DataTrace.Contracts;

public enum PerformanceMetricKind
{
    SinglePieceCollection = 0,
    PlcRead = 1,
    DatabaseCommit = 2,
    Query = 3,
    ReportGeneration = 4,
    FirstPageLoad = 5,
    McpResponse = 6,
    MemoryGrowth = 7,
    LogGrowth = 8
}

public sealed record PerformanceBaseline(
    PerformanceMetricKind Kind,
    double Limit,
    string Unit,
    string Description,
    double RegressionTolerancePercent = 20);

public sealed record PerformanceMeasurement(
    PerformanceMetricKind Kind,
    double Value,
    string? Source = null);

public sealed record PerformanceGateResult(
    PerformanceMetricKind Kind,
    double Value,
    PerformanceBaseline Baseline,
    bool Passed,
    string? Message = null);

public sealed record PerformanceGateReport(IReadOnlyList<PerformanceGateResult> Results)
{
    public bool Passed => Results.Count > 0 && Results.All(r => r.Passed);
    public IReadOnlyList<PerformanceGateResult> Failures => Results.Where(r => !r.Passed).ToList();
}

/// <summary>
/// 性能门禁基线：单件采集、PLC 读取、数据库提交、查询、报表生成、页面首屏、MCP 响应、内存与日志增长。
/// 单位为毫秒（时间类）或 MB（内存/日志增长）；超过基线即判定失败。
/// </summary>
public static class PerformanceGates
{
    public static readonly IReadOnlyDictionary<PerformanceMetricKind, PerformanceBaseline> DefaultBaselines =
        new Dictionary<PerformanceMetricKind, PerformanceBaseline>
        {
            [PerformanceMetricKind.SinglePieceCollection] = new(PerformanceMetricKind.SinglePieceCollection, 500, "ms", "单件采集耗时"),
            [PerformanceMetricKind.PlcRead] = new(PerformanceMetricKind.PlcRead, 200, "ms", "PLC 读取耗时"),
            [PerformanceMetricKind.DatabaseCommit] = new(PerformanceMetricKind.DatabaseCommit, 200, "ms", "数据库提交耗时"),
            [PerformanceMetricKind.Query] = new(PerformanceMetricKind.Query, 3000, "ms", "查询耗时"),
            [PerformanceMetricKind.ReportGeneration] = new(PerformanceMetricKind.ReportGeneration, 5000, "ms", "报表生成耗时"),
            [PerformanceMetricKind.FirstPageLoad] = new(PerformanceMetricKind.FirstPageLoad, 5000, "ms", "页面首屏时间"),
            [PerformanceMetricKind.McpResponse] = new(PerformanceMetricKind.McpResponse, 1000, "ms", "MCP 响应时间"),
            [PerformanceMetricKind.MemoryGrowth] = new(PerformanceMetricKind.MemoryGrowth, 256, "MB", "内存增长"),
            [PerformanceMetricKind.LogGrowth] = new(PerformanceMetricKind.LogGrowth, 128, "MB", "日志增长量")
        };

    public static PerformanceGateReport Evaluate(IEnumerable<PerformanceMeasurement> measurements)
    {
        var byKind = measurements
            .GroupBy(m => m.Kind)
            .ToDictionary(g => g.Key, g => g.Last().Value);
        var results = new List<PerformanceGateResult>();
        foreach (var (kind, baseline) in DefaultBaselines)
        {
            if (!byKind.TryGetValue(kind, out var value))
            {
                results.Add(new PerformanceGateResult(kind, double.NaN, baseline, false,
                    $"缺少性能指标：{baseline.Description}"));
                continue;
            }
            var passed = double.IsFinite(value) && value >= 0 && value <= baseline.Limit;
            results.Add(new PerformanceGateResult(kind, value, baseline, passed,
                passed ? null : $"{baseline.Description}={value:0.##}{baseline.Unit} 超过门禁 {baseline.Limit:0.##}{baseline.Unit}"));
        }
        return new PerformanceGateReport(results.OrderBy(r => r.Kind).ToList());
    }

    public static PerformanceGateReport Evaluate(IEnumerable<PerformanceMeasurement> measurements, IEnumerable<PerformanceBaseline> baselines)
    {
        var map = baselines.ToDictionary(b => b.Kind, b => b.Limit);
        var values = measurements.GroupBy(m => m.Kind).ToDictionary(g => g.Key, g => g.Last().Value);
        var results = new List<PerformanceGateResult>();
        foreach (var (kind, limit) in map)
        {
            var baseline = DefaultBaselines.TryGetValue(kind, out var def)
                ? def with { Limit = limit }
                : new PerformanceBaseline(kind, limit, "ms", kind.ToString());
            if (!values.TryGetValue(kind, out var value))
            {
                results.Add(new PerformanceGateResult(kind, double.NaN, baseline, false, $"缺少性能指标：{kind}"));
                continue;
            }
            var passed = double.IsFinite(value) && value >= 0 && value <= limit;
            results.Add(new PerformanceGateResult(kind, value, baseline, passed,
                passed ? null : $"{baseline.Description}={value:0.##} 超过基线 {limit:0.##}"));
        }
        return new PerformanceGateReport(results.OrderBy(r => r.Kind).ToList());
    }
}
