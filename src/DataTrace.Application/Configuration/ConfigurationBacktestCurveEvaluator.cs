using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

/// <summary>使用历史曲线特征行按配置侧曲线判据复算波形结论；缺少历史曲线/特征时标记为无法回测。</summary>
internal static class ConfigurationBacktestCurveEvaluator
{
    public static bool IsPositionOccupied(CollectRecord record, int position)
    {
        var product = record.Products?.FirstOrDefault(p => p is not null && p.PositionIndex == position);
        if (product is not null)
        {
            return product.Occupied;
        }

        if (position == 0)
        {
            return true;
        }

        return (record.TagValues?.Any(t => t is not null && t.PositionIndex == position) ?? false)
               || (record.Curves?.Any(c => c is not null && c.PositionIndex == position) ?? false);
    }

    public static void Evaluate(BacktestSideEvaluation side, CollectRecord record)
    {
        var station = side.Station;
        if (station is null)
        {
            return;
        }

        var curves = (station.Curves ?? [])
            .Where(c => c is not null && c.Enabled)
            .OrderBy(c => c.PositionIndex)
            .ThenBy(c => c.Id);
        foreach (var curve in curves)
        {
            if (!IsPositionOccupied(record, curve.PositionIndex))
            {
                continue;
            }

            var activeCriteria = (curve.Criteria ?? [])
                .Where(c => c is not null
                            && c.Enabled
                            && HasAnyThreshold(c)
                            && CurveCriterionEvaluator.TargetsExistingSeries(curve, c))
                .OrderBy(c => c.Id)
                .ToList();
            if (activeCriteria.Count == 0)
            {
                continue;
            }

            var curveRecord = FindCurveRecord(record, curve);
            if (curveRecord is null)
            {
                side.AddUnbacktestable(
                    ConfigurationBacktestUnbacktestableReason.MissingCurveData,
                    $"曲线 {CurveLabel(curve)} 缺少历史曲线记录");
                continue;
            }

            var features = (curveRecord.Features ?? []).Where(f => f is not null).ToList();
            if (features.Count == 0)
            {
                side.AddUnbacktestable(
                    ConfigurationBacktestUnbacktestableReason.MissingCurveData,
                    $"曲线 {CurveLabel(curve)} 缺少历史特征数据");
                continue;
            }

            var curveSeries = (curve.Series ?? []).Where(s => s is not null).ToList();
            var primarySeries = CurveCriterionEvaluator.PrimarySeries(curve);
            var accumulators = new Dictionary<string, CurveSeriesAccumulator>(StringComparer.OrdinalIgnoreCase);
            foreach (var criterion in activeCriteria)
            {
                var targetName = criterion.SeriesName?.Trim();
                CurveSeries? targetSeries;
                if (string.IsNullOrEmpty(targetName))
                {
                    targetSeries = primarySeries;
                }
                else
                {
                    targetSeries = curveSeries.FirstOrDefault(s =>
                        string.Equals((s.Name ?? "").Trim(), targetName, StringComparison.OrdinalIgnoreCase));
                }

                if (targetSeries is null)
                {
                    continue;
                }

                var seriesIndex = IndexOfSeries(curveSeries, targetSeries);
                var seriesName = string.IsNullOrWhiteSpace(targetSeries.Name)
                    ? (seriesIndex == 0 ? "主序列" : $"序列{seriesIndex + 1}")
                    : targetSeries.Name.Trim();
                var feature = FindFeature(features, targetSeries, curveSeries);
                if (feature is null)
                {
                    side.AddUnbacktestable(
                        ConfigurationBacktestUnbacktestableReason.MissingCurveData,
                        $"曲线 {CurveLabel(curve)} 序列 {seriesName} 缺少历史特征数据");
                    continue;
                }

                if (!accumulators.TryGetValue(seriesName, out var accumulator))
                {
                    accumulator = new CurveSeriesAccumulator(seriesName);
                    accumulators[seriesName] = accumulator;
                }

                var reasons = CurveCriterionEvaluator.Evaluate(criterion, ToFeatureSet(feature));
                foreach (var reason in reasons)
                {
                    if (!accumulator.Reasons.Contains(reason, StringComparer.Ordinal))
                    {
                        accumulator.Reasons.Add(reason);
                    }
                }
            }

            if (accumulators.Count == 0)
            {
                continue;
            }

            var outcome = new BacktestCurveOutcome();
            foreach (var accumulator in accumulators.Values.OrderBy(a => a.SeriesName, StringComparer.OrdinalIgnoreCase))
            {
                if (accumulator.Reasons.Count > 0)
                {
                    side.Ng = true;
                    outcome.Series.Add(new BacktestCurveSeriesOutcome(
                        curve.Id,
                        curve.Code,
                        curve.Name,
                        accumulator.SeriesName,
                        ConfigurationBacktestVerdictTokens.Ng,
                        string.Join("；", accumulator.Reasons)));
                }
                else
                {
                    outcome.Series.Add(new BacktestCurveSeriesOutcome(
                        curve.Id,
                        curve.Code,
                        curve.Name,
                        accumulator.SeriesName,
                        ConfigurationBacktestVerdictTokens.Ok,
                        null));
                }
            }

            if (outcome.Series.Count > 0)
            {
                side.CurveOutcomes.Add(outcome);
            }
        }
    }

