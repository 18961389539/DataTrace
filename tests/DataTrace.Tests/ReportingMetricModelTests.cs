using DataTrace.Application.Reporting;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 统计口径、指标模型与统计版本：每个指标必须能说清时间范围、班次规则、样本/排除/缺失/异常数量、
/// 计算公式、配方版本与统计版本；离散结果不能产出连续统计量；版本任一变化都要落到不同缓存键。
/// </summary>
public class ReportingMetricModelTests
{
    private static readonly DateTime From = new(2026, 9, 13, 0, 0, 0);
    private static readonly DateTime To = new(2026, 9, 19, 23, 59, 59);
    private static readonly DateTimeOffset CalculatedAt = new(2026, 9, 20, 8, 30, 0, TimeSpan.FromHours(8));

    private static MetricContext Context(string? recipe = null, int configVersion = 3, bool stale = false)
        => new(From, To, configVersion, 8, 12, recipe, CalculatedAt, stale);

    [Fact]
    public void Metric_result_formats_value_unit_and_missing_reason()
    {
        var ok = new MetricResult("平均直通率", 95.5m, "%", 40, CalculatedAt, false, null);
        Assert.Equal("95.5 %", ok.FormatWithUnit("0.#"));
        Assert.Equal("95.5", ok.FormatValue("0.#"));
        Assert.True(ok.HasValue);

        var none = new MetricResult("平均直通率", null, "%", 0, CalculatedAt, true, "区间内没有已判定的件");
        Assert.Equal("—", none.FormatValue());
        Assert.Equal("—", none.FormatWithUnit());
        Assert.False(none.HasValue);
        Assert.True(none.IsStale);

        var unitless = new MetricResult("过程能力 Cpk", 1.42m, "", 60, CalculatedAt, false, null);
        Assert.Equal("1.42", unitless.FormatWithUnit());
    }

    [Fact]
    public void Statistics_version_parameter_changes_with_config_shift_recipe_and_rules()
    {
        var all = StatisticsVersions.ParameterVersionOf(3, 8, 12, null);
        var none = StatisticsVersions.ParameterVersionOf(3, 8, 12, "");
        var recipe = StatisticsVersions.ParameterVersionOf(3, 8, 12, "A100");
        var rules = StatisticsVersions.ParameterVersionOf(3, 8, 12, "A100", 7);

        Assert.Equal("cfg=3;shift=08+12h;recipe=all", all);
        Assert.Equal("cfg=3;shift=08+12h;recipe=none", none);
        Assert.Equal("cfg=3;shift=08+12h;recipe=A100", recipe);
        Assert.Equal("cfg=3;shift=08+12h;recipe=A100;rules=7", rules);

        Assert.NotEqual(all, StatisticsVersions.ParameterVersionOf(4, 8, 12, null));
        Assert.NotEqual(all, StatisticsVersions.ParameterVersionOf(3, 7, 12, null));
        Assert.NotEqual(all, StatisticsVersions.ParameterVersionOf(3, 8, 8, null));
        Assert.NotEqual(recipe, rules);
    }

    [Fact]
    public void Statistics_version_exposes_cache_tag_describe_and_raw_sample_range()
    {
        var version = StatisticsVersions.Build(
            "yield-fpy-v1", "piece-yield-v1", "cfg=3;shift=08+12h;recipe=all", CalculatedAt, From, To, "整件");

        Assert.False(version.IsEmpty);
        Assert.Equal("yield-fpy-v1|piece-yield-v1|cfg=3;shift=08+12h;recipe=all", version.CacheTag);
        Assert.Equal("2026-09-13 00:00 ~ 2026-09-19 23:59", version.RawSampleRange);
        Assert.Contains("公式=yield-fpy-v1", version.Describe());
        Assert.Contains("算法=piece-yield-v1", version.Describe());
        Assert.Contains("参数=cfg=3;shift=08+12h;recipe=all", version.Describe());
        Assert.Contains("原始样本=2026-09-13 00:00 ~ 2026-09-19 23:59（整件）", version.Describe());
        Assert.True(StatisticsVersion.Empty.IsEmpty);
    }

