using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

public sealed class CollectAssessment
{
    public required List<TagValue> TagValues { get; init; }
    public required List<ProductRecord> Products { get; init; }
    public required List<CurvePayloadWrite> Curves { get; init; }
    public bool ValidationError { get; init; }
    public bool QualityRejected { get; init; }
    public string? ValidationMessage { get; init; }

    /// <summary>本次判定的规则解释集合（质量限值、曲线判据等），落库到 CollectRecord.ExplanationJson。</summary>
    public IReadOnlyList<RuleExplanation> Explanations { get; init; } = [];
}

/// <summary>字段解码阶段的产物：空位占用、点位原值、曲线原始序列。尚未应用限值或判据。</summary>
public sealed class DecodedStationSample
{
    /// <summary>按工站位索引 0..PositionCount；0 恒为占用，其余来自 occ_i 字。</summary>
    public required bool[] Occupied { get; init; }

    public required IReadOnlyDictionary<int, DecodedTagSample> Tags { get; init; }

    public required IReadOnlyDictionary<(int CurveId, int SeriesId), DecodedCurveSeries> Curves { get; init; }
}

/// <summary>单个点位的解码结果。</summary>
/// <param name="Numeric">数值型点位解码值（字符串/文件文本点位为 null）。</param>
/// <param name="Text">字符串点位或文件文本字段。</param>
/// <param name="HasWords">PLC 来源点位是否读到了字（必填校验口径与改造前一致）。</param>
/// <param name="FromFile">是否来自文件源。</param>
public sealed record DecodedTagSample(
    double? Numeric,
    string? Text,
    bool HasWords,
    bool FromFile,
    double? RawNumeric = null);

/// <summary>单条曲线序列的解码结果。</summary>
/// <param name="Values">点值数组；长度不足时未解出的尾部保持 0（与改造前一致）。</param>
/// <param name="Truncated">读取字长不足，由曲线处理阶段记入校验错误。</param>
public sealed record DecodedCurveSeries(float[] Values, bool Truncated);

/// <summary>质量判定阶段产出的可继续累加状态，供曲线处理阶段追加判定并最终组装成 <see cref="CollectAssessment"/>。</summary>
public sealed class QualityEvaluationState
{
    internal QualityEvaluationState(int positionCount)
    {
        Positions = new PositionSlot[positionCount + 1];
    }

    public List<TagValue> TagValues { get; } = [];

    public List<CurvePayloadWrite> Curves { get; } = [];

    public List<RuleExplanation> Explanations { get; } = [];

    public bool ValidationError { get; set; }

    public bool QualityRejected { get; set; }

    public string? ValidationMessage { get; set; }

    internal PositionSlot[] Positions { get; }

    internal sealed class PositionSlot(int index, bool occupied)
    {
        public int PositionIndex { get; } = index;

        public bool Occupied { get; } = occupied;

        public List<Judgement> Judgements { get; } = [];

        public string? NgReason { get; set; }
    }
}

