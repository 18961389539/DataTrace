using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

internal sealed class BacktestRecordEvaluation
{
    public required CollectRecord Record { get; init; }
    public required AppConfigurationSnapshot OriginalSnapshot { get; init; }
    public required BacktestSideEvaluation Original { get; init; }
    public required BacktestSideEvaluation Candidate { get; init; }
    public bool UsedCapturedRevision { get; init; }
    public long? OriginalRevisionId { get; init; }

    public bool IsUnbacktestable => Original.Reasons.Count > 0 || Candidate.Reasons.Count > 0;

    public ConfigurationBacktestOutcome Outcome
    {
        get
        {
            if (IsUnbacktestable)
            {
                return ConfigurationBacktestOutcome.Unbacktestable;
            }

            var oldNg = Original.Ng;
            var newNg = Candidate.Ng;
            if (!oldNg && newNg)
            {
                return ConfigurationBacktestOutcome.OkToNg;
            }

            if (oldNg && !newNg)
            {
                return ConfigurationBacktestOutcome.NgToOk;
            }

            return oldNg ? ConfigurationBacktestOutcome.UnchangedNg : ConfigurationBacktestOutcome.UnchangedOk;
        }
    }
}

/// <summary>单个历史记录在原始配置/候选配置两侧的纯计算复算器。</summary>
internal static class ConfigurationBacktestRecordEvaluator
{
    public static BacktestRecordEvaluation Evaluate(
        CollectRecord record,
        AppConfigurationSnapshot originalSnapshot,
        AppConfigurationSnapshot candidateSnapshot,
        bool usedCapturedRevision)
    {
        var originalStation = FindStation(originalSnapshot, record);
        var candidateStation = FindStation(candidateSnapshot, record);
        var originalRecipe = ResolveRecipe(originalSnapshot, record.RecipeCode, useActiveWhenEmpty: false);
        var candidateRecipe = ResolveRecipe(candidateSnapshot, record.RecipeCode, useActiveWhenEmpty: true);

        var originalSide = new BacktestSideEvaluation
        {
            Label = "原配置",
            Snapshot = originalSnapshot,
            Station = originalStation,
            Recipe = originalRecipe,
            IsOriginal = true
        };
        var candidateSide = new BacktestSideEvaluation
        {
            Label = "新配置",
            Snapshot = candidateSnapshot,
            Station = candidateStation,
            Recipe = candidateRecipe,
            IsOriginal = false
        };

        if (originalStation is null)
        {
            originalSide.AddUnbacktestable(
                ConfigurationBacktestUnbacktestableReason.MissingStationConfig,
                $"原始配置中未找到工站 {record.StationCode}（#{record.StationId}）");
        }
        else
        {
            EvaluateSide(originalSide, record, originalStation, candidateStation);
        }

        if (candidateStation is null || !candidateStation.Enabled)
        {
            candidateSide.AddUnbacktestable(
                ConfigurationBacktestUnbacktestableReason.MissingStationConfig,
                candidateStation is null
                    ? $"新配置中未找到工站 {record.StationCode}（#{record.StationId}）"
                    : $"新配置中工站 {candidateStation.Code} 已停用");
        }
        else
        {
            EvaluateSide(candidateSide, record, candidateStation, originalStation);
        }

        return new BacktestRecordEvaluation
        {
            Record = record,
            OriginalSnapshot = originalSnapshot,
            Original = originalSide,
            Candidate = candidateSide,
            UsedCapturedRevision = usedCapturedRevision,
            OriginalRevisionId = record.ConfigurationRevisionId
        };
    }

