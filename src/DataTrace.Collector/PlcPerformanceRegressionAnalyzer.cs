using DataTrace.Application.Realtime;
using DataTrace.Domain.Entities;

namespace DataTrace.Collector;

public enum PlcPerformanceTrendStatus
{
    NoBaseline = 0,
    InsufficientSamples = 1,
    Stable = 2,
    Improved = 3,
    PlanChanged = 4,
    Regressing = 5
}

/// <summary>优化后的性能基线：记录实测候选参数、读取块数、总字数与实测平均/P95 耗时。</summary>
public sealed record PlcPerformanceBaseline(
    int PlcConnectionId,
    string PlcName,
    string CandidateKey,
    string CandidateName,
    int MergeGapWords,
    int MaxWordsPerRead,
    int PointCount,
    int BlockCount,
    int TotalWordsRead,
    double AverageDurationMs,
    double P95DurationMs,
    DateTime RecordedAt,
    string RecordedBy);

/// <summary>当前读取计划/实时通信表现与优化后基线的对比结论。</summary>
public sealed record PlcPerformanceRegressionReport(
    PlcPerformanceTrendStatus Status,
    string StatusText,
    string Summary,
    PlcPerformanceBaseline? Baseline,
    int CurrentBlockCount,
    int CurrentTotalWordsRead,
    int PointCount,
    int ObservedSamples,
    double CurrentAverageMs,
    double CurrentP95Ms,
    double AverageDeltaPercent,
    double P95DeltaPercent,
    IReadOnlyList<string> Reasons)
{
    public bool IsRegressing => Status == PlcPerformanceTrendStatus.Regressing;

    public bool HasBaseline => Baseline is not null;
}

/// <summary>
/// 优化后性能退化监控：把实测基线（参数、块数、平均/P95）与当前读取计划及实时通信样本比较。
/// 阈值：平均耗时超过基线 25% 且至少多 5 ms，或 P95 超过基线 30% 且至少多 10 ms，或读取块数增加，判定为退化。
/// </summary>
public static class PlcPerformanceRegressionAnalyzer
{
    public const int DefaultMinimumSamples = 20;
    public const double AverageRegressionRatio = 1.25;
    public const double P95RegressionRatio = 1.30;
    public const double AverageRegressionMinDeltaMs = 5;
    public const double P95RegressionMinDeltaMs = 10;
    public const double AverageImprovementRatio = 0.80;
    public const double P95ImprovementRatio = 0.85;

    public static PlcPerformanceBaseline CreateBaseline(
        PlcReadOptimizationAnalysis analysis,
        PlcCandidateVerificationResult measured,
        string recordedBy,
        DateTime? recordedAt = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(measured);
        var candidate = analysis.Candidates.FirstOrDefault(item =>
                            string.Equals(item.Key, measured.CandidateKey, StringComparison.OrdinalIgnoreCase))
                        ?? analysis.Recommended;
        return new PlcPerformanceBaseline(
            analysis.PlcConnectionId,
            analysis.PlcName,
            candidate.Key,
            candidate.Name,
            candidate.MergeGapWords,
            candidate.MaxWordsPerRead,
            candidate.PointCount,
            candidate.BlockCount,
            candidate.TotalWordsRead,
            measured.AverageDurationMs,
            measured.P95DurationMs,
            recordedAt ?? DateTime.Now,
            string.IsNullOrWhiteSpace(recordedBy) ? "未知用户" : recordedBy.Trim());
    }