/// <summary>阶段 5：字段解码（纯计算，不做限值与判据）。</summary>
public static class StationFieldDecoder
{
    public static DecodedStationSample Decode(
        Station station,
        PlcConnection connection,
        ReadPlan plan,
        ushort[][] buffers,
        FileSourceRead? source)
    {
        var occupied = new bool[station.PositionCount + 1];
        occupied[0] = true;
        for (var i = 1; i <= station.PositionCount; i++)
        {
            var key = $"occ_{i}";
            if (plan.Items.ContainsKey(key))
            {
                var w = plan.GetWords(key, buffers);
                occupied[i] = w.Length > 0 && w[0] != 0;
            }
            else
            {
                occupied[i] = true;
            }
        }

        var tags = new Dictionary<int, DecodedTagSample>();
        var curves = new Dictionary<(int CurveId, int SeriesId), DecodedCurveSeries>();
        for (var pos = 0; pos <= station.PositionCount; pos++)
        {
            if (pos > 0 && !occupied[pos])
            {
                continue;
            }

            foreach (var tag in station.Tags.Where(t => t.Enabled && t.PositionIndex == pos))
            {
                var fromFile = tag.Source == TagDataSource.JsonFile;
                double? numeric = null;
                double? rawNumeric = null;
                string? text = null;
                var hasWords = false;
                if (fromFile)
                {
                    var read = source?.Values.GetValueOrDefault(tag.Id);
                    text = read?.Text;
                    numeric = read?.Numeric;
                    rawNumeric = read?.Numeric;
                }
                else
                {
                    var words = plan.GetWords($"tag_{tag.Id}", buffers);
                    hasWords = words.Length > 0;
                    if (tag.DataType == PlcDataType.String)
                    {
                        text = ValueCodec.DecodeAscii(words, tag.Length, connection.StringHighByteFirst);
                    }
                    else
                    {
                        rawNumeric = ValueCodec.DecodeRawNumeric(words, tag.DataType, connection.FloatWordOrder);
                        numeric = ValueCodec.ApplyConversion(rawNumeric.Value, tag.Scale, tag.Offset);
                    }
                }

                tags[tag.Id] = new DecodedTagSample(numeric, text, hasWords, fromFile, rawNumeric);
            }

            foreach (var curve in station.Curves.Where(c => c.Enabled && c.PointCount > 0 && c.PositionIndex == pos))
            {
                foreach (var series in curve.Series)
                {
                    var words = plan.GetWords($"curve_{curve.Id}_{series.Id}", buffers);
                    var typeWords = ValueCodec.WordCountOf(series.DataType);
                    var stride = Math.Max(typeWords, series.StrideWords);
                    var values = new float[curve.PointCount];
                    var truncated = false;
                    for (var i = 0; i < curve.PointCount; i++)
                    {
                        var offset = i * stride;
                        if (offset + typeWords > words.Length)
                        {
                            truncated = true;
                            break;
                        }

                        values[i] = (float)ValueCodec.DecodeNumeric(
                            words.AsSpan(offset, typeWords).ToArray(),
                            series.DataType,
                            connection.FloatWordOrder,
                            series.Scale,
                            series.Offset);
                    }

                    curves[(curve.Id, series.Id)] = new DecodedCurveSeries(values, truncated);
                }
            }
        }

        return new DecodedStationSample
        {
            Occupied = occupied,
            Tags = tags,
            Curves = curves
        };
    }
}