    public static Station? FindStation(AppConfigurationSnapshot snapshot, CollectRecord record)
    {
        var stations = (snapshot.Stations ?? []).Where(s => s is not null).ToList();
        var byId = stations.FirstOrDefault(s => s.Id == record.StationId);
        if (byId is not null)
        {
            return byId;
        }

        return stations.FirstOrDefault(s =>
            string.Equals((s.Code ?? "").Trim(), (record.StationCode ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static void EvaluateSide(
        BacktestSideEvaluation side,
        CollectRecord record,
        Station station,
        Station? otherStation)
    {
        var storedById = new Dictionary<int, TagValue>();
        var storedByName = new Dictionary<string, TagValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var stored in (record.TagValues ?? []).Where(t => t is not null))
        {
            storedById[stored.TagId] = stored;
            var name = (stored.TagName ?? "").Trim();
            if (name.Length > 0)
            {
                storedByName[name] = stored;
            }
        }

        var tags = (station.Tags ?? []).Where(t => t is not null).ToList();
        var enabledTags = tags.Where(t => t.Enabled).ToList();
        var tagsByName = new Dictionary<string, TagDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
        {
            var name = (tag.Name ?? "").Trim();
            if (name.Length > 0)
            {
                tagsByName.TryAdd(name, tag);
            }
        }

        var otherTagsById = (otherStation?.Tags ?? [])
            .Where(t => t is not null)
            .GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var otherTagsByName = new Dictionary<string, TagDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in otherStation?.Tags ?? [])
        {
            if (tag is null)
            {
                continue;
            }

            var name = (tag.Name ?? "").Trim();
            if (name.Length > 0)
            {
                otherTagsByName.TryAdd(name, tag);
            }
        }

        TagDefinition? FindOtherTag(TagDefinition tag)
        {
            if (otherTagsById.TryGetValue(tag.Id, out var byId))
            {
                return byId;
            }

            var name = (tag.Name ?? "").Trim();
            return name.Length > 0 && otherTagsByName.TryGetValue(name, out var byName) ? byName : null;
        }

        TagValue? FindStored(TagDefinition tag)
        {
            if (storedById.TryGetValue(tag.Id, out var byId))
            {
                return byId;
            }

            var name = (tag.Name ?? "").Trim();
            return name.Length > 0 && storedByName.TryGetValue(name, out var byName) ? byName : null;
        }

        // 1) 非计算点位：逐点按该侧配置重算工程值（只读历史数据）。
        var values = new Dictionary<int, BacktestResolvedValue>();
        foreach (var tag in enabledTags.Where(t => t.Source != TagDataSource.Computed))
        {
            var stored = FindStored(tag);
            if (stored is null)
            {
                values[tag.Id] = BacktestResolvedValue.NoRow;
                continue;
            }

            otherTagsById.TryGetValue(tag.Id, out var otherTag);
            values[tag.Id] = ConfigurationBacktestValueResolver.ResolveNonComputed(
                tag, otherTag, stored, side.IsOriginal);
        }

        // 2) 计算点位：按依赖拓扑顺序用历史依赖值重算表达式。
        var computedValues = EvaluateComputedTags(record, tags, enabledTags, values, FindStored);

        // 3) 条件采集表达式变量表：与采集管线一致，基于全部启用点位（无效/缺测为 null）。
        var conditionVariables = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in enabledTags)
        {
            if (!IsPositionOccupied(record, tag.PositionIndex))
            {
                continue;
            }

            var name = (tag.Name ?? "").Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (tag.Source == TagDataSource.Computed)
            {
                if (computedValues.TryGetValue(tag.Id, out var computed))
                {
                    conditionVariables[name] = computed.State == BacktestValueState.Normal ? computed.Numeric : null;
                }
            }
            else if (values.TryGetValue(tag.Id, out var value) && value.HasStoredRow)
            {
                conditionVariables[name] = value.State == BacktestValueState.Normal ? value.Numeric : null;
            }
        }

        var allNames = tags.Select(t => (t.Name ?? "").Trim()).Where(n => n.Length > 0).ToList();
        var allResolutions = new Dictionary<int, BacktestResolvedValue>(values);
        foreach (var pair in computedValues)
        {
            allResolutions[pair.Key] = pair.Value;
        }

        // 4) 逐点判定（条件表达式 -> 无效值校验 -> 限值/离散判定）。
        foreach (var tag in enabledTags
                     .OrderBy(t => t.PositionIndex)
                     .ThenBy(t => t.Id)
                     .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!IsPositionOccupied(record, tag.PositionIndex))
            {
                continue;
            }

            var stored = tag.Source == TagDataSource.Computed ? null : FindStored(tag);
            if (tag.Source == TagDataSource.Computed)
            {
                computedValues.TryGetValue(tag.Id, out var computed);
                if (side.IsOriginal && FindStored(tag) is null)
                {
                    // 原配置侧若缺少该计算点位的历史落库行，说明采集当时未参与该点位判定，保持原判定口径。
                    continue;
                }
            }
            else if (side.IsOriginal && stored is null)
            {
                // 原配置侧历史记录没有该点位行：不是该点位导致的历史判定，跳过而不误报无法回测。
                continue;
            }

            // 条件采集表达式（先检查依赖数据是否可回算）。
            if (!string.IsNullOrWhiteSpace(tag.ConditionExpression))
            {
                var conditionOutcome = EvaluateCondition(
                    tag, tag.ConditionExpression, allNames, tagsByName, allResolutions,
                    record, FindStored, conditionVariables);
                if (conditionOutcome.Kind == ConditionEvaluationKind.Unbacktestable)
                {
                    side.AddUnbacktestable(
                        conditionOutcome.Reason ?? ConfigurationBacktestUnbacktestableReason.MissingDependency,
                        conditionOutcome.Detail ?? $"点位 {tag.Name} 条件表达式依赖点位缺失");
                    side.TagOutcomes[tag.Id] = UnbacktestableOutcome(tag, conditionOutcome.Detail);
                    continue;
                }

                if (conditionOutcome.Kind == ConditionEvaluationKind.Error)
                {
                    side.Ng = true;
                    side.TagOutcomes[tag.Id] = new BacktestTagOutcome
                    {
                        TagId = tag.Id,
                        TagName = tag.Name,
                        Unit = tag.Unit,
                        Verdict = ConfigurationBacktestVerdictTokens.Invalid,
                        Rule = "ConditionError",
                        Detail = conditionOutcome.Detail
                    };
                    continue;
                }

                if (conditionOutcome.Kind == ConditionEvaluationKind.NotSatisfied)
                {
                    continue;
                }
            }

            BacktestResolvedValue? resolved = tag.Source == TagDataSource.Computed
                ? computedValues.GetValueOrDefault(tag.Id)
                : values.GetValueOrDefault(tag.Id);

            if (tag.Source != TagDataSource.Computed && (resolved is null || !resolved.HasStoredRow))
            {
                if (side.IsOriginal)
                {
                    continue;
                }

                // 原配置中同样启用且条件一致的点位若历史记录本来就没有落库行，说明它不是本次配置变更
                // 引入的新增数据缺口，按与原配置一致的口径跳过；只有新增/重新启用的点位才标记无法回测。
                var existingTag = FindOtherTag(tag);
                var existedWithSameCondition = existingTag is { Enabled: true }
                                               && string.Equals(
                                                   (existingTag.ConditionExpression ?? "").Trim(),
                                                   (tag.ConditionExpression ?? "").Trim(),
                                                   StringComparison.Ordinal);
                if (existedWithSameCondition)
                {
                    continue;
                }

                var detail = $"点位 {tag.Name} 缺少历史采集数据，无法按新配置回测";
                side.AddUnbacktestable(
                    ConfigurationBacktestUnbacktestableReason.MissingHistoricalTagData, detail);
                side.TagOutcomes[tag.Id] = UnbacktestableOutcome(tag, detail);
                continue;
            }

            resolved ??= BacktestResolvedValue.NoRow;
            if (resolved.State == BacktestValueState.Unbacktestable)
            {
                var detail = resolved.UnbacktestableDetail ?? $"点位 {tag.Name} 无法按新配置重算";
                side.AddUnbacktestable(
                    resolved.UnbacktestableReason ?? ConfigurationBacktestUnbacktestableReason.MissingRawValue, detail);
                side.TagOutcomes[tag.Id] = UnbacktestableOutcome(tag, detail);
                continue;
            }

            if (resolved.State == BacktestValueState.Invalid)
            {
                side.Ng = true;
                side.TagOutcomes[tag.Id] = new BacktestTagOutcome
                {
                    TagId = tag.Id,
                    TagName = tag.Name,
                    Unit = tag.Unit,
                    ValueText = ConfigurationBacktestValueResolver.FormatValue(tag, resolved),
                    Verdict = ConfigurationBacktestVerdictTokens.Invalid,
                    Rule = resolved.Rule ?? "InvalidValue",
                    Detail = resolved.Reason
                };
                continue;
            }

            var outcome = tag.EvaluationMode == TagEvaluationMode.NumericRange
                ? EvaluateNumericRangeTag(side, tag, resolved, stored)
                : EvaluateDiscreteTag(side, tag, resolved, stored, otherTagsById.TryGetValue(tag.Id, out var discreteOtherTag) ? discreteOtherTag : null);
            side.TagOutcomes[tag.Id] = outcome;
            if (outcome.Verdict == ConfigurationBacktestVerdictTokens.Ng)
            {
                side.Ng = true;
            }
        }

        // 5) 曲线判据复算（历史特征行 + 该侧曲线判据）。
        ConfigurationBacktestCurveEvaluator.Evaluate(side, record);
    }