    public static PlcPerformanceRegressionReport Evaluate(
        PlcPerformanceBaseline? baseline,
        PlcReadOptimizationAnalysis? analysis,
        PlcTrafficView? traffic,
        int minimumSamples = DefaultMinimumSamples)
    {
        var minimum = Math.Max(1, minimumSamples);
        var currentBlocks = analysis?.Baseline.BlockCount ?? 0;
        var currentWords = analysis?.Baseline.TotalWordsRead ?? 0;
        var pointCount = analysis?.PointCount ?? baseline?.PointCount ?? 0;
        var samples = traffic?.TotalCount ?? 0;
        var currentAverage = traffic?.AverageDurationMs ?? 0;
        var currentP95 = traffic?.P95DurationMs ?? 0;
        if (baseline is null)
        {
            return new PlcPerformanceRegressionReport(
                PlcPerformanceTrendStatus.NoBaseline,
                "尚无基线",
                "尚未记录优化后性能基线；完成受控只读验证并取得当前方案实测结果后会自动记录基线，用于监控后续是否退化。",
                null,
                currentBlocks,
                currentWords,
                pointCount,
                samples,
                currentAverage,
                currentP95,
                0,
                0,
                []);
        }

        var averageDelta = baseline.AverageDurationMs > 0
            ? (currentAverage - baseline.AverageDurationMs) / baseline.AverageDurationMs * 100
            : 0;
        var p95Delta = baseline.P95DurationMs > 0
            ? (currentP95 - baseline.P95DurationMs) / baseline.P95DurationMs * 100
            : 0;
        var reasons = new List<string>();
        var blockRegressed = analysis is not null && currentBlocks > baseline.BlockCount;
        if (blockRegressed)
        {
            reasons.Add($"读取块数由基线 {baseline.BlockCount} 块增加到 {currentBlocks} 块（可能增加了通信次数或配置被改动）");
        }

        var hasEnoughSamples = samples >= minimum;
        var averageRegressed = hasEnoughSamples
                               && baseline.AverageDurationMs > 0
                               && currentAverage > baseline.AverageDurationMs * AverageRegressionRatio
                               && currentAverage - baseline.AverageDurationMs >= AverageRegressionMinDeltaMs;
        if (averageRegressed)
        {
            reasons.Add($"实时平均耗时 {currentAverage:0.#} ms 高于基线 {baseline.AverageDurationMs:0.#} ms（{averageDelta:+0.#;-0.#;0}%）");
        }

        var p95Regressed = hasEnoughSamples
                           && baseline.P95DurationMs > 0
                           && currentP95 > baseline.P95DurationMs * P95RegressionRatio
                           && currentP95 - baseline.P95DurationMs >= P95RegressionMinDeltaMs;
        if (p95Regressed)
        {
            reasons.Add($"实时 P95 耗时 {currentP95:0.#} ms 高于基线 {baseline.P95DurationMs:0.#} ms（{p95Delta:+0.#;-0.#;0}%）");
        }

        if (blockRegressed || averageRegressed || p95Regressed)
        {
            return new PlcPerformanceRegressionReport(
                PlcPerformanceTrendStatus.Regressing,
                "性能退化",
                $"检测到优化后性能退化：{string.Join("；", reasons)}。建议重新执行受控只读验证并核对当前读取计划。",
                baseline,
                currentBlocks,
                currentWords,
                pointCount,
                samples,
                currentAverage,
                currentP95,
                Math.Round(averageDelta, 1),
                Math.Round(p95Delta, 1),
                reasons);
        }

        var paramsDiffer = analysis is not null
                           && (analysis.Baseline.MergeGapWords != baseline.MergeGapWords
                               || analysis.Baseline.MaxWordsPerRead != baseline.MaxWordsPerRead
                               || analysis.Baseline.BlockCount != baseline.BlockCount);
        if (paramsDiffer)
        {
            reasons.Add($"当前计划为合并间隙 {analysis!.Baseline.MergeGapWords} 字 / 分块 {analysis.Baseline.MaxWordsPerRead} 字 / {currentBlocks} 块；基线为合并间隙 {baseline.MergeGapWords} 字 / 分块 {baseline.MaxWordsPerRead} 字 / {baseline.BlockCount} 块");
            return new PlcPerformanceRegressionReport(
                PlcPerformanceTrendStatus.PlanChanged,
                "计划已变化",
                $"当前读取计划与实测基线不同（{string.Join("；", reasons)}），实时耗时尚未超过退化阈值；请重新执行受控验证并更新基线。",
                baseline,
                currentBlocks,
                currentWords,
                pointCount,
                samples,
                currentAverage,
                currentP95,
                Math.Round(averageDelta, 1),
                Math.Round(p95Delta, 1),
                reasons);
        }

        if (!hasEnoughSamples)
        {
            return new PlcPerformanceRegressionReport(
                PlcPerformanceTrendStatus.InsufficientSamples,
                "样本不足",
                $"实时通信样本 {samples}/{minimum} 次，尚不足以判断优化后是否退化；基线平均 {baseline.AverageDurationMs:0.#} ms / P95 {baseline.P95DurationMs:0.#} ms。",
                baseline,
                currentBlocks,
                currentWords,
                pointCount,
                samples,
                currentAverage,
                currentP95,
                Math.Round(averageDelta, 1),
                Math.Round(p95Delta, 1),
                reasons);
        }

        if (baseline.AverageDurationMs > 0
            && baseline.P95DurationMs > 0
            && currentAverage > 0
            && currentP95 > 0
            && currentAverage <= baseline.AverageDurationMs * AverageImprovementRatio
            && currentP95 <= baseline.P95DurationMs * P95ImprovementRatio)
        {
            return new PlcPerformanceRegressionReport(
                PlcPerformanceTrendStatus.Improved,
                "性能改善",
                $"优化后性能改善：实时平均 {currentAverage:0.#} ms（{averageDelta:+0.#;-0.#;0}%）、P95 {currentP95:0.#} ms（{p95Delta:+0.#;-0.#;0}%），均优于基线。",
                baseline,
                currentBlocks,
                currentWords,
                pointCount,
                samples,
                currentAverage,
                currentP95,
                Math.Round(averageDelta, 1),
                Math.Round(p95Delta, 1),
                reasons);
        }

        return new PlcPerformanceRegressionReport(
            PlcPerformanceTrendStatus.Stable,
            "性能稳定",
            $"优化后性能稳定：实时平均 {currentAverage:0.#} ms / P95 {currentP95:0.#} ms，未超过基线退化阈值（基线平均 {baseline.AverageDurationMs:0.#} ms / P95 {baseline.P95DurationMs:0.#} ms）。",
            baseline,
            currentBlocks,
            currentWords,
            pointCount,
            samples,
            currentAverage,
            currentP95,
            Math.Round(averageDelta, 1),
            Math.Round(p95Delta, 1),
            reasons);
    }
}
