using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

public sealed class PlcReadOptimizationTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0);

    private static PlcConnection Connection(PlcBrand brand = PlcBrand.KeyenceKv, int gap = 0) => new()
    {
        Id = 2,
        Name = "PLC02",
        Brand = brand,
        Host = "192.168.10.22",
        Port = 8501,
        TimeoutMs = 1000,
        MergeGapWords = gap,
        Enabled = true
    };

    private static Station Station(int tagCount = 11) => new()
    {
        Id = 10,
        PlcConnectionId = 2,
        Code = "ST010",
        Name = "压装站",
        Sequence = 1,
        TriggerAddress = "DM1000",
        TriggerValue = 1,
        PalletCodeAddress = "DM2000",
        PalletCodeDataType = PlcDataType.Int16,
        PalletCodeLength = 1,
        Enabled = true,
        Tags = Enumerable.Range(0, tagCount)
            .Select(index => new TagDefinition
            {
                Id = 100 + index,
                StationId = 10,
                Name = $"压力{index}",
                Address = $"DM{index * 10}",
                DataType = PlcDataType.Int16,
                Length = 1,
                Enabled = true
            })
            .ToList()
    };

    private static PlcTrafficView Traffic(double averageMs = 96, double p95Ms = 145, int total = 100)
        => new(
            2,
            "PLC02",
            TotalCount: total,
            FailureCount: 0,
            LastDurationMs: (long)averageMs,
            MaxDurationMs: (long)p95Ms,
            LastSuccessAt: Now,
            Recent: [],
            RecentFailures: [],
            AverageDurationMs: averageMs,
            P95DurationMs: p95Ms,
            P99DurationMs: p95Ms,
            TimeoutCount: 0,
            DisconnectCount: 0,
            ReconnectCount: 0);

    private static PlcReadPlanVerificationResult Verification(
        PlcReadOptimizationAnalysis analysis,
        double baselineAverage,
        double baselineP95,
        double recommendedAverage,
        double recommendedP95,
        bool includeBaseline = true,
        bool includeRecommended = true)
    {
        var results = new List<PlcCandidateVerificationResult>();
        if (includeBaseline)
        {
            results.Add(new PlcCandidateVerificationResult(
                analysis.Baseline.Key, analysis.Baseline.Name, true,
                analysis.Baseline.BlockCount, analysis.Baseline.TotalWordsRead,
                baselineAverage * Math.Max(1, analysis.Baseline.BlockCount),
                baselineAverage, baselineP95, baselineP95,
                Enumerable.Repeat((long)baselineAverage, Math.Max(1, analysis.Baseline.BlockCount)).ToList(),
                null));
        }

        if (includeRecommended)
        {
            results.Add(new PlcCandidateVerificationResult(
                analysis.Recommended.Key, analysis.Recommended.Name, true,
                analysis.Recommended.BlockCount, analysis.Recommended.TotalWordsRead,
                recommendedAverage * Math.Max(1, analysis.Recommended.BlockCount),
                recommendedAverage, recommendedP95, recommendedP95,
                Enumerable.Repeat((long)recommendedAverage, Math.Max(1, analysis.Recommended.BlockCount)).ToList(),
                null));
        }

        return new PlcReadPlanVerificationResult(
            2, "PLC02", Now, Now.AddSeconds(2), true, false, null, results,
            $"受控窗口完成 {results.Count} 个候选");
    }

    [Fact]
    public void Analyzer_generates_gap_and_block_candidates_and_quantifies_idle_read_cost()
    {
        var connection = Connection();
        var station = Station();
        var analysis = PlcReadOptimizationAnalyzer.Analyze(connection, [station], Traffic());

        Assert.Equal(PlcBrand.KeyenceKv, analysis.Brand);
        Assert.Equal(160, analysis.BrandLimit.MaxWordsPerRead);
        Assert.Equal(12, analysis.PointCount); // 11 个点位 + 托盘码
        Assert.Equal(12, analysis.UsefulWordCount);
        Assert.True(analysis.Baseline.IsBaseline);
        Assert.Equal(0, analysis.Baseline.MergeGapWords);
        Assert.Equal(12, analysis.Baseline.BlockCount);
        Assert.Equal(0, analysis.Baseline.IdleWordCount);

        Assert.True(analysis.Candidates.Count >= 6);
        Assert.Contains(analysis.Candidates, candidate => candidate.MergeGapWords == 16 && !candidate.IsBaseline);
        Assert.Contains(analysis.Candidates, candidate => candidate.MaxWordsPerRead == 80);
        Assert.Contains(analysis.Candidates, candidate => candidate.MaxWordsPerRead == 40);
        Assert.True(analysis.CanImprove);
        Assert.True(analysis.Recommended.IsRecommended);
        Assert.True(analysis.Recommended.BlockCount < analysis.Baseline.BlockCount);
        Assert.True(analysis.Recommended.EstimatedCost < analysis.Baseline.EstimatedCost);
        Assert.Contains("预计成本降低", analysis.RecommendationReason);
        Assert.Contains("受控调试窗口", analysis.RecommendationReason);
        Assert.True(analysis.EstimatedCostSavingPercent > 0);
        Assert.True(analysis.ReducibleBlocks > 0);

        // 推荐方案用更多空闲字换取更少请求：空闲成本必须单独量化，不能只看总字数。
        Assert.True(analysis.Recommended.IdleWordCount > analysis.Baseline.IdleWordCount);
        Assert.Equal(analysis.Recommended.TotalWordsRead - analysis.UsefulWordCount, analysis.RecommendedIdleCost.IdleWordCount);
        Assert.Equal(analysis.RecommendedIdleCost.IdleWordCount, analysis.RecommendedIdleCost.IdleExtraCostUnits);
        Assert.True(analysis.RecommendedIdleCost.IdleRatio > 0);
        Assert.Contains("空闲", analysis.RecommendedIdleCost.Summary);
        Assert.Contains("额外成本", analysis.RecommendedIdleCost.Summary);
        Assert.Equal(analysis.Recommended.IdleWordCount - analysis.Baseline.IdleWordCount, analysis.ExtraIdleWords);
        Assert.Contains(analysis.Notes, note => note.Contains("空闲字") && note.Contains("请求"));

        Assert.Equal(3, analysis.BlockSizeComparisons.Count);
        Assert.Equal(analysis.BlockSizeComparisonGapWords, analysis.BlockSizeComparisons[0].MergeGapWords);
        Assert.Equal(new[] { 160, 80, 40 }, analysis.BlockSizeComparisons.Select(row => row.MaxWordsPerRead).ToArray());
    }

    [Fact]
    public void Analyzer_uses_traffic_baseline_for_prediction_and_keeps_baseline_when_no_better_plan_exists()
    {
        var connection = Connection(gap: 16);
        var station = Station(tagCount: 1); // DM0 与托盘 DM2000 相距太远，合并间隙无法合并
        var traffic = Traffic(averageMs: 50, p95Ms: 80, total: 50);
        var analysis = PlcReadOptimizationAnalyzer.Analyze(connection, [station], traffic);

        Assert.Equal(50, analysis.Baseline.EstimatedAverageMs, 3);
        Assert.Equal(80, analysis.Baseline.EstimatedP95Ms, 3);
        Assert.False(analysis.CanImprove);
        Assert.Equal(analysis.Baseline.Key, analysis.Recommended.Key);
        Assert.True(analysis.Recommended.IsRecommended);
        Assert.Contains("已是候选中估算成本最低", analysis.RecommendationReason);
    }

    [Fact]
    public void Brand_limits_mark_protocol_hard_limits_and_known_restrictions()
    {
        var all = PlcBrandCommunicationLimits.All;
        Assert.Equal(Enum.GetValues<PlcBrand>().Length, all.Count);

        var keyence = PlcBrandCommunicationLimits.For(PlcBrand.KeyenceKv);
        Assert.Equal(160, keyence.MaxWordsPerRead);
        Assert.Contains("160", keyence.LimitSummary);
        Assert.Contains(keyence.Limitations, item => item.Contains("ASCII") && item.Contains("CR"));

        var modbus = PlcBrandCommunicationLimits.For(PlcBrand.ModbusTcp);
        Assert.Equal(125, modbus.MaxWordsPerRead);
        Assert.Contains(modbus.Limitations, item => item.Contains("只读") && item.Contains("125"));

        var mitsubishi = PlcBrandCommunicationLimits.For(PlcBrand.MitsubishiMc3E);
        Assert.Equal(960, mitsubishi.MaxWordsPerRead);
        Assert.Contains(mitsubishi.Limitations, item => item.Contains("位地址"));

        var siemens = PlcBrandCommunicationLimits.For(PlcBrand.SiemensS7);
        Assert.Equal(240, siemens.MaxWordsPerRead);
        Assert.Contains(siemens.Limitations, item => item.Contains("字节") && item.Contains("不做跨请求合簇"));

        var omron = PlcBrandCommunicationLimits.For(PlcBrand.OmronFins);
        Assert.Equal(999, omron.MaxWordsPerRead);
        Assert.Contains(omron.Limitations, item => item.Contains("999"));
    }

    [Fact]
    public void Siemens_gap_candidates_keep_block_count_flat_and_explain_brand_limitation()
    {
        var connection = Connection(PlcBrand.SiemensS7, gap: 0);
        var station = new Station
        {
            Id = 11,
            PlcConnectionId = 2,
            Code = "ST020",
            Name = "西门子工站",
            Sequence = 1,
            PalletCodeAddress = "DB1.DBW0",
            PalletCodeDataType = PlcDataType.Int16,
            PalletCodeLength = 1,
            Enabled = true,
            Tags = new[] { 1, 2, 3 }.Select(index => new TagDefinition
            {
                Id = 200 + index,
                StationId = 11,
                Name = $"参数{index}",
                Address = $"DB1.DBW{index * 10}",
                DataType = PlcDataType.Int16,
                Length = 1,
                Enabled = true
            }).ToList()
        };

        var analysis = PlcReadOptimizationAnalyzer.Analyze(connection, [station]);

        Assert.Contains(analysis.Notes, note => note.Contains("字节偏移") && note.Contains("不做跨请求合簇"));
        var gapCandidates = analysis.Candidates.Where(candidate => candidate.MaxWordsPerRead == 240).ToList();
        Assert.True(gapCandidates.Count > 1);
        Assert.All(gapCandidates, candidate => Assert.Equal(analysis.Baseline.BlockCount, candidate.BlockCount));
    }

    [Fact]
    public void Measured_recommendation_adopts_a_meaningfully_faster_plan()
    {
        var analysis = PlcReadOptimizationAnalyzer.Analyze(Connection(), [Station()], Traffic());
        var verification = Verification(analysis, 96, 145, 38, 56);

        var recommendation = PlcReadOptimizationAnalyzer.RecommendFromMeasurement(analysis, verification);

        Assert.True(recommendation.Adopted);
        Assert.Equal(analysis.Recommended.Key, recommendation.CandidateKey);
        Assert.Equal(analysis.Recommended.MergeGapWords, recommendation.MergeGapWords);
        Assert.Equal(analysis.Recommended.MaxWordsPerRead, recommendation.MaxWordsPerRead);
        Assert.Equal(96, recommendation.BaselineAverageMs);
        Assert.Equal(38, recommendation.RecommendedAverageMs);
        Assert.True(recommendation.AverageImprovementPercent > 50);
        Assert.True(recommendation.P95ImprovementPercent > 50);
        Assert.Contains("现场实测", recommendation.Reason);
        Assert.Contains("推荐采用", recommendation.Reason);
    }

    [Fact]
    public void Measured_recommendation_keeps_baseline_when_candidate_is_slower_or_gain_is_too_small()
    {
        var analysis = PlcReadOptimizationAnalyzer.Analyze(Connection(), [Station()], Traffic());
        var slower = PlcReadOptimizationAnalyzer.RecommendFromMeasurement(
            analysis, Verification(analysis, 96, 145, 120, 180));
        Assert.False(slower.Adopted);
        Assert.Equal(analysis.Baseline.Key, slower.CandidateKey);
        Assert.Contains("保留当前参数", slower.Reason);

        var marginal = PlcReadOptimizationAnalyzer.RecommendFromMeasurement(
            analysis, Verification(analysis, 96, 145, 93, 142));
        Assert.False(marginal.Adopted);
        Assert.Contains("收益不足", marginal.Reason);

        var noSamples = PlcReadOptimizationAnalyzer.RecommendFromMeasurement(
            analysis, Verification(analysis, 96, 145, 38, 56, includeBaseline: false, includeRecommended: false));
        Assert.False(noSamples.Adopted);
        Assert.Contains("没有成功样本", noSamples.Reason);
    }

    [Fact]
    public void Regression_monitor_classifies_no_baseline_stable_regressing_improved_and_insufficient_samples()
    {
        var analysis = PlcReadOptimizationAnalyzer.Analyze(Connection(), [Station()], Traffic());
        var baselineMeasured = Verification(analysis, 96, 145, 38, 56).Candidates[0];

        var noBaseline = PlcPerformanceRegressionAnalyzer.Evaluate(null, analysis, Traffic());
        Assert.Equal(PlcPerformanceTrendStatus.NoBaseline, noBaseline.Status);
        Assert.Contains("尚未记录", noBaseline.Summary);

        var baseline = PlcPerformanceRegressionAnalyzer.CreateBaseline(analysis, baselineMeasured, "admin", Now);
        Assert.Equal(analysis.Baseline.BlockCount, baseline.BlockCount);
        Assert.Equal("PLC02", baseline.PlcName);

        var stable = PlcPerformanceRegressionAnalyzer.Evaluate(baseline, analysis, Traffic(96, 145, 100));
        Assert.Equal(PlcPerformanceTrendStatus.Stable, stable.Status);
        Assert.False(stable.IsRegressing);
        Assert.Contains("性能稳定", stable.Summary);
        Assert.Equal(0, stable.AverageDeltaPercent, 3);

        var regressing = PlcPerformanceRegressionAnalyzer.Evaluate(baseline, analysis, Traffic(130, 190, 100));
        Assert.Equal(PlcPerformanceTrendStatus.Regressing, regressing.Status);
        Assert.True(regressing.IsRegressing);
        Assert.Contains(regressing.Reasons, reason => reason.Contains("实时平均耗时"));
        Assert.Contains(regressing.Reasons, reason => reason.Contains("实时 P95"));
        Assert.Contains("性能退化", regressing.Summary);

        var improved = PlcPerformanceRegressionAnalyzer.Evaluate(baseline, analysis, Traffic(70, 120, 100));
        Assert.Equal(PlcPerformanceTrendStatus.Improved, improved.Status);
        Assert.Contains("性能改善", improved.Summary);

        var insufficient = PlcPerformanceRegressionAnalyzer.Evaluate(baseline, analysis, Traffic(96, 145, 5));
        Assert.Equal(PlcPerformanceTrendStatus.InsufficientSamples, insufficient.Status);
        Assert.Contains("5/20", insufficient.Summary);
    }

    [Fact]
    public void Regression_monitor_flags_increased_blocks_and_unapplied_plan_changes()
    {
        var original = PlcReadOptimizationAnalyzer.Analyze(Connection(gap: 16), [Station()], Traffic());
        var optimizedBaseline = PlcPerformanceRegressionAnalyzer.CreateBaseline(
            original,
            new PlcCandidateVerificationResult(
                original.Recommended.Key, original.Recommended.Name, true,
                2, 102, 76, 38, 56, 60, [38, 38], null),
            "admin", Now);
        var oldPlan = PlcReadOptimizationAnalyzer.Analyze(Connection(gap: 0), [Station()], Traffic());
        var regression = PlcPerformanceRegressionAnalyzer.Evaluate(optimizedBaseline, oldPlan, Traffic(total: 0));
        Assert.Equal(PlcPerformanceTrendStatus.Regressing, regression.Status);
        Assert.Contains(regression.Reasons, reason => reason.Contains("读取块数由基线 2 块增加到 12 块"));

        var oldAnalysis = PlcReadOptimizationAnalyzer.Analyze(Connection(gap: 0), [Station()], Traffic());
        var currentMeasurement = Verification(oldAnalysis, 96, 145, 38, 56).Candidates[0];
        var currentBaseline = PlcPerformanceRegressionAnalyzer.CreateBaseline(oldAnalysis, currentMeasurement, "admin", Now);
        var appliedPlan = PlcReadOptimizationAnalyzer.Analyze(Connection(gap: 16), [Station()], Traffic());
        var changed = PlcPerformanceRegressionAnalyzer.Evaluate(currentBaseline, appliedPlan, Traffic(96, 145, 100));
        Assert.Equal(PlcPerformanceTrendStatus.PlanChanged, changed.Status);
        Assert.Contains("当前读取计划与实测基线不同", changed.Summary);
    }
}
