using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 自动数据质量分析服务：定期拉最近生产样本，跑 10 类异常检测，结果进内存缓存。
/// </summary>
/// <remarks>
/// <para>
/// 定位是**只读诊断**：任何倍率/类型/字序建议都不落配置，界面上的"试算倍率"只算不说改。
/// 真要改参数，工程师打开点位配置自己确认后保存 —— 诊断不代替人做决定。
/// </para>
/// <para>
/// 误报抑制三条硬规则：停机（没有生产周期）不报过程类异常；固定状态码/身份/诊断用途不报"长期不变"；
/// 样本不足只记不报。产品型号在取样时按主导型号收窄，避免换型把分布打乱。
/// </para>
/// </remarks>
public sealed class TagQualityDiagnosisService : ITagQualityDiagnosisService
{
    private readonly IConfigRepository _config;
    private readonly IRuntimeStore _store;
    private readonly ITagQualityDiagnosisCache _cache;
    private readonly ILogger<TagQualityDiagnosisService> _logger;
    private readonly TagQualityOptions _options;
    private readonly TimeSpan _lookback;

    public TagQualityDiagnosisService(
        IConfigRepository config,
        IRuntimeStore store,
        ITagQualityDiagnosisCache cache,
        ILogger<TagQualityDiagnosisService> logger,
        TagQualityOptions? options = null,
        TimeSpan? lookback = null)
    {
        _config = config;
        _store = store;
        _cache = cache;
        _logger = logger;
        _options = options ?? TagQualityOptions.Default;
        _lookback = lookback ?? TimeSpan.FromDays(7);
    }

    public TagQualityDiagnosisReport Current => _cache.Current;

    public async Task<TagQualityDiagnosisReport> AnalyzeAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        var from = now - _lookback;
        var stations = await _config.GetStationsAsync(cancellationToken).ConfigureAwait(false);
        var findings = new List<TagQualityFinding>();
        var scannedTags = 0;
        var scannedSamples = 0;

        // 重复配置（地址）不依赖历史，先做，现场新配错的点立刻能看见。
        var allTags = stations
            .SelectMany(station => station.Tags.Where(tag => tag.Enabled).Select(tag => (Tag: tag, Station: station)))
            .ToList();
        findings.AddRange(TagQualityAnalyzer.AnalyzeConfigDuplicates(allTags, now));

        foreach (var station in stations.Where(s => s.Enabled))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var productionCycles = await _store
                .CountCollectRecordsAsync(from, now, station.Id, cancellationToken)
                .ConfigureAwait(false);
            var equipmentRunning = productionCycles >= _options.MinProductionCycles;

            var stationSamples = new List<(TagDefinition Tag, IReadOnlyList<TagQualitySample> Samples)>();

            foreach (var tag in station.Tags.Where(t => t.Enabled && t.Source != TagDataSource.Computed))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scannedTags++;

                var samples = await _store
                    .QueryTagQualitySamplesAsync(tag.Id, from, now, take: 400, recipeCode: null, cancellationToken)
                    .ConfigureAwait(false);
                scannedSamples += samples.Count;

                // 主导型号：多数样本的型号，用来把分布收窄到"现在在产的这一款"。
                var dominantRecipe = samples
                    .GroupBy(s => s.RecipeCode ?? "", StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .Select(g => g.Key)
                    .FirstOrDefault();

                // 型号占比过半才收窄；换型过渡期混样时不硬切，避免误报。
                if (!string.IsNullOrEmpty(dominantRecipe))
                {
                    var dominantCount = samples.Count(s => string.Equals(s.RecipeCode, dominantRecipe, StringComparison.Ordinal));
                    if (dominantCount >= samples.Count * 0.6)
                    {
                        samples = samples
                            .Where(s => string.Equals(s.RecipeCode, dominantRecipe, StringComparison.Ordinal))
                            .ToList();
                    }
                    else
                    {
                        dominantRecipe = null;
                    }
                }

                var context = new TagAnalysisContext(
                    SampleCount: samples.Count,
                    ProductionCycleCount: productionCycles,
                    EquipmentRunning: equipmentRunning,
                    IsStatusLike: IsStatusLike(tag),
                    IsIdentityOrDiagnostic: tag.Purpose is TagPurpose.Identity or TagPurpose.Diagnostic,
                    DominantRecipeCode: string.IsNullOrEmpty(dominantRecipe) ? null : dominantRecipe);

                var tagFindings = TagQualityAnalyzer.Analyze(tag, station, samples, context, _options, now);
                findings.AddRange(tagFindings);

                if (samples.Count >= _options.MinSamples)
                {
                    stationSamples.Add((tag, samples));
                }
            }

            findings.AddRange(
                TagQualityAnalyzer.AnalyzePairwiseDuplicates(station, stationSamples, _options, now));
        }

        var report = new TagQualityDiagnosisReport(
            GeneratedAt: now,
            Lookback: _lookback,
            Findings: findings
                .OrderByDescending(f => f.IsActionable)
                .ThenByDescending(f => f.Confidence)
                .ThenBy(f => f.StationCode, StringComparer.Ordinal)
                .ThenBy(f => f.TagName, StringComparer.Ordinal)
                .ToList(),
            ScannedTagCount: scannedTags,
            ScannedSampleCount: scannedSamples,
            Summary: findings.Count == 0
                ? $"已扫描 {scannedTags} 个点位 / {scannedSamples} 个样本，未发现数据质量异常。"
                : $"已扫描 {scannedTags} 个点位 / {scannedSamples} 个样本，发现 {findings.Count(f => f.IsActionable)} 条待处置、{findings.Count(f => f.IsSuppressed)} 条已抑制。");

        _cache.Publish(report);
        _logger.LogInformation("智能点位诊断完成：{Summary}", report.Summary);
        return report;
    }

    public IReadOnlyList<ScaleCandidate> TrialScale(
        double currentScale,
        double currentValue,
        double historicalMin,
        double historicalMax,
        string? unit)
        => TagQualityAnalyzer.TrialScale(currentScale, currentValue, historicalMin, historicalMax, unit);

    public IReadOnlyList<TagQualityFinding> FindByStation(int stationId)
        => Current.Findings.Where(item => item.StationId == stationId).ToList();

    /// <summary>
    /// 固定状态码/离散判定：值本来就应该长期不变或在小集合里跳，
    /// 报"长期不变""跳变"都是误报。
    /// </summary>
    private static bool IsStatusLike(TagDefinition tag)
        => tag.EvaluationMode is TagEvaluationMode.StatusCodeMap
            or TagEvaluationMode.Equals
            or TagEvaluationMode.NotEquals
            or TagEvaluationMode.AllowedSet
            or TagEvaluationMode.ForbiddenSet
            || tag.DataType == PlcDataType.Bool
            || (tag.Purpose == TagPurpose.DiscreteResult && tag.EvaluationMode != TagEvaluationMode.NumericRange);
}
