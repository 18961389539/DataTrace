using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 质量趋势预测与提前预警服务：读取配置点位与月库趋势点（只读），按时间桶聚合后交给纯算法引擎，
/// 输出每个点位的五项算法结果、预警建议以及同一批历史数据上的滚动回测。
/// </summary>
public sealed class TrendPredictionService : ITrendPredictionService
{
    /// <summary>单个点位一次最多读取的原始样本数，避免高频点位 7×24 小时窗口拖垮内存。</summary>
    public const int MaxRawSamplesPerTag = 50000;

    private readonly IConfigRepository _config;
    private readonly IRuntimeAnalytics _runtime;
    private readonly TrendPredictionOptions _options;
    private readonly TimeProvider _clock;

    public TrendPredictionService(
        IConfigRepository config,
        IRuntimeAnalytics runtime,
        TrendPredictionOptions? options = null,
        TimeProvider? clock = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _options = TrendPredictionEngine.Normalize(options ?? new TrendPredictionOptions());
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<TrendPredictionReport> AnalyzeAsync(
        TrendPredictionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.To <= request.From)
        {
            throw new ArgumentException("分析结束时间必须晚于开始时间", nameof(request));
        }

        var bucketMinutes = TrendPredictionEngine.NormalizeBucketMinutes(request.BucketMinutes);
        var maxBuckets = request.MaxBuckets <= 0 ? 720 : Math.Clamp(request.MaxBuckets, 24, 5000);
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var stationFilter = string.IsNullOrWhiteSpace(request.StationCode) ? null : request.StationCode.Trim();
        var recipeFilter = string.IsNullOrWhiteSpace(request.RecipeCode) ? null : request.RecipeCode.Trim();
        var limitsRecipe = ResolveLimitsRecipe(snapshot, recipeFilter);
        var notes = new List<string>();

        var targets = ResolveTargets(snapshot, request.TagId, stationFilter);
        if (targets.Count == 0)
        {
            notes.Add(request.TagId is { } missingId
                ? $"点位 #{missingId} 不存在或不在所选工站范围内。"
                : "所选范围内没有启用的质量测量点位（需为数值型 QualityMeasurement 点位）。");
            return new TrendPredictionReport
            {
                GeneratedAt = _clock.GetLocalNow().DateTime,
                From = request.From,
                To = request.To,
                BucketMinutes = bucketMinutes,
                ScannedTagCount = 0,
                TagsWithDataCount = 0,
                Tags = [],
                Backtest = new TrendBacktestSummary { Evaluated = false, Note = "没有可分析的点位。" },
                Summary = notes[0],
                Notes = notes
            };
        }

        var results = new List<TrendPredictionResult>();
        var withData = 0;
        foreach (var (tag, station) in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var limits = RecipeLimitResolver.Resolve(tag, limitsRecipe);
            var points = await _runtime.QueryTagTrendAsync(
                    request.From,
                    request.To,
                    tag.Id,
                    recipeFilter,
                    MaxRawSamplesPerTag + 1,
                    cancellationToken)
                .ConfigureAwait(false);
            var truncated = points.Count > MaxRawSamplesPerTag;
            var usedPoints = truncated ? points.Skip(points.Count - MaxRawSamplesPerTag).ToList() : points;
            if (truncated)
            {
                notes.Add($"点位 {FormatTag(station, tag)} 原始样本达到 {MaxRawSamplesPerTag} 条上限，仅分析最近样本，历史窗口可能不完整。");
            }

            var buckets = TrendBucketBuilder.Build(usedPoints, bucketMinutes, limits);
            if (buckets.Count > maxBuckets)
            {
                buckets = buckets.Skip(buckets.Count - maxBuckets).ToList();
                notes.Add($"点位 {FormatTag(station, tag)} 的时间桶数超过上限 {maxBuckets}，仅保留最近 {maxBuckets} 个桶。");
            }

            if (buckets.Count > 0)
            {
                withData++;
            }

            var input = new TrendPredictionInput
            {
                TagId = tag.Id,
                TagName = tag.Name,
                StationId = station.Id,
                StationCode = station.Code,
                StationName = station.Name,
                Unit = tag.Unit?.Trim() ?? "",
                RecipeCode = recipeFilter ?? "",
                BucketMinutes = bucketMinutes,
                Buckets = buckets
            };
            var result = TrendPredictionEngine.Analyze(input, _options);
            if (result.Buckets.Count == 0)
            {
                result = result with
                {
                    From = request.From,
                    To = request.To,
                    AlertMessage = $"{FormatTag(station, tag)} 所选范围内没有可用的数值样本。"
                };
            }

            results.Add(result);
        }

        var ordered = results
            .OrderByDescending(item => item.AlertLevel)
            .ThenBy(item => item.Forecast.HoursToLimit ?? double.MaxValue)
            .ThenByDescending(item => item.Forecast.RSquared)
            .ThenBy(item => item.TagId)
            .ToList();
        var backtest = TrendPredictionEngine.CombineBacktests(ordered.Select(item => item.Backtest).ToList());
        var warningCount = ordered.Count(item => item.AlertLevel >= TrendAlertLevel.Warning);
        var criticalCount = ordered.Count(item => item.AlertLevel == TrendAlertLevel.Critical);
        var watchCount = ordered.Count(item => item.AlertLevel == TrendAlertLevel.Watch);
        var summary = BuildSummary(ordered, withData, warningCount, criticalCount, watchCount, backtest);
        return new TrendPredictionReport
        {
            GeneratedAt = _clock.GetLocalNow().DateTime,
            From = request.From,
            To = request.To,
            BucketMinutes = bucketMinutes,
            ScannedTagCount = targets.Count,
            TagsWithDataCount = withData,
            Tags = ordered,
            Backtest = backtest,
            Summary = summary,
            Notes = notes.Distinct(StringComparer.Ordinal).ToList()
        };
    }

