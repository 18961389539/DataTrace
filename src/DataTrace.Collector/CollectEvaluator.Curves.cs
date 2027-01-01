using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

/// <summary>阶段 7：曲线处理（纯计算：特征提取、基线偏差、曲线判据、载荷组装与产品位收口）。</summary>
public static class CurveProcessor
{
    public static CollectAssessment Process(
        Station station,
        PlcConnection connection,
        DecodedStationSample decoded,
        Recipe? recipe,
        CurveBaselineSnapshot? baseline,
        QualityEvaluationState state)
    {
        for (var pos = 0; pos <= station.PositionCount; pos++)
        {
            var slot = state.Positions[pos];
            if (pos > 0 && !slot.Occupied)
            {
                continue;
            }

            foreach (var curve in station.Curves.Where(c => c.Enabled && c.PointCount > 0 && c.PositionIndex == pos))
            {
                var seriesPayloads = new List<CurveSeriesPayload>();
                var featureRows = new List<CurveFeature>();
                var primarySeries = CurveCriterionEvaluator.PrimarySeries(curve);
                var curveKind = CurveDataQualityAnalyzer.Classify(curve);
                var curveSamples = curve.Series
                    .Select(series => (Series: series, Sample: decoded.Curves[(curve.Id, series.Id)]))
                    .ToList();
                CurveDataQualityReport? xyQuality = null;
                if (curveKind == CurveKind.XyProcess)
                {
                    var xValues = curveSamples.FirstOrDefault(item => item.Series.Role == SeriesRole.X)
                        .Sample?.Values;
                    var yValues = curveSamples.FirstOrDefault(item => item.Series.Role == SeriesRole.Y)
                        .Sample?.Values;
                    xyQuality = CurveDataQualityAnalyzer.AnalyzeXy(
                        xValues,
                        yValues,
                        expectedPointCount: curve.PointCount);
                }

                // 每条曲线自己的判定（实时看板按曲线着色）：判据违例=NG、全过=OK、
                // 未配判据=null（未判定）。整站 NG 不再把所有曲线染红。
                string? curveNgReason = null;
                IReadOnlyList<string> skippedCriteria = [];
                IReadOnlyList<CurveSegment> segments = [];
                if (curveKind == CurveKind.XyProcess)
                {
                    var yValues = curveSamples.FirstOrDefault(item => item.Series.Role == SeriesRole.Y)
                        .Sample?.Values;
                    segments = CurveDataQualityAnalyzer.SegmentXy(
                        curveSamples.FirstOrDefault(item => item.Series.Role == SeriesRole.X).Sample?.Values,
                        yValues);
                }

                foreach (var series in curve.Series)
                {
                    var sample = decoded.Curves[(curve.Id, series.Id)];
                    var values = sample.Values;
                    var quality = xyQuality ?? CurveDataQualityAnalyzer.Analyze(
                        values,
                        expectedPointCount: curve.PointCount);
                    var dataInvalid = sample.Truncated
                        || !quality.IsUsable
                        || quality.Category is CurveAnomalyCategory.InvalidData
                            or CurveAnomalyCategory.DeviceFault
                            or CurveAnomalyCategory.Undecidable;
                    if (dataInvalid)
                    {
                        state.ValidationError = true;
                        skippedCriteria = DescribeSkippedCriteria(curve);
                        if (sample.Truncated)
                        {
                            curveNgReason ??= $"{series.Name} 波形数据长度不足；已保留原始曲线，跳过曲线判据";
                            state.ValidationMessage ??= $"{curve.Name}波形序列 {series.Name} 长度不足；已保留原始波形，跳过曲线判据：{string.Join("、", skippedCriteria)}";
                        }
                        else
                        {
                            var isMissing = quality.MissingPointCount > 0;
                            var reasonText = isMissing
                                ? $"包含 NaN 或 Infinity（{string.Join("；", quality.Anomalies.Select(a => a.Message).Distinct())}）"
                                : string.Join("；", quality.Anomalies.Select(a => a.Message).Distinct());
                            state.ValidationMessage ??=
                                $"{curve.Name}波形序列 {series.Name} {reasonText}；已保留原始波形，跳过曲线判据：{string.Join("、", skippedCriteria)}";
                            curveNgReason ??= isMissing
                                ? $"{series.Name} 序列包含无效值，无法判定"
                                : $"{series.Name} 传感器/设备数据异常（{quality.Category}），无法判定";
                        }
                    }
                    else
                    {
                        // 判定始终使用完整采样；单点尖峰不会被抽稀或平滑掩盖。
                        var features = CurveFeatureExtractor.Extract(values);
                        if (!features.IsValid)
                        {
                            state.ValidationError = true;
                            skippedCriteria = DescribeSkippedCriteria(curve);
                            state.ValidationMessage ??= $"{curve.Name}波形序列 {series.Name} 包含 NaN 或 Infinity；已保留原始曲线，跳过特征与曲线判据";
                            curveNgReason ??= $"{series.Name} 序列包含无效值，无法判定";
                        }
                        else
                        {
                            var featureRow = CurveFeatureExtractor.ToEntity(series.Name, series.Role, features);
                            ApplyBaselineDeviation(featureRow, curve.Id, recipe, baseline);
                            featureRows.Add(featureRow);

                            foreach (var criterion in curve.Criteria)
                            {
                                if (!CurveCriterionEvaluator.AppliesTo(criterion, series, primarySeries))
                                {
                                    continue;
                                }

                                var reasons = CurveCriterionEvaluator.Evaluate(criterion, features);
                                if (reasons.Count == 0)
                                {
                                    continue;
                                }

                                state.QualityRejected = true;
                                slot.Judgements.Add(Judgement.Ng);
                                var reason = $"{curve.Name}波形异常：{reasons[0]}";
                                slot.NgReason ??= reason;
                                curveNgReason ??= reason;
                                state.Explanations.Add(new RuleExplanation
                                {
                                    Rule = $"CurveCriterion:{curve.Code}",
                                    TagName = curve.Name,
                                    Result = "Ng",
                                    Message = reason
                                });
                            }
                        }
                    }

                    seriesPayloads.Add(new CurveSeriesPayload
                    {
                        Name = series.Name,
                        Role = series.Role,
                        Values = values,
                        IsDiscrete = series.DataType == PlcDataType.Bool
                                     || ((series.DataType is PlcDataType.Int16 or PlcDataType.Int32)
                                         && series.Scale == 1
                                         && series.Offset == 0)
                    });
                }

                state.Curves.Add(new CurvePayloadWrite
                {
                    Record = new CurveRecord
                    {
                        CurveDefinitionId = curve.Id,
                        CurveCode = curve.Code,
                        CurveName = curve.Name,
                        PositionIndex = pos,
                        PointCount = curve.PointCount
                    },
                    Payload = new CurvePayload { PointCount = curve.PointCount, Series = seriesPayloads },
                    Features = featureRows,
                    Judgement = curveNgReason is not null
                        ? Judgement.Ng
                        : curve.Criteria.Count > 0 ? Judgement.Ok : null,
                    JudgementReason = curveNgReason,
                    Kind = curveKind,
                    DataQuality = xyQuality ?? curveSamples
                        .Select(item => CurveDataQualityAnalyzer.Analyze(item.Sample.Values, expectedPointCount: curve.PointCount))
                        .FirstOrDefault(),
                    SkippedCriteria = skippedCriteria,
                    Segments = segments
                });
            }
        }

        var products = new List<ProductRecord>();
        for (var pos = 0; pos <= station.PositionCount; pos++)
        {
            var slot = state.Positions[pos];
            if (pos > 0 && !slot.Occupied)
            {
                products.Add(new ProductRecord
                {
                    PositionIndex = pos,
                    Occupied = false,
                    Judgement = Judgement.None,
                    NgReason = station.PositionCount > 1 ? "已剔除" : null
                });
                continue;
            }

            if (pos > 0)
            {
                products.Add(new ProductRecord
                {
                    PositionIndex = pos,
                    Occupied = true,
                    Judgement = LimitEvaluator.Combine(slot.Judgements),
                    NgReason = slot.NgReason
                });
            }
        }

        return new CollectAssessment
        {
            TagValues = state.TagValues,
            Products = products,
            Curves = state.Curves,
            Explanations = state.Explanations,
            ValidationError = state.ValidationError,
            QualityRejected = state.QualityRejected,
            ValidationMessage = state.ValidationMessage
        };
    }