    private static Dictionary<int, BacktestResolvedValue> EvaluateComputedTags(
        CollectRecord record,
        IReadOnlyList<TagDefinition> allTags,
        IReadOnlyList<TagDefinition> enabledTags,
        IReadOnlyDictionary<int, BacktestResolvedValue> baseValues,
        Func<TagDefinition, TagValue?> findStored)
    {
        var results = new Dictionary<int, BacktestResolvedValue>();
        var computedTags = allTags.Where(t => t.Source == TagDataSource.Computed).ToList();
        if (computedTags.Count == 0)
        {
            return results;
        }

        var plan = CalculatedTagGraph.Build(allTags);
        var hasCycle = plan.Issues.Any(i => i.Message.StartsWith("检测到循环依赖", StringComparison.Ordinal));
        var working = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in enabledTags.Where(t => t.Source != TagDataSource.Computed))
        {
            var name = (tag.Name ?? "").Trim();
            if (name.Length == 0 || !baseValues.TryGetValue(tag.Id, out var value) || !value.HasStoredRow)
            {
                continue;
            }

            working[name] = value.State == BacktestValueState.Normal ? value.Numeric : null;
        }

        var tagsByName = new Dictionary<string, TagDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in allTags)
        {
            var name = (tag.Name ?? "").Trim();
            if (name.Length > 0)
            {
                tagsByName.TryAdd(name, tag);
            }
        }

        var names = allTags.Select(t => (t.Name ?? "").Trim()).Where(n => n.Length > 0).ToList();
        var ordered = hasCycle ? computedTags : plan.OrderedComputedTags;
        foreach (var tag in ordered)
        {
            if (tag.Source != TagDataSource.Computed)
            {
                continue;
            }

            if (!tag.Enabled)
            {
                continue;
            }

            var name = (tag.Name ?? "").Trim();
            if (hasCycle)
            {
                results[tag.Id] = new BacktestResolvedValue
                {
                    HasStoredRow = true,
                    State = BacktestValueState.Invalid,
                    Reason = "检测到循环依赖，无法求值",
                    Rule = "CalculationError"
                };
                working[name] = null;
                continue;
            }

            var dependencyIssue = FindComputedDependencyIssue(
                tag, names, tagsByName, baseValues, results, findStored, record);
            if (dependencyIssue is not null)
            {
                results[tag.Id] = dependencyIssue;
                working[name] = null;
                continue;
            }

            if (!CalculatedTagGraph.TryEvaluate(tag, working, out var evaluation) || !evaluation.Ok || evaluation.Value is null)
            {
                results[tag.Id] = new BacktestResolvedValue
                {
                    HasStoredRow = true,
                    State = BacktestValueState.Invalid,
                    Reason = evaluation.Error ?? "表达式求值失败",
                    Rule = "CalculationError"
                };
                working[name] = null;
                continue;
            }

            var transformed = ConfigurationBacktestValueResolver.TransformComputed(tag, evaluation.Value.Value);
            results[tag.Id] = transformed;
            working[name] = transformed.State == BacktestValueState.Normal ? transformed.Numeric : null;
        }

        // 有环或配置问题导致个别计算点位未进入顺序表的，统一给出求值失败。
        foreach (var tag in computedTags.Where(t => t.Enabled && !results.ContainsKey(t.Id)))
        {
            var name = (tag.Name ?? "").Trim();
            var issue = plan.Issues.FirstOrDefault(i => i.TagId == tag.Id);
            results[tag.Id] = new BacktestResolvedValue
            {
                HasStoredRow = true,
                State = BacktestValueState.Invalid,
                Reason = issue?.Message ?? "计算点位无法求值",
                Rule = "CalculationError"
            };
            if (name.Length > 0)
            {
                working[name] = null;
            }
        }

        return results;
    }

    private static BacktestResolvedValue? FindComputedDependencyIssue(
        TagDefinition tag,
        IReadOnlyList<string> names,
        IReadOnlyDictionary<string, TagDefinition> tagsByName,
        IReadOnlyDictionary<int, BacktestResolvedValue> baseValues,
        IReadOnlyDictionary<int, BacktestResolvedValue> computedResults,
        Func<TagDefinition, TagValue?> findStored,
        CollectRecord record)
    {
        var validationError = TagExpressionEngine.Validate(tag.Expression, names, out var references);
        if (validationError is not null)
        {
            return new BacktestResolvedValue
            {
                HasStoredRow = true,
                State = BacktestValueState.Invalid,
                Reason = validationError,
                Rule = "CalculationError"
            };
        }

        var missing = new List<string>();
        ConfigurationBacktestUnbacktestableReason reason = ConfigurationBacktestUnbacktestableReason.MissingDependency;
        string? unbacktestableDetail = null;
        foreach (var reference in references)
        {
            if (!tagsByName.TryGetValue(reference, out var dependency))
            {
                continue;
            }

            if (dependency.Source == TagDataSource.Computed)
            {
                if (dependency.Enabled && computedResults.TryGetValue(dependency.Id, out var dependencyValue)
                    && dependencyValue.State == BacktestValueState.Unbacktestable)
                {
                    missing.Add(dependency.Name);
                    if (dependencyValue.UnbacktestableReason is { } propagated)
                    {
                        reason = propagated;
                    }

                    unbacktestableDetail ??= dependencyValue.UnbacktestableDetail;
                }

                continue;
            }

            if (!dependency.Enabled || !IsPositionOccupied(record, dependency.PositionIndex))
            {
                continue;
            }

            if (findStored(dependency) is null)
            {
                missing.Add(dependency.Name);
                continue;
            }

            if (baseValues.TryGetValue(dependency.Id, out var value) && value.State == BacktestValueState.Unbacktestable)
            {
                missing.Add(dependency.Name);
                if (value.UnbacktestableReason is { } propagated)
                {
                    reason = propagated;
                }

                unbacktestableDetail ??= value.UnbacktestableDetail;
            }
        }

        if (missing.Count == 0)
        {
            return null;
        }

        var namesText = string.Join("、", missing.Distinct(StringComparer.OrdinalIgnoreCase));
        return new BacktestResolvedValue
        {
            HasStoredRow = true,
            State = BacktestValueState.Unbacktestable,
            UnbacktestableReason = reason,
            UnbacktestableDetail = unbacktestableDetail is not null
                ? $"点位 {tag.Name} 计算依赖缺失：{unbacktestableDetail}"
                : $"点位 {tag.Name} 计算依赖点位缺失：{namesText}",
            Reason = $"计算依赖点位缺失：{namesText}"
        };
    }

    private enum ConditionEvaluationKind
    {
        Satisfied,
        NotSatisfied,
        Error,
        Unbacktestable
    }

    private readonly record struct ConditionEvaluation(
        ConditionEvaluationKind Kind,
        ConfigurationBacktestUnbacktestableReason? Reason = null,
        string? Detail = null);

    private static ConditionEvaluation EvaluateCondition(
        TagDefinition tag,
        string condition,
        IReadOnlyList<string> allNames,
        IReadOnlyDictionary<string, TagDefinition> tagsByName,
        IReadOnlyDictionary<int, BacktestResolvedValue> allResolutions,
        CollectRecord record,
        Func<TagDefinition, TagValue?> findStored,
        IReadOnlyDictionary<string, double?> conditionVariables)
    {
        var validationError = TagExpressionEngine.Validate(condition, allNames, out var references);
        if (validationError is null)
        {
            foreach (var reference in references)
            {
                if (!tagsByName.TryGetValue(reference, out var dependency))
                {
                    continue;
                }

                if (dependency.Source == TagDataSource.Computed)
                {
                    if (dependency.Enabled && allResolutions.TryGetValue(dependency.Id, out var computed)
                        && computed.State == BacktestValueState.Unbacktestable)
                    {
                        return new ConditionEvaluation(
                            ConditionEvaluationKind.Unbacktestable,
                            computed.UnbacktestableReason ?? ConfigurationBacktestUnbacktestableReason.MissingDependency,
                            computed.UnbacktestableDetail ?? $"点位 {tag.Name} 条件表达式依赖点位 {dependency.Name} 无法回算");
                    }

                    continue;
                }

                if (!dependency.Enabled || !IsPositionOccupied(record, dependency.PositionIndex))
                {
                    continue;
                }

                if (findStored(dependency) is null)
                {
                    return new ConditionEvaluation(
                        ConditionEvaluationKind.Unbacktestable,
                        ConfigurationBacktestUnbacktestableReason.MissingDependency,
                        $"点位 {tag.Name} 条件表达式依赖点位缺失：{dependency.Name}");
                }

                if (allResolutions.TryGetValue(dependency.Id, out var dependencyValue)
                    && dependencyValue.State == BacktestValueState.Unbacktestable)
                {
                    return new ConditionEvaluation(
                        ConditionEvaluationKind.Unbacktestable,
                        dependencyValue.UnbacktestableReason ?? ConfigurationBacktestUnbacktestableReason.MissingRawValue,
                        dependencyValue.UnbacktestableDetail ?? $"点位 {tag.Name} 条件表达式依赖点位 {dependency.Name} 无法回算");
                }
            }
        }

        if (!TagExpressionEngine.TryEvaluateCondition(condition, conditionVariables, out var satisfied, out var error))
        {
            return new ConditionEvaluation(ConditionEvaluationKind.Error, Detail: error ?? "条件表达式求值失败");
        }

        return new ConditionEvaluation(satisfied ? ConditionEvaluationKind.Satisfied : ConditionEvaluationKind.NotSatisfied);
    }

    private static BacktestTagOutcome EvaluateNumericRangeTag(
        BacktestSideEvaluation side,
        TagDefinition tag,
        BacktestResolvedValue resolved,
        TagValue? stored)
    {
        var valueText = ConfigurationBacktestValueResolver.FormatValue(tag, resolved);
        var canJudge = tag.Purpose.CanJudgeAgainstLimits() && tag.DataType != PlcDataType.String;
        if (!canJudge)
        {
            return new BacktestTagOutcome
            {
                TagId = tag.Id,
                TagName = tag.Name,
                Unit = tag.Unit,
                ValueText = valueText,
                Verdict = ConfigurationBacktestVerdictTokens.NotJudged,
                Rule = "NotApplicable",
                Detail = "该点位不参与限值判定"
            };
        }

        var limits = ResolveSideLimits(tag, side.Recipe, stored, side.IsOriginal);
        var evaluation = LimitEvaluator.Explain(limits, resolved.Numeric, tag.IsRequired);
        var token = evaluation.Status switch
        {
            LimitStatus.OutOfSpec => ConfigurationBacktestVerdictTokens.Ng,
            LimitStatus.Warning => ConfigurationBacktestVerdictTokens.Warning,
            LimitStatus.InSpec => ConfigurationBacktestVerdictTokens.Ok,
            _ => ConfigurationBacktestVerdictTokens.NotJudged
        };
        return new BacktestTagOutcome
        {
            TagId = tag.Id,
            TagName = tag.Name,
            Unit = tag.Unit,
            ValueText = valueText,
            Verdict = token,
            Rule = evaluation.Explanation.Rule,
            Detail = evaluation.Explanation.Message,
            LimitsText = ConfigurationBacktestValueResolver.FormatLimits(limits)
        };
    }

    private static BacktestTagOutcome EvaluateDiscreteTag(
        BacktestSideEvaluation side,
        TagDefinition tag,
        BacktestResolvedValue resolved,
        TagValue? stored,
        TagDefinition? otherTag)
    {
        double? numericInput = null;
        string? textInput = null;
        string valueText;
        if (tag.DataType == PlcDataType.String)
        {
            var recovered = stored is null ? null : ConfigurationBacktestValueResolver.TryRecoverStringCodeKey(stored);
            var codeText = recovered ?? resolved.Text ?? stored?.TextValue;
            var oldStatusMapApplied = stored is not null
                                     && (string.Equals(stored.MatchedRule, DiscreteEvaluator.RuleStatusCodeMap, StringComparison.OrdinalIgnoreCase)
                                         || !string.IsNullOrEmpty(stored.VerdictSnapshot));
            if (recovered is null
                && oldStatusMapApplied
                && otherTag is not null
                && !string.Equals((tag.StatusCodeMapJson ?? "").Trim(), (otherTag.StatusCodeMapJson ?? "").Trim(), StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(stored?.TextValue))
            {
                // 字符串状态码映射改写后，历史 TextValue 可能已是显示名而非原始码，无法可靠还原。
                return UnbacktestableOutcome(tag, $"点位 {tag.Name} 缺少历史原始状态码，无法按新的状态码映射重判");
            }

            textInput = codeText;
            valueText = string.IsNullOrWhiteSpace(codeText) ? "—" : codeText!;
        }
        else
        {
            numericInput = resolved.Numeric;
            valueText = ConfigurationBacktestValueResolver.FormatValue(tag, resolved);
        }

        var discrete = DiscreteEvaluator.Evaluate(tag, numericInput, textInput);
        var token = discrete.Status switch
        {
            LimitStatus.OutOfSpec => ConfigurationBacktestVerdictTokens.Ng,
            LimitStatus.InSpec => ConfigurationBacktestVerdictTokens.Ok,
            _ => ConfigurationBacktestVerdictTokens.NotJudged
        };
        return new BacktestTagOutcome
        {
            TagId = tag.Id,
            TagName = tag.Name,
            Unit = tag.Unit,
            ValueText = valueText,
            Verdict = token,
            Rule = discrete.Rule,
            Detail = discrete.Message,
            LimitsText = null
        };
    }

    private static TagLimits ResolveSideLimits(TagDefinition tag, Recipe? recipe, TagValue? stored, bool isOriginal)
    {
        if (isOriginal && stored is not null && HasCapturedLimits(stored))
        {
            var captured = new TagLimits(
                stored.LowerLimit,
                stored.UpperLimit,
                stored.WarningLowerLimit,
                stored.WarningUpperLimit,
                null).ForPurpose(tag.Purpose);
            return captured;
        }

        return RecipeLimitResolver.Resolve(tag, recipe);
    }

    private static bool HasCapturedLimits(TagValue stored)
    {
        if (string.Equals(stored.LimitSource, LimitSources.FrozenSnapshot, StringComparison.Ordinal))
        {
            return true;
        }

        if (stored.LimitSource is not null && !string.Equals(stored.LimitSource, LimitSources.HistoricalUnrecorded, StringComparison.Ordinal))
        {
            return false;
        }

        return stored.LowerLimit is not null
               || stored.UpperLimit is not null
               || stored.WarningLowerLimit is not null
               || stored.WarningUpperLimit is not null
               || stored.IsOutOfLimit;
    }

    private static BacktestTagOutcome UnbacktestableOutcome(TagDefinition tag, string? detail)
        => new()
        {
            TagId = tag.Id,
            TagName = tag.Name,
            Unit = tag.Unit,
            ValueText = "—",
            Verdict = ConfigurationBacktestVerdictTokens.Unbacktestable,
            Detail = detail,
            Unbacktestable = true
        };

    private static bool IsPositionOccupied(CollectRecord record, int position)
        => ConfigurationBacktestCurveEvaluator.IsPositionOccupied(record, position);

    private static Recipe? ResolveRecipe(AppConfigurationSnapshot snapshot, string? recipeCode, bool useActiveWhenEmpty)
    {
        var recipes = (snapshot.Recipes ?? []).Where(r => r is not null).ToList();
        var code = (recipeCode ?? "").Trim();
        if (code.Length == 0)
        {
            if (!useActiveWhenEmpty)
            {
                return null;
            }

            var active = snapshot.ActiveRecipe
                         ?? recipes.FirstOrDefault(r => r.Id == snapshot.Settings?.ActiveRecipeId);
            return active is { Enabled: true } ? active : null;
        }

        var match = recipes.FirstOrDefault(r =>
            string.Equals((r.Code ?? "").Trim(), code, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        return recipes.FirstOrDefault(r => SplitPreviousCodes(r.PreviousCodes)
            .Contains(code, StringComparer.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SplitPreviousCodes(string? previousCodes)
    {
        if (string.IsNullOrWhiteSpace(previousCodes))
        {
            yield break;
        }

        foreach (var part in previousCodes.Split([',', '，', ';', '；', '|', '/', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
            {
                yield return part;
            }
        }
    }
}