/// <summary>阶段 6：质量判定（纯计算：点位限值、预警、必填校验与产品位初判）。</summary>
public static class QualityEvaluator
{
    public static QualityEvaluationState Evaluate(
        Station station,
        DecodedStationSample decoded,
        Recipe? recipe,
        IReadOnlyDictionary<int, TagLimits>? frozenLimits = null)
    {
        var state = new QualityEvaluationState(station.PositionCount);
        for (var pos = 0; pos <= station.PositionCount; pos++)
        {
            var occupied = pos == 0 || decoded.Occupied[pos];
            var slot = new QualityEvaluationState.PositionSlot(pos, occupied);
            state.Positions[pos] = slot;
            if (pos > 0 && !occupied)
            {
                continue;
            }

            foreach (var tag in station.Tags.Where(t => t.Enabled && t.PositionIndex == pos))
            {
                var sample = decoded.Tags[tag.Id];
                var fromFile = sample.FromFile;
                if (tag.DataType == PlcDataType.String && tag.IsRequired && string.IsNullOrWhiteSpace(sample.Text))
                {
                    state.ValidationError = true;
                }

                if (tag.IsRequired
                    && tag.DataType != PlcDataType.String
                    && (fromFile ? sample.Numeric is null : !sample.HasWords))
                {
                    state.ValidationError = true;
                }

                // 非数值范围模式（离散码比较/状态码映射/仅记录）走离散判定链，
                // 与试读（TrialTagDecoder）共用 DiscreteEvaluator，保证两边口径一致。
                if (tag.EvaluationMode != TagEvaluationMode.NumericRange)
                {
                    EvaluateDiscreteTag(tag, sample, pos, state, slot);
                    continue;
                }

                // 冻结的生效限值优先：后续工站用首站固化的那套判旧件，配置怎么改都不影响；
                // 表里没有的点位（会话开始后新加）才回落当前定义，并按现状解析默认+覆盖。
                var canJudgeLimits = tag.Purpose.CanJudgeAgainstLimits();
                var limits = !canJudgeLimits
                    ? default
                    : frozenLimits is not null && frozenLimits.TryGetValue(tag.Id, out var frozenTagLimits)
                        ? frozenTagLimits
                        : RecipeLimitResolver.Resolve(tag, recipe);
                var limitEvaluation = tag.DataType == PlcDataType.String || !canJudgeLimits
                    ? new LimitEvaluation(
                        LimitStatus.None,
                        new RuleExplanation
                        {
                            Rule = "NotApplicable",
                            TagName = tag.Name,
                            LowerLimit = limits.Lower,
                            UpperLimit = limits.Upper,
                            WarningLowerLimit = limits.WarningLower,
                            WarningUpperLimit = limits.WarningUpper,
                            Result = "None",
                            Message = "该点位不参与限值判定"
                        })
                    : LimitEvaluator.Explain(limits, sample.Numeric, tag.IsRequired);
                var status = limitEvaluation.Status;
                var outOfLimit = status == LimitStatus.OutOfSpec;
                var explanation = limitEvaluation.Explanation with
                {
                    TagName = tag.Name,
                    LowerLimit = limits.Lower,
                    UpperLimit = limits.Upper,
                    WarningLowerLimit = limits.WarningLower,
                    WarningUpperLimit = limits.WarningUpper
                };
                // 有判定语义（配置了限值、必填缺失、超限/预警）才固化解释，不参与判定的身份字段不写噪声。
                string? explanationJson = null;
                if (status != LimitStatus.None || limits.HasAny || outOfLimit)
                {
                    explanationJson = explanation.ToJson();
                    state.Explanations.Add(explanation);
                }
                if (outOfLimit)
                {
                    // 没读到数是采集失败/缺测；无效数值不能当成真实产品 NG；读到了有限值且越过规格才是质量不合格。
                    if (sample.Numeric is null)
                    {
                        state.ValidationError = true;
                        slot.NgReason ??= $"{tag.Name}缺测";
                    }
                    else if (!double.IsFinite(sample.Numeric.Value))
                    {
                        state.ValidationError = true;
                        slot.NgReason ??= $"{tag.Name}无效数据";
                    }
                    else
                    {
                        state.QualityRejected = true;
                        slot.NgReason ??= $"{tag.Name}超限";
                    }

                    slot.Judgements.Add(Judgement.Ng);
                }
                else if (limits.HasAny)
                {
                    slot.Judgements.Add(Judgement.Ok);
                }

                state.TagValues.Add(new TagValue
                {
                    TagId = tag.Id,
                    TagName = tag.Name,
                    UnitSnapshot = tag.Unit,
                    PurposeSnapshot = tag.Purpose,
                    PositionIndex = pos,
                    DataType = tag.DataType,
                    NumericValue = sample.Numeric,
                    TextValue = sample.Text,
                    RawValue = sample.RawNumeric,
                    Scale = tag.Scale,
                    Offset = tag.Offset,
                    ConvertedValue = sample.Numeric,
                    LimitSource = ResolveLimitSource(tag, recipe, frozenLimits, canJudgeLimits, limits),
                    MatchedRule = explanation.Rule,
                    RuleVersion = explanation.RuleVersion,
                    IsOutOfLimit = outOfLimit,
                    IsWarning = status == LimitStatus.Warning,
                    LowerLimit = limits.Lower,
                    UpperLimit = limits.Upper,
                    WarningLowerLimit = limits.WarningLower,
                    WarningUpperLimit = limits.WarningUpper,
                    ExplanationJson = explanationJson
                });
            }
        }

        return state;
    }

    /// <summary>
    /// 离散/状态码模式的单点位判定：产出 TagValue 快照（显示名、结论、颜色）、产品位初判与解释。
    /// 语义见 <see cref="DiscreteEvaluator"/>：只有 OK 放行；NG 计质量判废；待处理/异常/未知码按采集失败拦下。
    /// </summary>
    private static void EvaluateDiscreteTag(
        TagDefinition tag,
        DecodedTagSample sample,
        int pos,
        QualityEvaluationState state,
        QualityEvaluationState.PositionSlot slot)
    {
        var discrete = DiscreteEvaluator.Evaluate(tag, sample.Numeric, sample.Text);
        if (discrete.ValidationError)
        {
            state.ValidationError = true;
            slot.NgReason ??= $"{tag.Name}{(discrete.Verdict is StatusVerdict.Ng ? "不合格" : "状态异常")}";
        }

        if (discrete.QualityRejected)
        {
            state.QualityRejected = true;
            slot.NgReason ??= $"{tag.Name}不合格";
        }

        if (discrete.Judgement != Judgement.None)
        {
            slot.Judgements.Add(discrete.Judgement);
        }

        var explanation = new RuleExplanation
        {
            Rule = discrete.Rule,
            TagName = tag.Name,
            Actual = sample.Numeric,
            Result = discrete.Status switch
            {
                LimitStatus.InSpec => "Ok",
                LimitStatus.OutOfSpec => "Ng",
                _ => "None"
            },
            Message = discrete.Message
        };

        // 状态码映射的解释对诊断/状态用途也有价值（把码值翻译成人话），一律固化；
        // 仅记录模式没有判定语义，不写解释噪声。
        if (discrete.Rule != DiscreteEvaluator.RuleRecordOnly)
        {
            state.Explanations.Add(explanation);
        }

        state.TagValues.Add(new TagValue
        {
            TagId = tag.Id,
            TagName = tag.Name,
            UnitSnapshot = tag.Unit,
            PurposeSnapshot = tag.Purpose,
            PositionIndex = pos,
            DataType = tag.DataType,
            NumericValue = sample.Numeric,
            // 状态码映射命中时显示名顶替文本值，原始码值仍在 RawValue / NumericValue 里可查。
            TextValue = discrete.DisplayName ?? sample.Text,
            RawValue = sample.RawNumeric,
            Scale = tag.Scale,
            Offset = tag.Offset,
            ConvertedValue = sample.Numeric,
            LimitSource = LimitSources.NotApplicable,
            MatchedRule = explanation.Rule,
            RuleVersion = explanation.RuleVersion,
            IsOutOfLimit = discrete.Status == LimitStatus.OutOfSpec,
            IsWarning = false,
            VerdictSnapshot = discrete.Verdict is { } verdict ? StatusVerdictRules.TokenOf(verdict) : null,
            StatusColorSnapshot = discrete.Color,
            ExplanationJson = discrete.Rule == DiscreteEvaluator.RuleRecordOnly ? null : explanation.ToJson()
        });
    }

