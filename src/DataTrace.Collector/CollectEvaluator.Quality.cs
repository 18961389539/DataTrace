using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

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
        var conditionVariables = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in station.Tags.Where(t => t.Enabled))
        {
            if (decoded.Tags.TryGetValue(tag.Id, out var decodedSample))
            {
                conditionVariables[tag.Name.Trim()] = decodedSample.Invalid || decodedSample.DecodeError is not null
                    ? null
                    : decodedSample.Numeric;
            }
        }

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
                if (!decoded.Tags.TryGetValue(tag.Id, out var sample))
                {
                    continue;
                }

                // 条件采集：表达式不满足时不记录该点位，也不参与必填校验与质量判定。
                if (!string.IsNullOrWhiteSpace(tag.ConditionExpression))
                {
                    if (!TagExpressionEngine.TryEvaluateCondition(
                            tag.ConditionExpression, conditionVariables, out var satisfied, out var conditionError))
                    {
                        state.ValidationError = true;
                        slot.NgReason ??= $"{tag.Name}条件表达式错误";
                        AddInvalidTagValue(
                            tag, sample, pos, state, DataQuality.Invalid, "ConditionError",
                            conditionError ?? "条件表达式求值失败");
                        continue;
                    }

                    if (!satisfied)
                    {
                        continue;
                    }
                }

                // 命中无效值/传感器故障码或计算点位求值失败：标记数据无效并拦下本次采集，但不按产品超限判废。
                if (sample.DecodeError is not null || sample.Invalid)
                {
                    var reason = sample.QualityReason ?? sample.DecodeError ?? "无效数据";
                    var rule = sample.DecodeError is not null ? "CalculationError" : "InvalidValue";
                    state.ValidationError = true;
                    slot.NgReason ??= $"{tag.Name}数据无效";
                    AddInvalidTagValue(tag, sample, pos, state, DataQuality.Invalid, rule, reason);
                    continue;
                }

                var fromFile = sample.FromFile;
                if (tag.DataType == PlcDataType.String && tag.IsRequired && string.IsNullOrWhiteSpace(sample.Text))
                {
                    state.ValidationError = true;
                }

                if (tag.IsRequired
                    && tag.DataType != PlcDataType.String
                    && (fromFile ? sample.Numeric is null : !sample.HasWords)
                    && !PlaceholderAddress.IsPlaceholder(tag.Address))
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
                    ExplanationJson = explanationJson,
                    Quality = DataQuality.Normal
                });
            }
        }

        return state;
    }

    private static void AddInvalidTagValue(
        TagDefinition tag,
        DecodedTagSample sample,
        int pos,
        QualityEvaluationState state,
        DataQuality quality,
        string rule,
        string reason)
    {
        var explanation = new RuleExplanation
        {
            Rule = rule,
            TagName = tag.Name,
            Actual = sample.Numeric ?? sample.RawNumeric,
            Result = "Invalid",
            Message = reason
        };
        state.Explanations.Add(explanation);
        state.TagValues.Add(new TagValue
        {
            TagId = tag.Id,
            TagName = tag.Name,
            UnitSnapshot = tag.Unit,
            PurposeSnapshot = tag.Purpose,
            PositionIndex = pos,
            DataType = tag.DataType,
            NumericValue = null,
            TextValue = sample.Text,
            RawValue = sample.RawNumeric,
            Scale = tag.Scale,
            Offset = tag.Offset,
            ConvertedValue = null,
            LimitSource = LimitSources.NotApplicable,
            MatchedRule = rule,
            RuleVersion = explanation.RuleVersion,
            IsOutOfLimit = false,
            IsWarning = false,
            ExplanationJson = explanation.ToJson(),
            Quality = quality,
            QualityReason = reason
        });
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
        if (PlaceholderAddress.IsPlaceholder(tag.Address))
        {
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
                LimitSource = LimitSources.NotApplicable,
                MatchedRule = "Placeholder",
                Quality = DataQuality.Normal,
                QualityReason = PlaceholderAddress.Remark
            });
            return;
        }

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
