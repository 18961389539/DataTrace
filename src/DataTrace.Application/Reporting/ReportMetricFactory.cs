using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Reporting;

/// <summary>构造 <see cref="MetricResult"/> 时共用的统计上下文：区间、班次、配置版本与型号口径。</summary>
public sealed record MetricContext(
    DateTime From,
    DateTime To,
    int ConfigVersion,
    int ShiftStartHour,
    int ShiftLengthHours,
    string? RecipeCode,
    DateTimeOffset CalculatedAt,
    bool IsStale = false)
{
    public string TimeRange => StatisticsVersions.TimeRangeText(From, To);

    public string ShiftRule => StatisticsVersions.ShiftRuleText(ShiftStartHour, ShiftLengthHours);

    public string RecipeVersion
        => string.Create(
            CultureInfo.InvariantCulture,
            $"配置 v{ConfigVersion} · 型号 {StatisticsVersions.RecipeText(RecipeCode)}");

    public string ParameterVersion(int? spcRuleMask = null)
        => StatisticsVersions.ParameterVersionOf(ConfigVersion, ShiftStartHour, ShiftLengthHours, RecipeCode, spcRuleMask);
}

/// <summary>
/// 所有报表指标的单一构造入口：服务端取数与页面兜底都用它，保证口径、版本与展示模型一致。
/// </summary>
public static class ReportMetricFactory
{
    public static MetricResult PieceYield(
        MetricContext context,
        int ok,
        int ng,
        int none,
        int qualityNg,
        int collectNg,
        string name = "平均直通率")
    {
        var judged = ok + ng;
        var value = judged == 0 ? (decimal?)null : ToDecimal(ok * 100d / judged, 4);
        var version = StatisticsVersions.Build(
            StatisticsVersions.PieceYieldFormula,
            StatisticsVersions.PieceYieldAlgorithm,
            context.ParameterVersion(),
            context.CalculatedAt,
            context.From,
            context.To,
            "走出末站且已判定的整件（按末站完成时间落入班次）");
        return new MetricResult(
            name,
            value,
            "%",
            judged,
            context.CalculatedAt,
            context.IsStale,
            judged == 0 ? "区间内没有已判定的件" : null)
        {
            Metadata = new MetricMetadata
            {
                Key = "yield.fpy",
                TimeRange = context.TimeRange,
                ShiftRule = context.ShiftRule,
                ExcludedCount = none,
                MissingCount = collectNg,
                AbnormalCount = qualityNg,
                Formula = "直通率 = OK ÷ (OK + NG) × 100%；未判定不进分母；任一站不合格整件只计一次 NG",
                RecipeVersion = context.RecipeVersion,
                Version = version
            }
        };
    }

    public static MetricResult Throughput(MetricContext context, int total, int ok, int ng, int none)
    {
        var judged = ok + ng;
        var value = judged == 0 ? (decimal?)null : ToDecimal(ok * 100d / judged, 4);
        var version = StatisticsVersions.Build(
            StatisticsVersions.ThroughputFormula,
            StatisticsVersions.ThroughputAlgorithm,
            context.ParameterVersion(),
            context.CalculatedAt,
            context.From,
            context.To,
            "按触发时刻归班的采集记录");
        return new MetricResult(
            "直通率（区间合计）",
            value,
            "%",
            judged,
            context.CalculatedAt,
            context.IsStale,
            judged == 0 ? "区间内没有已判定记录" : null)
        {
            Metadata = new MetricMetadata
            {
                Key = "throughput.fpy",
                TimeRange = context.TimeRange,
                ShiftRule = context.ShiftRule,
                ExcludedCount = none,
                MissingCount = 0,
                AbnormalCount = ng,
                Formula = "直通率 = OK 记录数 ÷ (OK + NG) 记录数 × 100%；未判定记录不进分母",
                RecipeVersion = context.RecipeVersion,
                Version = version
            }
        };
    }

