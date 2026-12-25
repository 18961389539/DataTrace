using System.Globalization;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

/// <summary>品牌通信限制画像：把能力表硬上限、兼容矩阵已知限制与读取优化的注意点放在一处。</summary>
public sealed record PlcBrandCommunicationLimit(
    PlcBrand Brand,
    string BrandName,
    string Model,
    string ProtocolVersion,
    int MaxWordsPerRead,
    int MaxWordsPerWrite,
    int MaxBatchLength,
    bool SupportsBitAddress,
    bool SupportsBatchRead,
    bool PendingHardwareVerification,
    string VerificationStatusText,
    string AddressSyntax,
    IReadOnlyList<string> Limitations)
{
    public string LimitSummary => $"单次最多 {MaxWordsPerRead} 字 · 批量条目上限 {MaxBatchLength} 条";
}

public static class PlcBrandCommunicationLimits
{
    public static PlcBrandCommunicationLimit For(PlcBrand brand)
    {
        var capabilities = PlcCapabilities.For(brand);
        var entry = PlcDriverCompatibilityMatrix.For(brand);
        var limitations = entry.KnownLimitations.ToList();
        AddIfMissing(limitations, "单次读取上限 " + capabilities.MaxWordsPerRead + " 字；超过上限的合并块会被自动拆分。");
        switch (brand)
        {
            case PlcBrand.MitsubishiMc3E:
                AddIfMissing(limitations, "优化候选的分块大小不会超过 960 字；位地址不进入采集读计划。");
                break;
            case PlcBrand.SiemensS7:
                AddIfMissing(limitations, "偏移单位为字节，ReadPlanBuilder 不做跨请求合簇，调整合并间隙通常不会减少读取块数。");
                break;
            case PlcBrand.ModbusTcp:
            case PlcBrand.InovanceH5U:
            case PlcBrand.XinjeModbusTcp:
                AddIfMissing(limitations, "只读离散/输入区；单次最多 125 字，合并时应避免跨越不连续区或超出从站响应预算。");
                break;
            case PlcBrand.OmronFins:
                AddIfMissing(limitations, "单次最多 999 字；大块读取可能增加单次响应时间，需结合现场实测选择分块大小。");
                break;
            case PlcBrand.KeyenceKv:
                AddIfMissing(limitations, "上位链路 ASCII 协议，单次最多 160 字，命令以 CR 结束，默认端口 8501。");
                break;
            case PlcBrand.Simulator:
                AddIfMissing(limitations, "仅用于测试与演示，不支持真实网络时序；优化结果需在实机验证。");
                break;
        }

        return new PlcBrandCommunicationLimit(
            brand,
            BrandDisplayName(brand),
            entry.Model,
            entry.ProtocolVersion,
            capabilities.MaxWordsPerRead,
            capabilities.MaxWordsPerWrite,
            capabilities.MaxBatchLength,
            capabilities.SupportsBitAddress,
            capabilities.Supports(PlcCapability.BatchRead),
            entry.PendingHardwareVerification,
            entry.VerificationStatusText,
            entry.AddressSyntax,
            limitations.Distinct(StringComparer.Ordinal).ToList());
    }

    public static IReadOnlyList<PlcBrandCommunicationLimit> All
        => Enum.GetValues<PlcBrand>().Select(For).ToList();

    public static string BrandDisplayName(PlcBrand brand) => brand switch
    {
        PlcBrand.Simulator => "模拟器",
        PlcBrand.MitsubishiMc3E => "三菱 MC 3E",
        PlcBrand.SiemensS7 => "西门子 S7",
        PlcBrand.ModbusTcp => "Modbus TCP",
        PlcBrand.InovanceH5U => "汇川 H5U (Modbus TCP)",
        PlcBrand.XinjeModbusTcp => "信捷网口 (Modbus TCP)",
        PlcBrand.OmronFins => "欧姆龙 FINS",
        PlcBrand.KeyenceKv => "基恩士 KV 上位链路",
        _ => brand.ToString()
    };

    private static void AddIfMissing(List<string> target, string note)
    {
        if (!target.Any(existing => string.Equals(existing.Trim(), note, StringComparison.Ordinal)))
        {
            target.Add(note);
        }
    }
}