    private static string ResolveLimitSource(
        TagDefinition tag,
        Recipe? recipe,
        IReadOnlyDictionary<int, TagLimits>? frozenLimits,
        bool canJudgeLimits,
        TagLimits limits)
    {
        if (!canJudgeLimits)
        {
            return LimitSources.NotApplicable;
        }

        if (frozenLimits is not null && frozenLimits.ContainsKey(tag.Id))
        {
            return LimitSources.FrozenSnapshot;
        }

        if (recipe is { Enabled: true })
        {
            var overrides = RecipeLimitResolver.FindOverride(recipe, tag.Id);
            if (overrides is not null)
            {
                return LimitSources.RecipeOverride;
            }
        }

        return limits.HasAny ? LimitSources.TagDefault : LimitSources.None;
    }
}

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
                products.Add(new ProductRecord { PositionIndex = pos, Occupied = false, Judgement = Judgement.None });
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

/// <summary>把已经读到的字和文件值判成点位、产品位和曲线特征。不做 IO。</summary>
/// <remarks>
/// 保留原门面供既有调用方（试读外的单元测试等）使用；采集流水线改为分别经
/// <see cref="StationFieldDecoder"/>、<see cref="QualityEvaluator"/>、<see cref="CurveProcessor"/>
/// 三个显式阶段执行，便于按阶段治理超时/阻塞与定位失败。
/// </remarks>
public static class CollectEvaluator
{
    public static CollectAssessment Evaluate(
        Station station,
        PlcConnection connection,
        ReadPlan plan,
        ushort[][] buffers,
        FileSourceRead? source,
        ICurveBaselineCache baselines,
        Recipe? recipe,
        IReadOnlyDictionary<int, TagLimits>? frozenLimits = null,
        CurveBaselineSnapshot? frozenBaseline = null,
        bool baselineIsFrozen = false)
    {
        var decoded = StationFieldDecoder.Decode(station, connection, plan, buffers, source);
        var state = QualityEvaluator.Evaluate(station, decoded, recipe, frozenLimits);
        var baseline = ResolveBaseline(baselines, frozenBaseline, frozenLimits, baselineIsFrozen);
        return CurveProcessor.Process(station, connection, decoded, recipe, baseline, state);
    }

    /// <summary>与改造前 Evaluate 开头一致的基线选择口径：非冻结且限值未冻结时才采用当前基线缓存。</summary>
    internal static CurveBaselineSnapshot? ResolveBaseline(
        ICurveBaselineCache baselines,
        CurveBaselineSnapshot? frozenBaseline,
        IReadOnlyDictionary<int, TagLimits>? frozenLimits,
        bool baselineIsFrozen)
    {
        var baselineSnapshot = frozenBaseline;
        if (!baselineIsFrozen && baselineSnapshot is null && frozenLimits is null)
        {
            var current = baselines.Current;
            if (current?.IsFresh(DateTime.Now) == true)
            {
                baselineSnapshot = current;
            }
        }

        return baselineSnapshot;
    }
}