    public static MetricResult IssueTop(
        MetricContext context,
        string name,
        string key,
        string formula,
        int total,
        int missingTotal,
        bool warning)
    {
        var version = StatisticsVersions.Build(
            warning ? StatisticsVersions.WarningTopFormula : StatisticsVersions.DefectTopFormula,
            StatisticsVersions.IssueAlgorithm,
            context.ParameterVersion(),
            context.CalculatedAt,
            context.From,
            context.To,
            warning ? "落入预警带且尚未判废的采集读数" : "越过规格红线且读到数值的采集读数");
        return new MetricResult(
            name,
            total,
            "次",
            total,
            context.CalculatedAt,
            context.IsStale,
            null)
        {
            Metadata = new MetricMetadata
            {
                Key = key,
                TimeRange = context.TimeRange,
                ShiftRule = context.ShiftRule,
                ExcludedCount = 0,
                MissingCount = warning ? 0 : missingTotal,
                AbnormalCount = total,
                Formula = formula,
                RecipeVersion = context.RecipeVersion,
                Version = version
            }
        };
    }

    /// <summary>过程能力指标：每段给出 Cp/Cpk/Ppk 三项，口径与 <see cref="SpcCalculator"/> 完全一致。</summary>
    public static IReadOnlyList<MetricResult> Spc(
        ProcessCapabilityReport report,
        MetricContext context,
        int excludedCount = 0,
        int? spcRuleMask = null)
    {
        var metrics = new List<MetricResult>();
        var scope = $"点位 {report.TagName}，按采集时落库的规格限分段";
        foreach (var segment in report.Segments)
        {
            var prefix = report.Segments.Count > 1 ? $"段 {segment.Number} · " : "";
            var sampleCount = segment.Summary.Count;
            var abnormal = CountOutOfSpec(report, segment);
            var version = StatisticsVersions.Build(
                StatisticsVersions.SpcFormula,
                StatisticsVersions.SpcAlgorithm,
                context.ParameterVersion(spcRuleMask ?? 0),
                context.CalculatedAt,
                context.From,
                context.To,
                scope);
            MetricMetadata Meta(string key, string formula) => new()
            {
                Key = key,
                TimeRange = context.TimeRange,
                ShiftRule = "不按班次切分；按采集时落库的规格限变化分段，段内独立计算",
                ExcludedCount = excludedCount,
                MissingCount = 0,
                AbnormalCount = abnormal,
                Formula = formula,
                RecipeVersion = $"{context.RecipeVersion} · 兜底型号 {FormatLimitsRecipe(report.RecipeCode)}",
                Version = version
            };

            metrics.Add(new MetricResult(
                prefix + "过程能力 Cpk",
                ToDecimal(segment.Summary.Cpk, 4),
                "",
                sampleCount,
                context.CalculatedAt,
                context.IsStale,
                segment.Summary.Cpk is null ? segment.Summary.Note ?? "无法计算 Cpk" : null)
            {
                Metadata = Meta("spc.cpk", "Cpk = min((USL − μ) ÷ (3σ组内), (μ − LSL) ÷ (3σ组内))；σ组内 = 移动极差均值 ÷ d2（d2 = 1.128）")
            });
            metrics.Add(new MetricResult(
                prefix + "Cp",
                ToDecimal(segment.Summary.Cp, 4),
                "",
                sampleCount,
                context.CalculatedAt,
                context.IsStale,
                segment.Summary.Cp is null ? "缺少双侧规格限或波动为 0" : null)
            {
                Metadata = Meta("spc.cp", "Cp = (USL − LSL) ÷ (6σ组内)；σ组内 = 移动极差均值 ÷ d2（d2 = 1.128）")
            });
            metrics.Add(new MetricResult(
                prefix + "Ppk",
                ToDecimal(segment.Summary.Ppk, 4),
                "",
                sampleCount,
                context.CalculatedAt,
                context.IsStale,
                segment.Summary.Ppk is null ? "缺少规格限或总体波动为 0" : null)
            {
                Metadata = Meta("spc.ppk", "Ppk = min((USL − μ) ÷ (3σ总体), (μ − LSL) ÷ (3σ总体))；σ总体为样本标准差（n−1）")
            });
        }

        return metrics;
    }