/// <summary>一个候选读取计划（合并间隙 + 单次分块大小）的静态成本评估。</summary>
public sealed record PlcReadPlanCandidate(
    string Key,
    string Name,
    int MergeGapWords,
    int MaxWordsPerRead,
    int PointCount,
    int BlockCount,
    int TotalWordsRead,
    int UsefulWordCount,
    int IdleWordCount,
    int MaxBlockWords,
    double EstimatedCost,
    double EstimatedAverageMs,
    double EstimatedP95Ms,
    bool IsBaseline)
{
    public bool IsRecommended { get; init; }

    public double IdleRatio => TotalWordsRead <= 0 ? 0 : (double)IdleWordCount / TotalWordsRead;

    public double IdleExtraCostUnits => IdleWordCount;

    public string Summary => $"{MergeGapWords} 字间隙 / {MaxWordsPerRead} 字分块 · {BlockCount} 次读取 · 读 {TotalWordsRead} 字";
}

/// <summary>读取空闲地址（合并间隙/分块对齐产生的额外字）带来的成本评估。</summary>
public sealed record PlcIdleCostAssessment(
    int UsefulWordCount,
    int TotalWordsRead,
    int IdleWordCount,
    double IdleRatio,
    double IdleExtraCostUnits,
    double IdleShareOfUsefulPercent,
    string Summary);

/// <summary>同一合并间隙下不同分块大小的横向对比行。</summary>
public sealed record PlcReadBlockSizeComparisonRow(
    int MaxWordsPerRead,
    int MergeGapWords,
    int BlockCount,
    int TotalWordsRead,
    int IdleWordCount,
    int MaxBlockWords,
    double EstimatedCost,
    bool IsBaseline,
    bool IsRecommended);

/// <summary>一条 PLC 连接的智能读取计划分析：候选方案、分块对比、空闲地址成本、品牌限制与推荐。</summary>
public sealed record PlcReadOptimizationAnalysis(
    int PlcConnectionId,
    string PlcName,
    PlcBrand Brand,
    PlcBrandCommunicationLimit BrandLimit,
    int StationCount,
    int PointCount,
    int UsefulWordCount,
    PlcReadPlanCandidate Baseline,
    PlcReadPlanCandidate Recommended,
    IReadOnlyList<PlcReadPlanCandidate> Candidates,
    IReadOnlyList<PlcReadBlockSizeComparisonRow> BlockSizeComparisons,
    int BlockSizeComparisonGapWords,
    PlcIdleCostAssessment BaselineIdleCost,
    PlcIdleCostAssessment RecommendedIdleCost,
    bool CanImprove,
    string RecommendationReason,
    double EstimatedCostSavingPercent,
    int ReducibleBlocks,
    int ExtraIdleWords,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string> Errors);

/// <summary>受控只读实测后的参数推荐。</summary>
public sealed record PlcMeasuredRecommendation(
    string CandidateKey,
    string CandidateName,
    int MergeGapWords,
    int MaxWordsPerRead,
    bool Adopted,
    string Reason,
    double? BaselineAverageMs,
    double? RecommendedAverageMs,
    double? BaselineP95Ms,
    double? RecommendedP95Ms,
    double AverageImprovementPercent,
    double P95ImprovementPercent);

/// <summary>
/// 智能 PLC 通信优化分析：在现有读计划编译与分块能力之上自动生成多种候选读取计划，
/// 对比不同合并间隙与分块大小，量化空闲地址额外读取成本，并结合现场受控实测数据推荐参数。
/// 只做只读分析与建议，不自动修改配置。
/// </summary>
public static class PlcReadOptimizationAnalyzer
{
    public const int RequestOverheadUnits = PlcReadPlanAnalyzer.RequestOverheadUnits;

    private static readonly int[] GapOptions = [0, 4, 8, 16, 32, 64, 128, 256];

    public static PlcReadOptimizationAnalysis Analyze(
        PlcConnection connection,
        IEnumerable<Station> stations,
        PlcTrafficView? traffic = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);
        var connectedStations = stations
            .Where(station => station.PlcConnectionId == connection.Id)
            .OrderBy(station => station.Sequence)
            .ThenBy(station => station.Id)
            .ToList();
        var brandLimit = PlcBrandCommunicationLimits.For(connection.Brand);
        var maxWords = Math.Max(1, brandLimit.MaxWordsPerRead);
        var currentGap = Math.Max(0, connection.MergeGapWords);
        var errors = new List<string>();
        var requestGroups = new List<IReadOnlyList<AddressReadRequest>>();
        foreach (var station in connectedStations)
        {
            try
            {
                var plan = StationAcquisitionPlanner.Compile(station, connection);
                var requests = plan.Requests.Values.ToList();
                if (requests.Count > 0)
                {
                    requestGroups.Add(requests);
                }
            }
            catch (Exception ex) when (ex is PlcDriverException or ArgumentException)
            {
                errors.Add($"{station.Code}: {ex.Message}");
            }
        }