    private static IReadOnlyList<string> DescribeSkippedCriteria(CurveDefinition curve)
    {
        if (curve.Criteria.Count == 0)
        {
            return ["曲线判据（未配置）"];
        }

        return curve.Criteria
            .Select(criterion =>
            {
                var fields = new List<string>();
                if (criterion.PeakMin is not null || criterion.PeakMax is not null) fields.Add("Peak");
                if (criterion.MeanMin is not null || criterion.MeanMax is not null) fields.Add("Mean");
                if (criterion.AreaMin is not null || criterion.AreaMax is not null) fields.Add("Area");
                if (criterion.RiseSlopeMin is not null || criterion.RiseSlopeMax is not null) fields.Add("RiseSlope");
                if (criterion.HoldSlopeMin is not null || criterion.HoldSlopeMax is not null) fields.Add("HoldSlope");
                if (criterion.FallRatioMax is not null) fields.Add("FallRatio");
                if (criterion.MaxStepMax is not null) fields.Add("MaxStep");
                if (criterion.StdDevMax is not null) fields.Add("StdDev");
                if (criterion.OscillationMax is not null) fields.Add("Oscillation");
                var name = fields.Count > 0 ? string.Join("/", fields) : "未配置限值";
                return string.IsNullOrWhiteSpace(criterion.SeriesName)
                    ? name
                    : $"{criterion.SeriesName}:{name}";
            })
            .ToList();
    }

    private static void ApplyBaselineDeviation(
        CurveFeature row,
        int curveDefinitionId,
        Recipe? recipe,
        CurveBaselineSnapshot? baseline)
    {
        if (baseline is null)
        {
            return;
        }

        var recipeCode = recipe?.Code ?? "";
        if (!string.Equals(baseline.RecipeCode, recipeCode, StringComparison.Ordinal))
        {
            return;
        }

        var template = baseline.Find(curveDefinitionId, row.SeriesName);
        if (template is null)
        {
            return;
        }

        var score = CurveTemplateMatcher.Score(template, row);
        row.DeviationRmsZ = score.RmsZ;
        row.DeviationVerdict = score.Verdict;
        row.DeviationWorstDimension = score.WorstDimension;
        row.BaselineSampleCount = template.SampleCount;
    }
}
