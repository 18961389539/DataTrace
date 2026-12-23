using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Globalization;

namespace DataTrace.Tests;

public sealed class TrendPredictionEngineTests
{
    private static readonly DateTime T0 = new(2027, 1, 10, 8, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Page_help_route_exposes_short_topics_guide_and_title_mapping()
    {
        Assert.Equal(PageTitles.TrendPrediction, PageTitles.ByRoute("quality/trend-prediction"));
        var topics = HelpTexts.ForPage("quality/trend-prediction");
        Assert.Equal(2, topics.Count);
        Assert.Contains(topics, topic => topic.Title == "统计关联");
        Assert.Contains(topics, topic => topic.Title == "回测口径");
        var guide = HelpTexts.GuideForPage("quality/trend-prediction");
        Assert.True(guide.Count >= 4);
        Assert.True(guide.Sum(section => section.Title.Length + section.Paragraphs.Sum(paragraph => paragraph.Length)) >= 500);
        Assert.All(guide, section => Assert.All(section.Paragraphs, paragraph => Assert.False(string.IsNullOrWhiteSpace(paragraph))));
    }

    [Fact]
    public void Engine_predicts_limit_eta_for_user_example_and_emits_warning_message()
    {
        var values = new[] { 15.2, 15.8, 16.4, 17.1, 17.8 };
        var input = Input(
            "ST020", "压装工位", "压装压力", "kN",
            values.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 30, null, 20)).ToList());

        var result = TrendPredictionEngine.Analyze(input);

        Assert.True(result.HasEnoughData);
        Assert.Equal(TrendAlertLevel.Warning, result.AlertLevel);
        Assert.Equal(TrendDirection.Rising, result.Direction);
        Assert.Equal(17.8, result.LatestValue);
        Assert.Equal(20, result.UpperLimit);
        Assert.True(result.Forecast.Evaluated);
        Assert.True(result.Forecast.Triggered);
        Assert.Equal(0.65, result.Forecast.SlopePerHour, 2);
        Assert.True(result.Forecast.RSquared > 0.99);
        Assert.InRange(result.Forecast.HoursToLimit!.Value, 3.3, 3.6);
        Assert.Equal("上限", result.Forecast.LimitSide);
        Assert.Equal(20, result.Forecast.LimitValue);
        Assert.NotNull(result.Forecast.PredictedLimitTime);
        Assert.Equal(
            result.Forecast.HoursToLimit!.Value,
            (result.Forecast.PredictedLimitTime!.Value - T0.AddHours(4)).TotalHours,
            6);
        Assert.Equal(5, result.Signals.Count);
        Assert.Contains(TrendAlgorithm.LinearRegression, result.TriggeredAlgorithms);

