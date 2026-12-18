using DataTrace.Application.Configuration;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Infrastructure.Reporting;

/// <summary>
/// 过程能力分析：规格限来自配置库（点位定义），样本值来自运行库的窄投影查询
/// （或由调用方直接交进来，见 <see cref="AnalyzeAsync"/>）。
/// 计算本身全部在 <see cref="SpcCalculator"/> / <see cref="SpcRuleEvaluator"/> 里，本类只负责取数与组装。
/// </summary>
public sealed class SpcService : ISpcService
{
    private readonly IRuntimeAnalytics _store;
    private readonly IConfigRepository _config;
    private readonly IReportResultCache _cache;
    private readonly ReportCacheOptions _options;
    private readonly TimeProvider _clock;

    public SpcService(
        IRuntimeAnalytics store,
        IConfigRepository config,
        IReportResultCache? cache = null,
        ReportCacheOptions? options = null,
        TimeProvider? clock = null)
    {
        _store = store;
        _config = config;
        _cache = cache ?? new ReportResultCache(options);
        _options = (options ?? new ReportCacheOptions()).Normalize();
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<ProcessCapabilityReport?> GetProcessCapabilityAsync(
        int tagId,
        DateTime from,
        DateTime to,
        string? recipeCode = null,
        int take = 0,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var version = snapshot.Version;
        var key = ReportQueryKeys.Build(
            "spc", from, to, recipeCode: recipeCode, tagId: tagId, take: take, configVersion: version,
            statisticsVersion: $"{StatisticsVersions.SpcFormula}|{StatisticsVersions.SpcAlgorithm}");
        var now = _clock.GetLocalNow().DateTime;
        if (_options.Enabled && _cache.TryGet<ProcessCapabilityReport>(key, now, out var cached) && cached is not null)
        {
            cached.Value.Freshness = new ReportFreshness(cached.CachedAt, cached.ExpiresAt, cached.ConfigVersion, IsFromCache: true);
            return cached.Value;
        }

        var points = await _store.QueryTagTrendAsync(from, to, tagId, recipeCode, take, cancellationToken).ConfigureAwait(false);
        var samples = points
            .Select(p => new TrendPoint
            {
                Time = p.Time,
                Value = p.Value,
                PalletCode = p.PalletCode,
                PurposeSnapshot = p.PurposeSnapshot,
                LowerLimit = p.LowerLimit,
                UpperLimit = p.UpperLimit
            })
            .ToList();

        var report = await AnalyzeAsync(tagId, samples, from, to, recipeCode, cancellationToken).ConfigureAwait(false);
        if (report is null)
        {
            return null;
        }

        var ttl = TimeSpan.FromSeconds(_options.TtlSeconds);
        if (_options.Enabled)
        {
            _cache.Set(key, report, now, ttl, version);
        }

        report.Freshness = new ReportFreshness(now, now + ttl, version, IsFromCache: false);
        return report;
    }

    public async Task<ProcessCapabilityReport?> AnalyzeAsync(
        int tagId,
        IReadOnlyList<TrendPoint> samples,
        DateTime from,
        DateTime to,
        string? recipeCode = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var tag = snapshot.Stations.SelectMany(s => s.Tags).FirstOrDefault(t => t.Id == tagId);
        if (tag is null)
        {
            return null;
        }

        // 跨月拼接后必须重新按时间排序，否则移动极差会算到"上个月最后一点与本月第一点"这种假相邻关系上。
        var rawSampleCount = samples.Count;
        var points = samples
            .Where(p => p.PurposeSnapshot.IsStatisticalMeasurement())
            .OrderBy(p => p.Time)
            .ToList();
        var excludedCount = Math.Max(0, rawSampleCount - points.Count);

        // 配置里的生效限值（点位默认 + 型号覆盖）。它有两个用途：
        // 目标值（没有随记录落库），以及给"限值列还是 null"的老数据兜底。
        // 型号必须取"报表筛的那个"：筛了 A100 却拿当前生效型号的覆盖限值去兜底，
        // 算出来的 Cp/Cpk 与图上那批样本不是一套口径。
        var limitsRecipe = ResolveLimitsRecipe(snapshot, recipeCode);
        var configLimits = RecipeLimitResolver.Resolve(tag, limitsRecipe);

        // 按采集时落库的规格限切连续段：限值一动就断，每段各自算能力指数与控制限。
        var runs = new List<(double? Lower, double? Upper, bool FromConfig, List<TrendPoint> Points)>();
        foreach (var point in points)
        {
            // 两列都没值 = 那批数据还没有"限值随记录落库"，只能按当前配置估；
            // 相邻的同类点归同一段，因为它们本来就是同一个口径。
            var fromConfig = point.LowerLimit is null && point.UpperLimit is null;
            var lower = fromConfig ? configLimits.Lower : point.LowerLimit;
            var upper = fromConfig ? configLimits.Upper : point.UpperLimit;

            if (runs.Count > 0 && runs[^1].Lower == lower && runs[^1].Upper == upper && runs[^1].FromConfig == fromConfig)
            {
                runs[^1].Points.Add(point);
            }
            else
            {
                runs.Add((lower, upper, fromConfig, [point]));
            }
        }

        var segments = new List<ProcessCapabilitySegment>();
        var start = 0;
        foreach (var run in runs)
        {
            segments.Add(BuildSegment(segments.Count + 1, start, run, configLimits, tag.SpcRuleMask, tag.FrozenControlLimits));
            start += run.Points.Count;
        }

        if (segments.Count == 0)
        {
            // 空区间也要有一段，界面才能照旧显示"区间内没有采样数据"而不是空白。
            segments.Add(BuildEmptySegment(configLimits, from, to, tag.FrozenControlLimits));
        }

        var draft = new ProcessCapabilityReport
        {
            TagId = tag.Id,
            TagName = tag.Name,
            Unit = tag.Unit,
            TargetValue = configLimits.Target,
            RecipeCode = limitsRecipe?.Code ?? "",
            Samples = points,
            Segments = segments
        };

        // 统一指标口径：每段 Cp/Cpk/Ppk 都带样本数、排除数、公式与统计版本；界面与导出直接渲染模型。
        var settings = snapshot.Settings;
        ShiftWindow.Normalize(settings.ShiftStartHour, settings.ShiftLengthHours, out var startHour, out var lengthHours);
        var context = new MetricContext(
            from, to, snapshot.Version, startHour, lengthHours, recipeCode, _clock.GetLocalNow());
        var metrics = ReportMetricFactory.Spc(draft, context, excludedCount, tag.SpcRuleMask);
        return new ProcessCapabilityReport
        {
            TagId = draft.TagId,
            TagName = draft.TagName,
            Unit = draft.Unit,
            TargetValue = draft.TargetValue,
            RecipeCode = draft.RecipeCode,
            Samples = draft.Samples,
            Segments = draft.Segments,
            Metrics = metrics,
            Statistics = metrics.FirstOrDefault()?.Metadata.Version
                         ?? StatisticsVersions.Build(
                             StatisticsVersions.SpcFormula,
                             StatisticsVersions.SpcAlgorithm,
                             context.ParameterVersion(tag.SpcRuleMask ?? 0),
                             context.CalculatedAt,
                             from,
                             to,
                             $"点位 {tag.Name}，按采集时落库的规格限分段")
        };
    }

    /// <summary>
    /// 报表的型号筛选 → 兜底限值所依据的型号。
    /// null（不限型号）沿用当前生效型号；""（未选型号）只用点位默认限值；
    /// 指定编码取该型号 —— 既认当前编码也认历史编码（筛选下拉的选项来自历史记录，里面就有旧码），
    /// 编码不存在或已停用时 <see cref="RecipeLimitResolver"/> 自会回落到默认限值。
    /// </summary>
    private static Recipe? ResolveLimitsRecipe(AppConfigurationSnapshot snapshot, string? recipeCode)
        => recipeCode switch
        {
            null => snapshot.ActiveRecipe,
            "" => null,
            var code => CurveRecipeScope.FindByAnyCode(snapshot.Recipes, code)
        };

    private static ProcessCapabilitySegment BuildSegment(
        int number,
        int startIndex,
        (double? Lower, double? Upper, bool FromConfig, List<TrendPoint> Points) run,
        TagLimits configLimits,
        int? ruleMask,
        FrozenControlLimits? frozenControlLimits)
    {
        var values = run.Points.Select(p => p.Value).ToList();
        var summary = SpcCalculator.Compute(values, run.Lower, run.Upper, configLimits.Target, frozenControlLimits);

        return new ProcessCapabilitySegment
        {
            Number = number,
            StartIndex = startIndex,
            Count = run.Points.Count,
            StartTime = run.Points[0].Time,
            EndTime = run.Points[^1].Time,
            LowerLimit = run.Lower,
            UpperLimit = run.Upper,
            LimitsFromConfig = run.FromConfig,
            Summary = summary,
            // 判异序号是段内 0 起的，必须换算成全窗口序号，否则界面点托盘会点到别的段上。
            Violations = SpcRuleEvaluator.Evaluate(values, summary, ruleMask)
                .Select(v => v with
                {
                    StartIndex = v.StartIndex + startIndex,
                    EndIndex = v.EndIndex + startIndex
                })
                .ToList()
        };
    }

    private static ProcessCapabilitySegment BuildEmptySegment(
        TagLimits configLimits,
        DateTime from,
        DateTime to,
        FrozenControlLimits? frozenControlLimits)
    {
        var summary = SpcCalculator.Compute([], configLimits.Lower, configLimits.Upper, configLimits.Target, frozenControlLimits);
        return new ProcessCapabilitySegment
        {
            Number = 1,
            StartTime = from,
            EndTime = to,
            LowerLimit = configLimits.Lower,
            UpperLimit = configLimits.Upper,
            LimitsFromConfig = true,
            Summary = summary
        };
    }
}