    [Fact]
    public void Piece_yield_metric_carries_caliber_counts_formula_and_recipe_version()
    {
        var metric = ReportMetricFactory.PieceYield(Context("A100"), ok: 38, ng: 2, none: 3, qualityNg: 1, collectNg: 1);

        Assert.Equal("平均直通率", metric.Name);
        Assert.Equal(95m, metric.Value);
        Assert.Equal("%", metric.Unit);
        Assert.Equal(40, metric.SampleCount);
        Assert.False(metric.IsStale);
        Assert.Null(metric.Error);

        var meta = metric.Metadata;
        Assert.Equal("yield.fpy", meta.Key);
        Assert.Equal("2026-09-13 00:00 ~ 2026-09-19 23:59", meta.TimeRange);
        Assert.Contains("每班 12 小时", meta.ShiftRule);
        Assert.Equal(3, meta.ExcludedCount);
        Assert.Equal(1, meta.MissingCount);
        Assert.Equal(1, meta.AbnormalCount);
        Assert.Contains("OK ÷ (OK + NG)", meta.Formula);
        Assert.Contains("配置 v3", meta.RecipeVersion);
        Assert.Contains("型号 A100", meta.RecipeVersion);
        Assert.Equal(StatisticsVersions.PieceYieldFormula, meta.Version.FormulaVersion);
        Assert.Equal(StatisticsVersions.PieceYieldAlgorithm, meta.Version.AlgorithmVersion);
        Assert.Equal("cfg=3;shift=08+12h;recipe=A100", meta.Version.ParameterVersion);
        Assert.Equal("2026-09-13 00:00 ~ 2026-09-19 23:59", meta.Version.RawSampleRange);
    }

    [Fact]
    public void Piece_yield_without_judged_pieces_returns_missing_value_and_reason()
    {
        var metric = ReportMetricFactory.PieceYield(Context(), ok: 0, ng: 0, none: 5, qualityNg: 0, collectNg: 0);

        Assert.Null(metric.Value);
        Assert.False(metric.HasValue);
        Assert.Equal(0, metric.SampleCount);
        Assert.Equal("区间内没有已判定的件", metric.Error);
        Assert.Equal(5, metric.Metadata.ExcludedCount);
        Assert.Equal("—", metric.FormatWithUnit());
    }

    [Fact]
    public void Issue_top_warning_and_defect_share_caliber_but_use_their_own_formula_version()
    {
        var defect = ReportMetricFactory.IssueTop(
            Context(), "不良 Top N 次数", "issue.defect.total", "不良公式", total: 12, missingTotal: 3, warning: false);
        var warning = ReportMetricFactory.IssueTop(
            Context(), "预警 Top N 次数", "issue.warning.total", "预警公式", total: 7, missingTotal: 0, warning: true);

        Assert.Equal(12m, defect.Value);
        Assert.Equal("次", defect.Unit);
        Assert.Equal("issue.defect.total", defect.Metadata.Key);
        Assert.Equal(3, defect.Metadata.MissingCount);
        Assert.Equal(12, defect.Metadata.AbnormalCount);
        Assert.Equal("不良公式", defect.Metadata.Formula);
        Assert.Equal(StatisticsVersions.DefectTopFormula, defect.Metadata.Version.FormulaVersion);

        Assert.Equal(7m, warning.Value);
        Assert.Equal("issue.warning.total", warning.Metadata.Key);
        Assert.Equal(0, warning.Metadata.MissingCount);
        Assert.Equal(7, warning.Metadata.AbnormalCount);
        Assert.Equal("预警公式", warning.Metadata.Formula);
        Assert.Equal(StatisticsVersions.WarningTopFormula, warning.Metadata.Version.FormulaVersion);

        Assert.Equal(StatisticsVersions.IssueAlgorithm, defect.Metadata.Version.AlgorithmVersion);
        Assert.Equal(StatisticsVersions.IssueAlgorithm, warning.Metadata.Version.AlgorithmVersion);
        Assert.NotEqual(defect.Metadata.Version.CacheTag, warning.Metadata.Version.CacheTag);
    }