        if (requestGroups.Count == 0)
        {
            var empty = new PlcReadPlanCandidate(
                "empty", "当前方案", currentGap, maxWords, 0, 0, 0, 0, 0, 0, 0, 0, 0, true)
            {
                IsRecommended = true
            };
            var emptyIdle = AssessIdleCost(0, 0);
            var emptyReason = errors.Count == 0
                ? "该 PLC 下还没有可参与读取计划的启用点位，配置点位后会自动生成候选读取计划。"
                : $"读取计划尚无法编译：{string.Join("；", errors.Take(3))}";
            return new PlcReadOptimizationAnalysis(
                connection.Id,
                connection.Name,
                connection.Brand,
                brandLimit,
                connectedStations.Count,
                0,
                0,
                empty,
                empty,
                [empty],
                [],
                currentGap,
                emptyIdle,
                emptyIdle,
                false,
                emptyReason,
                0,
                0,
                0,
                [BrandOptimizationNote(connection.Brand)],
                errors);
        }

        var pointCount = requestGroups.Sum(requests => requests.Count);
        var usefulWords = requestGroups.Sum(requests => requests.Sum(request => request.WordCount));
        var definitions = new List<PlanDefinition>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        PlanDefinition Add(string name, int gap, int blockSize, bool isBaseline)
        {
            var normalizedGap = Math.Max(0, gap);
            var normalizedBlock = Math.Max(1, Math.Min(maxWords, blockSize));
            var key = $"gap-{normalizedGap}-words-{normalizedBlock}";
            var existing = definitions.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return existing;
            }

            var stats = EvaluatePlan(requestGroups, normalizedBlock, normalizedGap);
            var definition = new PlanDefinition(
                key, name, normalizedGap, normalizedBlock, stats, stats.Cost, isBaseline);
            if (keys.Add(key))
            {
                definitions.Add(definition);
            }