    private static CurveRecord? FindCurveRecord(CollectRecord record, CurveDefinition curve)
    {
        var records = (record.Curves ?? []).Where(c => c is not null).ToList();
        if (records.Count == 0)
        {
            return null;
        }

        var byId = records.Where(c => c.CurveDefinitionId == curve.Id).ToList();
        if (byId.Count > 0)
        {
            return byId.FirstOrDefault(c => c.PositionIndex == curve.PositionIndex) ?? byId[0];
        }

        var byCode = records
            .Where(c => string.Equals((c.CurveCode ?? "").Trim(), (curve.Code ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byCode.Count == 0)
        {
            return null;
        }

        return byCode.FirstOrDefault(c => c.PositionIndex == curve.PositionIndex) ?? byCode[0];
    }

    private static CurveFeature? FindFeature(
        IReadOnlyList<CurveFeature> features,
        CurveSeries targetSeries,
        IReadOnlyList<CurveSeries> curveSeries)
    {
        var name = (targetSeries.Name ?? "").Trim();
        if (name.Length > 0)
        {
            return features.FirstOrDefault(f => string.Equals((f.SeriesName ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase));
        }

        var index = IndexOfSeries(curveSeries, targetSeries);
        return index >= 0 && index < features.Count ? features[index] : null;
    }

    private static int IndexOfSeries(IReadOnlyList<CurveSeries> series, CurveSeries target)
    {
        for (var i = 0; i < series.Count; i++)
        {
            if (ReferenceEquals(series[i], target))
            {
                return i;
            }
        }

        return -1;
    }

    private static CurveFeatureSet ToFeatureSet(CurveFeature feature)
        => new()
        {
            IsValid = true,
            PointCount = feature.PointCount,
            Min = feature.Min,
            MinIndex = feature.MinIndex,
            Peak = feature.Peak,
            PeakIndex = feature.PeakIndex,
            Mean = feature.Mean,
            StdDev = feature.StdDev,
            Area = feature.Area,
            RiseSlope = feature.RiseSlope,
            HoldSlope = feature.HoldSlope,
            RiseIndex = feature.RiseIndex,
            RiseSpan = feature.RiseSpan,
            FallRatio = feature.FallRatio,
            MaxStep = feature.MaxStep,
            Oscillations = feature.Oscillations
        };

    private static bool HasAnyThreshold(CurveCriterion criterion)
        => criterion.PeakMin is not null || criterion.PeakMax is not null
           || criterion.MeanMin is not null || criterion.MeanMax is not null
           || criterion.AreaMin is not null || criterion.AreaMax is not null
           || criterion.RiseSlopeMin is not null || criterion.RiseSlopeMax is not null
           || criterion.HoldSlopeMin is not null || criterion.HoldSlopeMax is not null
           || criterion.FallRatioMax is not null || criterion.MaxStepMax is not null
           || criterion.StdDevMax is not null || criterion.OscillationMax is not null;

    private static string CurveLabel(CurveDefinition curve)
        => string.IsNullOrWhiteSpace(curve.Name) ? curve.Code : $"{curve.Code} {curve.Name}";

    private sealed class CurveSeriesAccumulator(string seriesName)
    {
        public string SeriesName { get; } = seriesName;
        public List<string> Reasons { get; } = [];
    }
}