        Assert.Contains("ST020 压装工位 压装压力", result.AlertMessage);
        Assert.Contains("连续上升", result.AlertMessage);
        Assert.Contains("预计约 3.4 小时后接近规格上限 20 kN", result.AlertMessage);
        Assert.Contains("工装磨损", result.AlertMessage);
        Assert.Contains("设备状态", result.AlertMessage);
        Assert.Contains("工装磨损", result.Recommendation);
        Assert.False(result.Backtest.Evaluated);
        Assert.Contains("历史桶数不足", result.Backtest.Note);
    }

    [Fact]
    public void Engine_detects_slow_drift_with_ewma_and_cusum_before_spec_limit()
    {
        var baseline = new[] { 15.0, 15.1, 14.9, 15.0, 15.05, 14.95, 15.02, 14.98 };
        var drift = new[] { 15.2, 15.4, 15.5, 15.7, 15.9, 16.0, 16.2, 16.4 };
        var values = baseline.Concat(drift).ToArray();
        var input = Input(
            "ST030", "压装工位", "压装压力", "kN",
            values.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 20, 0, 20)).ToList());
        var options = new TrendPredictionOptions { AnalysisWindowBuckets = 16 };

        var result = TrendPredictionEngine.Analyze(input, options);

        Assert.Equal(TrendAlertLevel.Warning, result.AlertLevel);
        Assert.True(result.Ewma.Evaluated);
        Assert.True(result.Ewma.Triggered);
        Assert.Equal("向上", result.Ewma.Direction);
        Assert.True(result.Cusum.Evaluated);
        Assert.True(result.Cusum.Triggered);
        Assert.Equal("向上", result.Cusum.Direction);
        Assert.True(result.Cusum.Positive >= result.Cusum.DecisionLimit);
        Assert.True(result.Forecast.Evaluated);
        Assert.False(result.Forecast.Triggered);
        Assert.True(result.Forecast.HoursToLimit > 4);
        Assert.Equal(TrendDirection.Rising, result.Direction);
        Assert.Contains("向上", result.AlertMessage);
        Assert.Contains("漂移", result.AlertMessage);
        Assert.Contains("EWMA", result.AlertMessage);
        Assert.Contains("CUSUM", result.AlertMessage);
        Assert.DoesNotContain("连续上升", result.AlertMessage);
        Assert.Contains("尚未进入 4.0 小时提前预警窗口", result.AlertMessage);
        Assert.Contains(TrendAlgorithm.Ewma, result.TriggeredAlgorithms);
        Assert.Contains(TrendAlgorithm.Cusum, result.TriggeredAlgorithms);
    }

    [Fact]
    public void Engine_marks_mild_volatility_increase_as_watch_not_warning()
    {
        var stable = new[] { 9.9, 10.1, 9.9, 10.1, 9.9, 10.1, 9.9, 10.1, 9.9, 10.1 };
        var volatileValues = new[] { 9.75, 10.25, 9.7, 10.3, 9.72, 10.28 };
        var values = stable.Concat(volatileValues).ToArray();
        var input = Input(
            "ST040", "检测工位", "压装压力", "kN",
            values.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 10, 8, 12)).ToList());

        var result = TrendPredictionEngine.Analyze(input);

        Assert.Equal(TrendAlertLevel.Watch, result.AlertLevel);
        Assert.True(result.Volatility.Evaluated);
        Assert.True(result.Volatility.Triggered);
        Assert.True(result.Volatility.Ratio > 1.8);
        Assert.False(result.Ewma.Triggered);
        Assert.False(result.Cusum.Triggered);
        Assert.False(result.Forecast.Triggered);
        Assert.Contains(TrendAlgorithm.RollingStandardDeviation, result.TriggeredAlgorithms);
        Assert.Contains("波动增大", result.AlertMessage);
        Assert.Contains("来料批次", result.Recommendation);
    }

    [Fact]
    public void Engine_detects_change_point_mean_shift_and_warns()
    {
        var before = new[] { 10.0, 10.1, 9.9, 10.0, 10.1, 9.9, 10.0, 10.0 };
        var after = new[] { 11.2, 11.1, 11.3, 11.2, 11.1, 11.2, 11.3 };
        var values = before.Concat(after).ToArray();
        var input = Input(
            "ST050", "装配工位", "压装压力", "kN",
            values.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 10, 8, 13)).ToList());

        var result = TrendPredictionEngine.Analyze(input);

        Assert.Equal(TrendAlertLevel.Warning, result.AlertLevel);
        Assert.True(result.ChangePoint.Evaluated);
        Assert.True(result.ChangePoint.Triggered);
        Assert.Equal(8, result.ChangePoint.ChangeIndex);
        Assert.Equal(T0.AddHours(8), result.ChangePoint.ChangeTime);
        Assert.InRange(result.ChangePoint.BeforeMean, 9.9, 10.1);
        Assert.InRange(result.ChangePoint.AfterMean, 11.1, 11.3);
        Assert.True(result.ChangePoint.Score >= 3.0);
        Assert.Contains(TrendAlgorithm.ChangePoint, result.TriggeredAlgorithms);
        Assert.Contains("均值发生向上突变/漂移", result.AlertMessage);
        Assert.Contains("最近一次参数", result.AlertMessage);
    }

    [Fact]
    public void Engine_backtest_reports_false_alarm_rate_and_average_lead_time()
    {
        var values = new[]
        {
            10.0, 10.1, 9.9, 10.0, 10.1, 9.9, 10.0, 10.0,
            12.0, 12.1, 12.0, 10.0, 10.0, 10.1, 9.9,
            13.0, 15.0, 17.0, 19.0, 21.0
        };
        var buckets = values.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 10, null, 20)).ToList();
        var options = new TrendPredictionOptions
        {
            AnalysisWindowBuckets = 16,
            BacktestMinTrainBuckets = 8,
            BacktestHorizonBuckets = 4
        };
        var input = Input("ST020", "压装工位", "压装压力", "kN", buckets);

        var result = TrendPredictionEngine.Analyze(input, options);

        Assert.True(result.Backtest.Evaluated);
        Assert.Equal(9, result.Backtest.EvaluatedOrigins);
        Assert.Equal(1, result.Backtest.ActualEvents);
        Assert.Equal(1, result.Backtest.TrueAlarms);
        Assert.True(result.Backtest.FalseAlarms > 0);
        Assert.Equal(result.Backtest.WarningCount, result.Backtest.TrueAlarms + result.Backtest.FalseAlarms);
        Assert.Equal(result.Backtest.FalseAlarms / (double)result.Backtest.WarningCount, result.Backtest.FalseAlarmRate!.Value, 6);
        Assert.Equal(1.0, result.Backtest.DetectionRate!.Value, 6);
        Assert.Equal(4.0, result.Backtest.AverageLeadTimeHours!.Value, 6);
        Assert.Equal(4.0, result.Backtest.MedianLeadTimeHours!.Value, 6);
        Assert.Contains("4 个桶", result.Backtest.Note);

        var trueAlarm = Assert.Single(result.Backtest.Events, item => item.WarningRaised && item.ActualExceeded);
        Assert.Equal(T0.AddHours(15), trueAlarm.Time);
        Assert.Equal(T0.AddHours(19), trueAlarm.FirstExceededTime);
        Assert.Equal(4.0, trueAlarm.LeadTimeHours!.Value, 6);

        // 回测在 15:00 的判断只能依赖当时及之前的桶：与直接截断到 15:00 的当前判断一致（无未来数据泄漏）。
        var prefix = Input("ST020", "压装工位", "压装压力", "kN", buckets.Take(16).ToList());
        var prefixResult = TrendPredictionEngine.Analyze(prefix, options);
        Assert.Equal(prefixResult.AlertLevel, trueAlarm.AlertLevel);
        Assert.Equal(prefixResult.TriggeredAlgorithms, trueAlarm.TriggeredAlgorithms);
    }

    [Fact]
    public void Engine_handles_out_of_spec_latest_bucket_and_missing_limits()
    {
        var buckets = new[] { 19.0, 20.2, 20.5, 20.8 }
            .Select((value, index) => new TrendBucket(T0.AddHours(index), value, 10, null, 20)).ToList();
        var outOfSpec = TrendPredictionEngine.Analyze(Input("ST020", "压装工位", "压装压力", "kN", buckets));
        Assert.Equal(TrendAlertLevel.Critical, outOfSpec.AlertLevel);
        Assert.True(outOfSpec.Forecast.Triggered);
        Assert.Equal(0d, outOfSpec.Forecast.HoursToLimit!.Value);
        Assert.Contains("已超出规格上限 20 kN", outOfSpec.AlertMessage);
        Assert.Contains("立即排查", outOfSpec.AlertMessage);

        var noLimits = new[] { 10.0, 10.2, 10.4, 10.6 }
            .Select((value, index) => new TrendBucket(T0.AddHours(index), value, 10, null, null)).ToList();
        var noLimitResult = TrendPredictionEngine.Analyze(Input("ST020", "压装工位", "压装压力", "kN", noLimits));
        Assert.False(noLimitResult.Forecast.Triggered);
        Assert.False(noLimitResult.Backtest.Evaluated);
        Assert.Contains("未配置规格限", noLimitResult.Backtest.Note);
        Assert.Contains("无法估算到限时间", noLimitResult.Forecast.Summary);

        var insufficient = TrendPredictionEngine.Analyze(Input("ST020", "压装工位", "压装压力", "kN", noLimits.Take(2).ToList()));
        Assert.False(insufficient.HasEnoughData);
        Assert.Equal(TrendAlertLevel.None, insufficient.AlertLevel);
        Assert.Contains("样本不足", insufficient.AlertMessage);
        Assert.All(insufficient.Signals, signal => Assert.StartsWith("样本不足", signal.Summary));
        Assert.False(insufficient.Backtest.Evaluated);
    }

    [Fact]
    public void Engine_supports_lower_limit_forecast_and_combined_backtests()
    {
        var values = new[] { 10.8, 10.4, 10.0, 9.6, 9.2 };
        var buckets = values.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 10, 8, 12)).ToList();
        var result = TrendPredictionEngine.Analyze(Input("ST060", "测试工位", "保持压力", "kN", buckets));

        Assert.Equal(TrendAlertLevel.Warning, result.AlertLevel);
        Assert.Equal(TrendDirection.Falling, result.Direction);
        Assert.Equal("下限", result.Forecast.LimitSide);
        Assert.Equal(8, result.Forecast.LimitValue);
        Assert.True(result.Forecast.Triggered);
        Assert.InRange(result.Forecast.HoursToLimit!.Value, 2.95, 3.5);
        Assert.Contains("连续下降", result.AlertMessage);
        Assert.Contains("规格下限", result.AlertMessage);

        var combined = TrendPredictionEngine.CombineBacktests(
        [
            new TrendBacktestSummary
            {
                Evaluated = true,
                EvaluatedOrigins = 10,
                WarningCount = 4,
                TrueAlarms = 3,
                FalseAlarms = 1,
                ActualEvents = 4,
                MissedEvents = 1,
                AverageLeadTimeHours = 2.0,
                MedianLeadTimeHours = 2.0,
                Events =
                [
                    new TrendBacktestEvent(T0, 10, TrendAlertLevel.Warning, true, true, T0.AddHours(2), 2.0, [TrendAlgorithm.Ewma]),
                    new TrendBacktestEvent(T0.AddHours(1), 10, TrendAlertLevel.Warning, true, true, T0.AddHours(2), 1.0, [TrendAlgorithm.Cusum])
                ]
            },
            new TrendBacktestSummary
            {
                Evaluated = true,
                EvaluatedOrigins = 5,
                WarningCount = 2,
                TrueAlarms = 1,
                FalseAlarms = 1,
                ActualEvents = 2,
                MissedEvents = 1,
                Events =
                [
                    new TrendBacktestEvent(T0.AddHours(3), 10, TrendAlertLevel.Critical, true, true, T0.AddHours(7), 4.0, [TrendAlgorithm.LinearRegression])
                ]
            }
        ]);
        Assert.True(combined.Evaluated);
        Assert.Equal(15, combined.EvaluatedOrigins);
        Assert.Equal(6, combined.WarningCount);
        Assert.Equal(4, combined.TrueAlarms);
        Assert.Equal(2, combined.FalseAlarms);
        Assert.Equal(2d / 6, combined.FalseAlarmRate!.Value, 6);
        Assert.Equal(4d / 6, combined.DetectionRate!.Value, 6);
        Assert.InRange(combined.AverageLeadTimeHours!.Value, 2.3, 2.4);
        Assert.Equal(2.0, combined.MedianLeadTimeHours!.Value, 6);
    }

    [Fact]
    public void Bucket_builder_aggregates_hourly_means_and_prefers_recorded_limits()
    {
        var points = new List<TagTrendPoint>
        {
            new() { Time = T0.AddMinutes(5), Value = 15.0, PurposeSnapshot = TagPurpose.QualityMeasurement },
            new() { Time = T0.AddMinutes(35), Value = 15.4, PurposeSnapshot = TagPurpose.QualityMeasurement },
            new() { Time = T0.AddMinutes(40), Value = 99.0, PurposeSnapshot = TagPurpose.DiscreteResult },
            new() { Time = T0.AddHours(1).AddMinutes(10), Value = 16.0, PurposeSnapshot = TagPurpose.QualityMeasurement, LowerLimit = 1, UpperLimit = 21 },
            new() { Time = T0.AddHours(1).AddMinutes(50), Value = 16.4, PurposeSnapshot = TagPurpose.QualityMeasurement, LowerLimit = 1, UpperLimit = 21 }
        };
        var config = new TagLimits(0, 20, -1, 19, 15);

        var buckets = TrendBucketBuilder.Build(points, 60, config);

        Assert.Equal(2, buckets.Count);
        Assert.Equal(T0, buckets[0].Time);
        Assert.Equal(15.2, buckets[0].Value, 6);
        Assert.Equal(2, buckets[0].SampleCount);
        Assert.Equal(0, buckets[0].LowerLimit);
        Assert.Equal(20, buckets[0].UpperLimit);
        Assert.Equal(19, buckets[0].WarningUpperLimit);
        Assert.Equal(T0.AddHours(1), buckets[1].Time);
        Assert.Equal(16.2, buckets[1].Value, 6);
        Assert.Equal(1, buckets[1].LowerLimit);
        Assert.Equal(21, buckets[1].UpperLimit);
        Assert.Null(buckets[1].WarningUpperLimit);

        var quarter = TrendBucketBuilder.Build(
            [new TagTrendPoint { Time = T0.AddMinutes(17), Value = 5, PurposeSnapshot = TagPurpose.QualityMeasurement }],
            15, config);
        var single = Assert.Single(quarter);
        Assert.Equal(T0.AddMinutes(15), single.Time);
        Assert.Equal(5, single.Value);
        Assert.Equal(20, single.UpperLimit);
    }

    private static TrendPredictionInput Input(
        string stationCode,
        string stationName,
        string tagName,
        string unit,
        IReadOnlyList<TrendBucket> buckets)
        => new()
        {
            TagId = 1,
            TagName = tagName,
            StationId = 20,
            StationCode = stationCode,
            StationName = stationName,
            Unit = unit,
            BucketMinutes = 60,
            Buckets = buckets
        };
}