    /// <summary>
    /// 趋势指标：连续测量值给出均值/最小/最大；离散枚举只给类别数与事件数，不产出连续统计量。
    /// </summary>
    public static IReadOnlyList<MetricResult> Trend(
        TagDefinition tag,
        IReadOnlyList<TrendPoint> points,
        bool isDiscrete,
        MetricContext context,
        int excludedCount = 0)
    {
        var unit = tag.Unit ?? "";
        var scope = $"点位 {tag.Name}，原始趋势采样点";
        var version = StatisticsVersions.Build(
            StatisticsVersions.TrendFormula,
            StatisticsVersions.TrendAlgorithm,
            context.ParameterVersion(),
            context.CalculatedAt,
            context.From,
            context.To,
            scope);
        MetricResult Build(string name, string key, double? value, string formula, string? error = null)
            => new(
                name,
                ToDecimal(value, 6),
                unit,
                points.Count,
                context.CalculatedAt,
                context.IsStale,
                error)
            {
                Metadata = new MetricMetadata
                {
                    Key = key,
                    TimeRange = context.TimeRange,
                    ShiftRule = "不按班次切分；按所选时间范围统计",
                    ExcludedCount = excludedCount,
                    MissingCount = 0,
                    AbnormalCount = 0,
                    Formula = formula,
                    RecipeVersion = context.RecipeVersion,
                    Version = version
                }
            };

        if (isDiscrete)
        {
            var categories = points.Select(p => p.Value).Distinct().Count();
            return
            [
                Build("结果类别", "trend.categories", categories, "结果类别 = 去重后的离散结果取值个数；不计算均值/标准差，不连成普通趋势折线"),
                Build("事件数", "trend.events", points.Count, "事件数 = 所选区间内的离散采样点个数")
            ];
        }

        if (points.Count == 0)
        {
            return
            [
                Build("均值", "trend.mean", null, "均值 = Σx ÷ n", "区间内没有采样数据"),
                Build("最小值", "trend.min", null, "最小值 = min(x)", "区间内没有采样数据"),
                Build("最大值", "trend.max", null, "最大值 = max(x)", "区间内没有采样数据")
            ];
        }

        var values = points.Select(p => p.Value).ToList();
        return
        [
            Build("均值", "trend.mean", values.Average(), "均值 = Σx ÷ n"),
            Build("最小值", "trend.min", values.Min(), "最小值 = min(x)"),
            Build("最大值", "trend.max", values.Max(), "最大值 = max(x)")
        ];
    }

    private static int CountOutOfSpec(ProcessCapabilityReport report, ProcessCapabilitySegment segment)
    {
        if (segment.LowerLimit is null && segment.UpperLimit is null)
        {
            return 0;
        }

        var skip = Math.Max(0, segment.StartIndex);
        var take = Math.Max(0, segment.Count);
        return report.Samples
            .Skip(skip)
            .Take(take)
            .Count(point => (segment.LowerLimit is { } lower && point.Value < lower)
                            || (segment.UpperLimit is { } upper && point.Value > upper));
    }

    private static string FormatLimitsRecipe(string recipeCode)
        => string.IsNullOrEmpty(recipeCode) ? "未选型号/点位默认" : recipeCode;

    private static decimal? ToDecimal(double? value, int digits)
    {
        if (value is not { } number || double.IsNaN(number) || double.IsInfinity(number))
        {
            return null;
        }

        try
        {
            return Math.Round((decimal)number, digits, MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            return null;
        }
    }
}