    [Fact]
    public void Trend_continuous_points_produce_mean_min_and_max()
    {
        var tag = new TagDefinition { Id = 1, Name = "压装力", Unit = "kN", DataType = PlcDataType.Float };
        TrendPoint[] points =
        [
            new() { Time = new DateTime(2026, 9, 19, 8, 0, 0), Value = 10 },
            new() { Time = new DateTime(2026, 9, 19, 8, 30, 0), Value = 12 },
            new() { Time = new DateTime(2026, 9, 19, 9, 0, 0), Value = 14 }
        ];

        var metrics = ReportMetricFactory.Trend(tag, points, isDiscrete: false, Context(), excludedCount: 2);

        Assert.Equal(["均值", "最小值", "最大值"], metrics.Select(metric => metric.Name).ToArray());
        Assert.Equal(12m, metrics[0].Value);
        Assert.Equal(10m, metrics[1].Value);
        Assert.Equal(14m, metrics[2].Value);
        Assert.All(metrics, metric =>
        {
            Assert.Equal("kN", metric.Unit);
            Assert.Equal(3, metric.SampleCount);
            Assert.Equal(2, metric.Metadata.ExcludedCount);
            Assert.Equal(StatisticsVersions.TrendFormula, metric.Metadata.Version.FormulaVersion);
            Assert.Equal(StatisticsVersions.TrendAlgorithm, metric.Metadata.Version.AlgorithmVersion);
            Assert.Contains("点位 压装力", metric.Metadata.Version.SampleScope);
        });
        Assert.Equal(["trend.mean", "trend.min", "trend.max"], metrics.Select(metric => metric.Metadata.Key).ToArray());
    }

    [Fact]
    public void Trend_discrete_points_only_report_categories_and_event_counts()
    {
        var tag = new TagDefinition
        {
            Id = 2,
            Name = "结果码",
            DataType = PlcDataType.Int16,
            Purpose = TagPurpose.DiscreteResult
        };
        TrendPoint[] points =
        [
            new() { Time = new DateTime(2026, 9, 19, 8, 0, 0), Value = 1 },
            new() { Time = new DateTime(2026, 9, 19, 8, 10, 0), Value = 2 },
            new() { Time = new DateTime(2026, 9, 19, 8, 20, 0), Value = 1 },
            new() { Time = new DateTime(2026, 9, 19, 8, 30, 0), Value = 1 }
        ];

        var metrics = ReportMetricFactory.Trend(tag, points, isDiscrete: true, Context());

        Assert.Equal(["结果类别", "事件数"], metrics.Select(metric => metric.Name).ToArray());
        Assert.Equal(2m, metrics[0].Value);
        Assert.Equal(4m, metrics[1].Value);
        Assert.Equal(4, metrics[0].SampleCount);
        Assert.Contains("不计算均值", metrics[0].Metadata.Formula);
        Assert.DoesNotContain(metrics, metric => metric.Name is "均值" or "最小值" or "最大值");
    }

    [Fact]
    public void Trend_without_points_explains_missing_data_instead_of_showing_zero()
    {
        var tag = new TagDefinition { Id = 1, Name = "压装力", Unit = "kN", DataType = PlcDataType.Float };

        var metrics = ReportMetricFactory.Trend(tag, [], isDiscrete: false, Context());

        Assert.Equal(3, metrics.Count);
        Assert.All(metrics, metric =>
        {
            Assert.Null(metric.Value);
            Assert.Equal("区间内没有采样数据", metric.Error);
            Assert.False(metric.HasValue);
        });
    }