            return definition;
        }

        var baselineDefinition = Add("当前方案", currentGap, maxWords, isBaseline: true);
        foreach (var gap in GapOptions)
        {
            if (gap == currentGap)
            {
                continue;
            }

            Add($"合并间隙 {gap} 字", gap, maxWords, isBaseline: false);
        }

        var bestGap = definitions
            .OrderBy(item => item.EstimatedCost)
            .ThenBy(item => item.Stats.BlockCount)
            .ThenBy(item => item.Gap == currentGap ? 0 : 1)
            .ThenBy(item => item.Gap)
            .First()
            .Gap;
        var blockSizes = new List<int> { maxWords };
        AddDistinct(blockSizes, Math.Max(1, maxWords / 2));
        AddDistinct(blockSizes, Math.Max(1, maxWords / 4));
        foreach (var blockSize in blockSizes.Where(size => size != maxWords))
        {
            Add($"分块 {blockSize} 字（间隙 {bestGap} 字）", bestGap, blockSize, isBaseline: false);
        }

        var recommendedDefinition = definitions
            .OrderBy(item => item.EstimatedCost)
            .ThenBy(item => item.Stats.BlockCount)
            .ThenBy(item => item.IsBaseline ? 0 : 1)
            .ThenBy(item => item.Gap)
            .ThenBy(item => item.BlockSize)
            .First();
        var recommendedKey = recommendedDefinition.Key;
        var baselineStats = baselineDefinition.Stats;

        var hasTrafficAverage = traffic is { TotalCount: > 0, AverageDurationMs: > 0 };
        var hasTrafficP95 = traffic is { TotalCount: > 0, P95DurationMs: > 0 };
        var baselineCost = Math.Max(1d, baselineDefinition.EstimatedCost);
        var fallbackBaselineAverage = EstimateAverageMs(baselineStats);
        var baselineAverage = hasTrafficAverage ? traffic!.AverageDurationMs : fallbackBaselineAverage;
        var baselineP95 = hasTrafficP95 ? traffic!.P95DurationMs : baselineAverage * 1.45;
        var candidates = definitions.Select(definition =>
        {
            var scale = definition.EstimatedCost / baselineCost;
            var predictedAverage = hasTrafficAverage
                ? baselineAverage * scale
                : EstimateAverageMs(definition.Stats);
            var predictedP95 = hasTrafficP95
                ? baselineP95 * scale
                : predictedAverage * 1.45;
            var idle = Math.Max(0, definition.Stats.TotalWords - usefulWords);
            return new PlcReadPlanCandidate(
                definition.Key,
                definition.Name,
                definition.Gap,
                definition.BlockSize,
                pointCount,
                definition.Stats.BlockCount,
                definition.Stats.TotalWords,
                usefulWords,
                idle,
                definition.Stats.MaxBlockWords,
                definition.EstimatedCost,
                Math.Round(predictedAverage, 2),
                Math.Round(predictedP95, 2),
                definition.IsBaseline)
            {
                IsRecommended = string.Equals(definition.Key, recommendedKey, StringComparison.OrdinalIgnoreCase)
            };
        }).ToList();
        var baseline = candidates.Single(candidate => candidate.IsBaseline);
        var recommended = candidates.Single(candidate => candidate.IsRecommended);
        var canImprove = recommended.Key != baseline.Key
                         && (recommended.EstimatedCost < baseline.EstimatedCost - 0.001
                             || recommended.BlockCount < baseline.BlockCount);
        var baselineIdleCost = AssessIdleCost(usefulWords, baseline.TotalWordsRead);
        var recommendedIdleCost = AssessIdleCost(usefulWords, recommended.TotalWordsRead);
        var comparisonRows = candidates
            .Where(candidate => candidate.MergeGapWords == bestGap && blockSizes.Contains(candidate.MaxWordsPerRead))
            .OrderByDescending(candidate => candidate.MaxWordsPerRead)
            .Select(candidate => new PlcReadBlockSizeComparisonRow(
                candidate.MaxWordsPerRead,
                candidate.MergeGapWords,
                candidate.BlockCount,
                candidate.TotalWordsRead,
                candidate.IdleWordCount,
                candidate.MaxBlockWords,
                candidate.EstimatedCost,
                candidate.IsBaseline,
                candidate.IsRecommended))
            .ToList();
        var costSavingPercent = baseline.EstimatedCost > 0
            ? Math.Max(0, (baseline.EstimatedCost - recommended.EstimatedCost) / baseline.EstimatedCost * 100)
            : 0;
        var notes = new List<string>
        {
            "估算成本 = 读取次数 × " + RequestOverheadUnits + " + 总读取字数；实际耗时受网络、PLC 扫描周期与单次响应大小影响，请以受控只读实测为准。",
            BrandOptimizationNote(connection.Brand)
        };
        if (canImprove && recommended.IdleWordCount > baseline.IdleWordCount)
        {
            notes.Add($"推荐方案一次多读 {recommended.IdleWordCount - baseline.IdleWordCount} 个空闲字，但减少 {baseline.BlockCount - recommended.BlockCount} 次请求，估算总成本更低；是否真正更快需现场实测确认。");
        }

        var reason = canImprove
            ? $"当前方案 {baseline.BlockCount} 次请求 / 读 {baseline.TotalWordsRead} 字（空闲 {baseline.IdleWordCount} 字），估算成本 {baseline.EstimatedCost:0}；推荐「{recommended.Name}」{recommended.BlockCount} 次请求 / 读 {recommended.TotalWordsRead} 字（空闲 {recommended.IdleWordCount} 字），预计成本降低 {costSavingPercent:0.#}%、减少 {Math.Max(0, baseline.BlockCount - recommended.BlockCount)} 次请求。修改配置前请在受控调试窗口完成只读实测验证。"
            : $"当前读取计划已是候选中估算成本最低（{baseline.BlockCount} 次请求 / 读 {baseline.TotalWordsRead} 字，空闲 {baseline.IdleWordCount} 字），无需调整合并间隙或分块大小；如现场耗时偏高，可在受控调试窗口实测确认。";

        return new PlcReadOptimizationAnalysis(
            connection.Id,
            connection.Name,
            connection.Brand,
            brandLimit,
            connectedStations.Count,
            pointCount,
            usefulWords,
            baseline,
            recommended,
            candidates,
            comparisonRows,
            bestGap,
            baselineIdleCost,
            recommendedIdleCost,
            canImprove,
            reason,
            Math.Round(costSavingPercent, 1),
            Math.Max(0, baseline.BlockCount - recommended.BlockCount),
            recommended.IdleWordCount - baseline.IdleWordCount,
            notes,
            errors);
    }

    /// <summary>根据现场受控只读实测结果推荐参数；只有实测收益达到阈值才改变当前参数。</summary>
    public static PlcMeasuredRecommendation RecommendFromMeasurement(
        PlcReadOptimizationAnalysis analysis,
        PlcReadPlanVerificationResult verification)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(verification);
        var measured = verification.Candidates
            .Where(result => result.Ok && result.TotalWordsRead >= 0)
            .ToList();
        if (measured.Count == 0)
        {
            return new PlcMeasuredRecommendation(
                analysis.Baseline.Key,
                analysis.Baseline.Name,
                analysis.Baseline.MergeGapWords,
                analysis.Baseline.MaxWordsPerRead,
                false,
                "受控实测没有成功样本，暂保留当前参数，请检查 PLC 状态或调试窗口预算后重试。",
                null, null, null, null, 0, 0);
        }

        var baselineMeasured = measured.FirstOrDefault(result =>
            string.Equals(result.CandidateKey, analysis.Baseline.Key, StringComparison.OrdinalIgnoreCase));
        var fastest = measured
            .OrderBy(result => result.AverageDurationMs)
            .ThenBy(result => result.P95DurationMs)
            .ThenBy(result => result.RequestCount)
            .First();
        if (baselineMeasured is not null
            && string.Equals(fastest.CandidateKey, baselineMeasured.CandidateKey, StringComparison.OrdinalIgnoreCase))
        {
            return new PlcMeasuredRecommendation(
                analysis.Baseline.Key,
                analysis.Baseline.Name,
                analysis.Baseline.MergeGapWords,
                analysis.Baseline.MaxWordsPerRead,
                false,
                $"现场实测当前方案平均 {baselineMeasured.AverageDurationMs:0.#} ms / P95 {baselineMeasured.P95DurationMs:0.#} ms，为已测候选中最快，保留当前参数。",
                baselineMeasured.AverageDurationMs,
                baselineMeasured.AverageDurationMs,
                baselineMeasured.P95DurationMs,
                baselineMeasured.P95DurationMs,
                0,
                0);
        }

        if (baselineMeasured is null)
        {
            var candidate = FindCandidate(analysis, fastest.CandidateKey) ?? analysis.Recommended;
            return new PlcMeasuredRecommendation(
                fastest.CandidateKey,
                candidate.Name,
                candidate.MergeGapWords,
                candidate.MaxWordsPerRead,
                true,
                $"现场实测「{candidate.Name}」平均 {fastest.AverageDurationMs:0.#} ms / P95 {fastest.P95DurationMs:0.#} ms；当前方案未在本次窗口内完成实测，建议先按实测最快候选评估。",
                null,
                fastest.AverageDurationMs,
                null,
                fastest.P95DurationMs,
                0,
                0);
        }

        var averageImprovement = baselineMeasured.AverageDurationMs > 0
            ? (baselineMeasured.AverageDurationMs - fastest.AverageDurationMs) / baselineMeasured.AverageDurationMs * 100
            : 0;
        var p95Improvement = baselineMeasured.P95DurationMs > 0
            ? (baselineMeasured.P95DurationMs - fastest.P95DurationMs) / baselineMeasured.P95DurationMs * 100
            : 0;
        var p95Worse = baselineMeasured.P95DurationMs > 0
                       && fastest.P95DurationMs > baselineMeasured.P95DurationMs * 1.05;
        var adopt = !p95Worse && (averageImprovement >= 5 || p95Improvement >= 10);
        if (!adopt)
        {
            return new PlcMeasuredRecommendation(
                analysis.Baseline.Key,
                analysis.Baseline.Name,
                analysis.Baseline.MergeGapWords,
                analysis.Baseline.MaxWordsPerRead,
                false,
                $"现场实测「{fastest.CandidateName}」平均 {fastest.AverageDurationMs:0.#} ms、P95 {fastest.P95DurationMs:0.#} ms，较当前方案收益不足或 P95 变差，保留当前参数。",
                baselineMeasured.AverageDurationMs,
                fastest.AverageDurationMs,
                baselineMeasured.P95DurationMs,
                fastest.P95DurationMs,
                Math.Round(averageImprovement, 1),
                Math.Round(p95Improvement, 1));
        }

        var adopted = FindCandidate(analysis, fastest.CandidateKey) ?? analysis.Recommended;
        return new PlcMeasuredRecommendation(
            fastest.CandidateKey,
            adopted.Name,
            adopted.MergeGapWords,
            adopted.MaxWordsPerRead,
            true,
            $"现场实测：「{adopted.Name}」平均 {fastest.AverageDurationMs:0.#} ms（较当前降低 {averageImprovement:0.#}%）、P95 {fastest.P95DurationMs:0.#} ms（较当前降低 {p95Improvement:0.#}%），推荐采用合并间隙 {adopted.MergeGapWords} 字、分块 {adopted.MaxWordsPerRead} 字。",
            baselineMeasured.AverageDurationMs,
            fastest.AverageDurationMs,
            baselineMeasured.P95DurationMs,
            fastest.P95DurationMs,
            Math.Round(averageImprovement, 1),
            Math.Round(p95Improvement, 1));
    }

    private static PlcReadPlanCandidate? FindCandidate(PlcReadOptimizationAnalysis analysis, string key)
        => analysis.Candidates.FirstOrDefault(candidate =>
            string.Equals(candidate.Key, key, StringComparison.OrdinalIgnoreCase));

    private static PlcIdleCostAssessment AssessIdleCost(int usefulWords, int totalWords)
    {
        var useful = Math.Max(0, usefulWords);
        var total = Math.Max(0, totalWords);
        var idle = Math.Max(0, total - useful);
        var ratio = total <= 0 ? 0 : (double)idle / total;
        var share = useful <= 0 ? 0 : (double)idle / useful * 100;
        var summary = total == 0
            ? "尚无可读取点位，无法评估空闲地址读取成本。"
            : $"共读取 {total} 字，其中有效 {useful} 字、空闲 {idle} 字（{ratio * 100:0.#}%）；读取空闲地址带来约 {idle} 个额外成本单位，相对仅读有效点位多 {share:0.#}%。";
        return new PlcIdleCostAssessment(
            useful,
            total,
            idle,
            ratio,
            idle,
            share,
            summary);
    }

    private static PlanStats EvaluatePlan(
        IReadOnlyList<IReadOnlyList<AddressReadRequest>> requestGroups,
        int maxWordsPerRead,
        int mergeGapWords)
    {
        var blocks = 0;
        var totalWords = 0;
        var maxBlockWords = 0;
        foreach (var requests in requestGroups)
        {
            var plan = ReadPlanBuilder.Build(requests, maxWordsPerRead, mergeGapWords);
            blocks += plan.Blocks.Count;
            foreach (var block in plan.Blocks)
            {
                totalWords += block.WordCount;
                if (block.WordCount > maxBlockWords)
                {
                    maxBlockWords = block.WordCount;
                }
            }
        }

        var cost = blocks * (double)RequestOverheadUnits + totalWords;
        return new PlanStats(blocks, totalWords, maxBlockWords, cost);
    }

    private static double EstimateAverageMs(PlanStats stats)
        => stats.BlockCount == 0 ? 0 : Math.Round(stats.BlockCount * 2.5 + stats.TotalWords * 0.05, 2);

    private static string BrandOptimizationNote(PlcBrand brand) => brand switch
    {
        PlcBrand.SiemensS7 => "西门子 S7：字节偏移语义，读计划不做跨请求合簇，合并间隙候选主要用于对比读取字数与分块拆分。",
        PlcBrand.ModbusTcp => "Modbus TCP：单次读取硬上限 125 字，候选计划不会超过该上限。",
        PlcBrand.InovanceH5U => "汇川 H5U (Modbus TCP)：单次读取硬上限 125 字，候选计划不会超过该上限。",
        PlcBrand.XinjeModbusTcp => "信捷网口 (Modbus TCP)：单次读取硬上限 125 字，候选计划不会超过该上限。",
        PlcBrand.KeyenceKv => "基恩士 KV 上位链路：单次读取硬上限 160 字，ASCII 命令逐条响应。",
        PlcBrand.MitsubishiMc3E => "三菱 MC 3E：单次读取硬上限 960 字，大块读取需关注单次响应耗时。",
        PlcBrand.OmronFins => "欧姆龙 FINS：单次读取硬上限 999 字，大块读取需现场实测确认响应时间。",
        PlcBrand.Simulator => "模拟器仅用于验证算法，不能代表真实 PLC 网络时序。",
        _ => "读取优化候选受品牌通信能力上限约束。"
    };

    private static void AddDistinct(List<int> values, int value)
    {
        if (value > 0 && !values.Contains(value))
        {
            values.Add(value);
        }
    }

    private sealed record PlanStats(int BlockCount, int TotalWords, int MaxBlockWords, double Cost);

    private sealed record PlanDefinition(
        string Key,
        string Name,
        int Gap,
        int BlockSize,
        PlanStats Stats,
        double EstimatedCost,
        bool IsBaseline);
}