    private static Recipe? ResolveLimitsRecipe(AppConfigurationSnapshot snapshot, string? recipeFilter)
    {
        if (recipeFilter is null)
        {
            return snapshot.ActiveRecipe;
        }

        return snapshot.Recipes.FirstOrDefault(recipe =>
                   string.Equals(recipe.Code, recipeFilter, StringComparison.OrdinalIgnoreCase))
               ?? snapshot.Recipes.FirstOrDefault(recipe =>
                   recipe.PreviousCodes?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .Contains(recipeFilter, StringComparer.OrdinalIgnoreCase) == true);
    }

    private static List<(TagDefinition Tag, Station Station)> ResolveTargets(
        AppConfigurationSnapshot snapshot,
        int? tagId,
        string? stationFilter)
    {
        var stations = snapshot.Stations
            .Where(station => stationFilter is null
                              || string.Equals(station.Code?.Trim(), stationFilter, StringComparison.OrdinalIgnoreCase));
        if (tagId is { } id)
        {
            return stations
                .SelectMany(station => station.Tags
                    .Where(tag => tag.Id == id)
                    .Select(tag => (tag, station)))
                .ToList();
        }

        return snapshot.Stations
            .Where(station => station.Enabled
                              && (stationFilter is null
                                  || string.Equals(station.Code?.Trim(), stationFilter, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(station => station.Tags
                .Where(tag => tag.Enabled && tag.Purpose == TagPurpose.QualityMeasurement)
                .Select(tag => (tag, station)))
            .OrderBy(item => item.station.Sequence)
            .ThenBy(item => item.tag.Id)
            .ToList();
    }

    private static string BuildSummary(
        IReadOnlyList<TrendPredictionResult> results,
        int withData,
        int warningCount,
        int criticalCount,
        int watchCount,
        TrendBacktestSummary backtest)
    {
        if (results.Count == 0)
        {
            return "没有可分析的点位。";
        }

        var backtestText = backtest.Evaluated
            ? $" 历史回测（{backtest.EvaluatedOrigins} 个评估时刻）：预警 {backtest.WarningCount} 次，误报率 {Percent(backtest.FalseAlarmRate)}，平均提前 {Hours(backtest.AverageLeadTimeHours)}。"
            : "";
        if (warningCount == 0)
        {
            var suffix = watchCount > 0 ? $"，其中 {watchCount} 个点位波动增大仅列为关注" : "";
            return $"共分析 {results.Count} 个点位（{withData} 个有数据），未发现进入预警窗口的趋势{suffix}。{backtestText}".TrimEnd();
        }

        var top = results
            .Where(item => item.AlertLevel >= TrendAlertLevel.Warning)
            .Take(2)
            .ToList();
        var names = string.Join("、", top.Select(item =>
        {
            var prefix = string.Join(" ", new[] { item.StationCode, item.TagName }.Where(part => !string.IsNullOrWhiteSpace(part)));
            var eta = item.Forecast.Triggered && item.Forecast.HoursToLimit is { } hours
                ? $"（预计约 {hours.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} 小时后接近规格{item.Forecast.LimitSide}）"
                : "";
            return $"{prefix}{eta}";
        }));
        var levelText = criticalCount > 0
            ? $"发现 {warningCount} 个预警点位，其中 {criticalCount} 个为紧急"
            : $"发现 {warningCount} 个预警点位";
        return $"{levelText}：{names}。建议优先核查趋势最快的点位，并结合下方算法与历史回测确认。{backtestText}".TrimEnd();
    }

    private static string FormatTag(Station station, TagDefinition tag)
    {
        var parts = new[] { station.Code, station.Name, tag.Name }.Where(part => !string.IsNullOrWhiteSpace(part));
        return string.Join(" ", parts);
    }

    private static string Percent(double? value)
        => value is { } rate ? (rate * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%" : "—";

    private static string Hours(double? value)
        => value is { } hours ? hours.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " 小时" : "—";
}