    [Fact]
    public void Spc_metrics_expose_cp_cpk_ppk_per_segment_with_abnormal_and_excluded_counts()
    {
        TrendPoint[] samples =
        [
            new() { Time = new DateTime(2026, 9, 19, 8, 0, 0), Value = 10 },
            new() { Time = new DateTime(2026, 9, 19, 8, 10, 0), Value = 11 },
            new() { Time = new DateTime(2026, 9, 19, 8, 20, 0), Value = 12 },
            new() { Time = new DateTime(2026, 9, 19, 8, 30, 0), Value = 20 },
            new() { Time = new DateTime(2026, 9, 19, 8, 40, 0), Value = 23 }
        ];
        var report = new ProcessCapabilityReport
        {
            TagId = 1,
            TagName = "压装力",
            RecipeCode = "A100",
            Samples = samples,
            Segments =
            [
                new ProcessCapabilitySegment
                {
                    Number = 1, StartIndex = 0, Count = 3, LowerLimit = 5, UpperLimit = 15,
                    Summary = new SpcSummary { Count = 3, Cp = 1.5, Cpk = 1.4, Ppk = 1.3 }
                },
                new ProcessCapabilitySegment
                {
                    Number = 2, StartIndex = 3, Count = 2, LowerLimit = 15, UpperLimit = 22,
                    Summary = new SpcSummary { Count = 2, Cp = 0.9 }
                }
            ]
        };

        var metrics = ReportMetricFactory.Spc(report, Context(), excludedCount: 4, spcRuleMask: 7);

        Assert.Equal(6, metrics.Count);
        Assert.Equal(["段 1 · 过程能力 Cpk", "段 1 · Cp", "段 1 · Ppk"], metrics.Take(3).Select(metric => metric.Name).ToArray());
        Assert.Equal(["段 2 · 过程能力 Cpk", "段 2 · Cp", "段 2 · Ppk"], metrics.Skip(3).Select(metric => metric.Name).ToArray());

        var firstCpk = metrics[0];
        Assert.Equal(1.4m, firstCpk.Value);
        Assert.Equal(3, firstCpk.SampleCount);
        Assert.Equal(4, firstCpk.Metadata.ExcludedCount);
        Assert.Equal(0, firstCpk.Metadata.AbnormalCount);
        Assert.Contains("Cpk = min", firstCpk.Metadata.Formula);
        Assert.Equal(StatisticsVersions.SpcFormula, firstCpk.Metadata.Version.FormulaVersion);
        Assert.Equal(StatisticsVersions.SpcAlgorithm, firstCpk.Metadata.Version.AlgorithmVersion);
        Assert.Contains("rules=7", firstCpk.Metadata.Version.ParameterVersion);
        Assert.Contains("兜底型号 A100", firstCpk.Metadata.RecipeVersion);
        Assert.Contains("不按班次切分", firstCpk.Metadata.ShiftRule);

        // 第 2 段：23 越过上限 22，异常计数 1；Summary 未给 Cp 时值为空并带可读原因。
        Assert.Equal(2, metrics[3].SampleCount);
        Assert.Equal(1, metrics[3].Metadata.AbnormalCount);
        Assert.Null(metrics[3].Value);
        Assert.Equal("无法计算 Cpk", metrics[3].Error);
        Assert.Equal(0.9m, metrics[4].Value);
        Assert.Null(metrics[4].Error);
        Assert.Null(metrics[5].Value);
        Assert.Equal("缺少规格限或总体波动为 0", metrics[5].Error);
        Assert.All(metrics, metric => Assert.Equal(4, metric.Metadata.ExcludedCount));
    }

    [Fact]
    public void Report_template_defaults_are_safe_and_effective_values_fall_back()
    {
        var template = ReportTemplate.Default;

        Assert.Equal("质检报告", template.EffectiveTitle);
        Assert.Equal("DataTrace", template.EffectiveFactory);
        Assert.Equal("未填写设备", template.EffectiveEquipment);
        Assert.Equal("DataTrace 报表", template.EffectiveFooter);
        Assert.Equal("DataTrace 质检报告", template.EffectiveHeading);
        Assert.False(template.HasLogo);
        Assert.Equal(
            ["标题区", "查询条件", "KPI 区", "趋势区", "异常区", "明细区", "审计区"],
            ReportTemplateSections.Ordered.ToArray());

        var custom = new ReportTemplate
        {
            ReportTitle = "   ",
            FactoryName = " 华东一厂 ",
            EquipmentName = " 压装线 ",
            FooterText = " 内部资料 ",
            CustomerLogo = [1, 2, 3]
        };

        Assert.True(custom.HasLogo);
        Assert.Equal("质检报告", custom.EffectiveTitle);
        Assert.Equal("华东一厂", custom.EffectiveFactory);
        Assert.Equal("压装线", custom.EffectiveEquipment);
        Assert.Equal("内部资料", custom.EffectiveFooter);
        Assert.Equal("华东一厂 质检报告", custom.EffectiveHeading);
    }

    [Fact]
    public void Report_query_key_changes_when_statistics_version_changes()
    {
        var from = new DateTime(2026, 9, 13);
        var to = new DateTime(2026, 9, 20);
        var v1 = ReportQueryKeys.Build(
            "yield", from, to, stationId: 10, recipeCode: "A100", configVersion: 3,
            statisticsVersion: "yield-fpy-v1|piece-yield-v1");
        var v2 = ReportQueryKeys.Build(
            "yield", from, to, stationId: 10, recipeCode: "A100", configVersion: 3,
            statisticsVersion: "yield-fpy-v2|piece-yield-v1");
        var legacy = ReportQueryKeys.Build("yield", from, to, stationId: 10, recipeCode: "A100", configVersion: 3);

        Assert.Contains("|sv=yield-fpy-v1|piece-yield-v1", v1);
        Assert.Contains("|cfg=3", v1);
        Assert.NotEqual(v1, v2);
        Assert.EndsWith("|cfg=3", legacy);
        Assert.DoesNotContain("|sv=", legacy);
    }
}
