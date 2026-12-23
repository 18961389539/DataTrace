using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

public sealed record ConfigurationBacktestChangeSet(
    IReadOnlyList<ConfigurationBacktestChange> Changes,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 基于完整配置快照（含标定、表达式、状态码映射等拆分组件未覆盖的字段）比较回测关注的配置变化，
/// 并标出本回测引擎可完整复算的变更类别。
/// </summary>
public static class ConfigurationBacktestChangeDetector
{
    private const string KindAdded = "Added";
    private const string KindRemoved = "Removed";
    private const string KindModified = "Modified";

    private static readonly (string Field, string Label)[] TagLimitFields =
    [
        ("LowerLimit", "规格下限"),
        ("UpperLimit", "规格上限"),
        ("WarningLowerLimit", "预警下限"),
        ("WarningUpperLimit", "预警上限")
    ];

    private static readonly (string Field, string Label)[] RecipeLimitFields =
    [
        ("LowerLimit", "规格下限"),
        ("UpperLimit", "规格上限"),
        ("WarningLowerLimit", "预警下限"),
        ("WarningUpperLimit", "预警上限"),
        ("TargetValue", "目标值")
    ];

    public static ConfigurationBacktestChangeSet Detect(
        AppConfigurationSnapshot baseSnapshot,
        AppConfigurationSnapshot candidateSnapshot)
    {
        ArgumentNullException.ThrowIfNull(baseSnapshot);
        ArgumentNullException.ThrowIfNull(candidateSnapshot);
        var changes = new List<ConfigurationBacktestChange>();
        var warnings = new List<string>();

        CompareTags(baseSnapshot, candidateSnapshot, changes, warnings);
        CompareCurves(baseSnapshot, candidateSnapshot, changes, warnings);
        CompareRecipes(baseSnapshot, candidateSnapshot, changes);

        var deduped = changes
            .GroupBy(c => $"{c.Category}|{c.EntityType}|{c.EntityKey}|{c.Field}|{c.ChangeKind}")
            .Select(g => g.First())
            .OrderBy(c => CategoryOrder(c.Category))
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Field ?? "", StringComparer.Ordinal)
            .ToList();
        return new ConfigurationBacktestChangeSet(deduped, warnings.Distinct(StringComparer.Ordinal).ToList());
    }

    private static void CompareTags(
        AppConfigurationSnapshot before,
        AppConfigurationSnapshot after,
        List<ConfigurationBacktestChange> changes,
        List<string> warnings)
    {
        var beforeTags = FlattenTags(before);
        var afterTags = FlattenTags(after);
        foreach (var key in beforeTags.Keys.Union(afterTags.Keys, StringComparer.Ordinal))
        {
            beforeTags.TryGetValue(key, out var oldEntry);
            afterTags.TryGetValue(key, out var newEntry);
            var display = newEntry?.Display ?? oldEntry?.Display ?? key;
            var entityKey = key;

            if (oldEntry is null && newEntry is not null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "PointStructure", "点位结构", KindAdded, "TagDefinition", entityKey, display, null, null, null,
                    DescribeTag(newEntry.Tag), Supported: true));
                continue;
            }

            if (oldEntry is not null && newEntry is null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "PointStructure", "点位结构", KindRemoved, "TagDefinition", entityKey, display, null, null,
                    DescribeTag(oldEntry.Tag), null, Supported: true));
                continue;
            }

            if (oldEntry is null || newEntry is null)
            {
                continue;
            }

            var oldTag = oldEntry.Tag;
            var newTag = newEntry.Tag;
            foreach (var (field, label) in TagLimitFields)
            {
                var oldValue = GetTagNumber(oldTag, field);
                var newValue = GetTagNumber(newTag, field);
                if (oldValue != newValue)
                {
                    AddModified(changes, "Limits", "上下限", "TagDefinition", entityKey, display,
                        field, label, FormatNumber(oldValue), FormatNumber(newValue), Supported: true);
                }
            }

            if (oldTag.Scale != newTag.Scale)
            {
                AddModified(changes, "ScaleOffset", "倍率/偏移", "TagDefinition", entityKey, display,
                    "Scale", "倍率", FormatNumber(oldTag.Scale), FormatNumber(newTag.Scale), Supported: true);
            }

            if (oldTag.Offset != newTag.Offset)
            {
                AddModified(changes, "ScaleOffset", "倍率/偏移", "TagDefinition", entityKey, display,
                    "Offset", "偏移", FormatNumber(oldTag.Offset), FormatNumber(newTag.Offset), Supported: true);
            }

            if (!string.Equals(oldTag.CalibrationJson ?? "", newTag.CalibrationJson ?? "", StringComparison.Ordinal))
            {
                AddModified(changes, "Calibration", "标定曲线", "TagDefinition", entityKey, display,
                    "CalibrationJson", "多点标定配置",
                    string.IsNullOrWhiteSpace(oldTag.CalibrationJson) ? "（未设置）" : oldTag.CalibrationJson,
                    string.IsNullOrWhiteSpace(newTag.CalibrationJson) ? "（未设置）" : newTag.CalibrationJson,
                    Supported: true);
            }

            CompareEnum(changes, "StatusCodeMap", "状态码映射", "TagDefinition", entityKey, display,
                "EvaluationMode", "判定模式", oldTag.EvaluationMode, newTag.EvaluationMode);
            CompareString(changes, "StatusCodeMap", "状态码映射", "TagDefinition", entityKey, display,
                "MatchValue", "指定值", oldTag.MatchValue, newTag.MatchValue);
            CompareString(changes, "StatusCodeMap", "状态码映射", "TagDefinition", entityKey, display,
                "MatchSetJson", "允许/禁止值集合", oldTag.MatchSetJson, newTag.MatchSetJson);
            CompareString(changes, "StatusCodeMap", "状态码映射", "TagDefinition", entityKey, display,
                "StatusCodeMapJson", "状态码映射表", oldTag.StatusCodeMapJson, newTag.StatusCodeMapJson);

            CompareString(changes, "ComputedExpression", "计算表达式", "TagDefinition", entityKey, display,
                "Expression", "计算表达式", oldTag.Expression, newTag.Expression);
            CompareString(changes, "ComputedExpression", "计算表达式", "TagDefinition", entityKey, display,
                "ConditionExpression", "条件采集表达式", oldTag.ConditionExpression, newTag.ConditionExpression);

            CompareEnum(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                "Purpose", "点位用途", oldTag.Purpose, newTag.Purpose);
            CompareBool(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                "IsRequired", "必填", oldTag.IsRequired, newTag.IsRequired);
            CompareBool(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                "Enabled", "启用", oldTag.Enabled, newTag.Enabled);
            CompareNullableInt(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                "RawPrecision", "原始精度", oldTag.RawPrecision, newTag.RawPrecision);
            CompareNullableInt(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                "StoragePrecision", "存储精度", oldTag.StoragePrecision, newTag.StoragePrecision);
            CompareString(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                "InvalidValues", "无效值规则", oldTag.InvalidValues, newTag.InvalidValues);

            if (oldTag.DataType != newTag.DataType)
            {
                AddModified(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                    "DataType", "数据类型", oldTag.DataType.ToString(), newTag.DataType.ToString(), Supported: false);
                warnings.Add($"点位 {display} 的数据类型变更无法按历史原始值完整重算，相关记录可能标记为无法回测。");
            }

            if (oldTag.Source != newTag.Source)
            {
                AddModified(changes, "PointOther", "其他点位判定", "TagDefinition", entityKey, display,
                    "Source", "取值来源", oldTag.Source.ToString(), newTag.Source.ToString(), Supported: false);
                warnings.Add($"点位 {display} 的取值来源变更无法按历史原始值完整重算，相关记录可能标记为无法回测。");
            }
        }

        var beforeStations = (before.Stations ?? []).Where(s => s is not null).ToDictionary(s => s.Id);
        foreach (var station in (after.Stations ?? []).Where(s => s is not null))
        {
            if (!beforeStations.TryGetValue(station.Id, out var oldStation))
            {
                continue;
            }

            if (oldStation.Enabled != station.Enabled)
            {
                AddModified(changes, "PointStructure", "点位结构", "Station", $"station:{station.Id}",
                    $"{station.Code} {station.Name}".Trim(), "Enabled", "启用",
                    oldStation.Enabled ? "启用" : "停用", station.Enabled ? "启用" : "停用", Supported: true);
            }
        }
    }

    private static void CompareCurves(
        AppConfigurationSnapshot before,
        AppConfigurationSnapshot after,
        List<ConfigurationBacktestChange> changes,
        List<string> warnings)
    {
        var beforeCurves = FlattenCurves(before);
        var afterCurves = FlattenCurves(after);
        foreach (var key in beforeCurves.Keys.Union(afterCurves.Keys, StringComparer.Ordinal))
        {
            beforeCurves.TryGetValue(key, out var oldEntry);
            afterCurves.TryGetValue(key, out var newEntry);
            var display = newEntry?.Display ?? oldEntry?.Display ?? key;
            if (oldEntry is null && newEntry is not null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "CurveDefinition", "曲线结构", KindAdded, "CurveDefinition", key, display, null, null, null,
                    DescribeCurve(newEntry.Curve), Supported: true));
                continue;
            }

            if (oldEntry is not null && newEntry is null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "CurveDefinition", "曲线结构", KindRemoved, "CurveDefinition", key, display, null, null,
                    DescribeCurve(oldEntry.Curve), null, Supported: true));
                continue;
            }

            if (oldEntry is null || newEntry is null)
            {
                continue;
            }

            var oldCurve = oldEntry.Curve;
            var newCurve = newEntry.Curve;
            CompareBool(changes, "CurveDefinition", "曲线结构", "CurveDefinition", key, display,
                "Enabled", "启用", oldCurve.Enabled, newCurve.Enabled);
            if (oldCurve.PointCount != newCurve.PointCount)
            {
                AddModified(changes, "CurveDefinition", "曲线结构", "CurveDefinition", key, display,
                    "PointCount", "采样点数", oldCurve.PointCount.ToString(CultureInfo.InvariantCulture),
                    newCurve.PointCount.ToString(CultureInfo.InvariantCulture), Supported: false);
                warnings.Add($"曲线 {display} 的采样点数变更无法按历史特征重算，相关记录可能标记为无法回测。");
            }

            CompareCurveSeries(changes, warnings, display, key, oldCurve, newCurve);

            var oldCriteria = (oldCurve.Criteria ?? []).Where(c => c is not null).ToDictionary(c => c.Id);
            var newCriteria = (newCurve.Criteria ?? []).Where(c => c is not null).ToDictionary(c => c.Id);
            foreach (var criterionId in oldCriteria.Keys.Union(newCriteria.Keys))
            {
                oldCriteria.TryGetValue(criterionId, out var oldCriterion);
                newCriteria.TryGetValue(criterionId, out var newCriterion);
                var criterionKey = $"{key}:criterion:{criterionId}";
                var seriesName = newCriterion?.SeriesName ?? oldCriterion?.SeriesName ?? "";
                var criterionDisplay = $"{display} · {(string.IsNullOrWhiteSpace(seriesName) ? "主序列" : seriesName.Trim())}";
                if (oldCriterion is null && newCriterion is not null)
                {
                    changes.Add(new ConfigurationBacktestChange(
                        "CurveCriteria", "曲线判据", KindAdded, "CurveCriterion", criterionKey, criterionDisplay, null, null,
                        null, DescribeCriterion(newCriterion), Supported: true));
                    continue;
                }

                if (oldCriterion is not null && newCriterion is null)
                {
                    changes.Add(new ConfigurationBacktestChange(
                        "CurveCriteria", "曲线判据", KindRemoved, "CurveCriterion", criterionKey, criterionDisplay, null, null,
                        DescribeCriterion(oldCriterion), null, Supported: true));
                    continue;
                }

                if (oldCriterion is null || newCriterion is null)
                {
                    continue;
                }

                CompareString(changes, "CurveCriteria", "曲线判据", "CurveCriterion", criterionKey, criterionDisplay,
                    "SeriesName", "目标序列", oldCriterion.SeriesName, newCriterion.SeriesName);
                CompareBool(changes, "CurveCriteria", "曲线判据", "CurveCriterion", criterionKey, criterionDisplay,
                    "Enabled", "启用", oldCriterion.Enabled, newCriterion.Enabled);
                foreach (var (field, label) in CurveCriterionFields)
                {
                    var oldValue = GetCurveCriterionValue(oldCriterion, field);
                    var newValue = GetCurveCriterionValue(newCriterion, field);
                    if (oldValue != newValue)
                    {
                        AddModified(changes, "CurveCriteria", "曲线判据", "CurveCriterion", criterionKey, criterionDisplay,
                            field, label, FormatNumber(oldValue), FormatNumber(newValue), Supported: true);
                    }
                }
            }
        }
    }

    private static readonly (string Field, string Label)[] CurveCriterionFields =
    [
        ("PeakMin", "峰值下限"),
        ("PeakMax", "峰值上限"),
        ("MeanMin", "均值下限"),
        ("MeanMax", "均值上限"),
        ("AreaMin", "面积下限"),
        ("AreaMax", "面积上限"),
        ("RiseSlopeMin", "上升段斜率下限"),
        ("RiseSlopeMax", "上升段斜率上限"),
        ("HoldSlopeMin", "保压段斜率下限"),
        ("HoldSlopeMax", "保压段斜率上限"),
        ("FallRatioMax", "回落比例上限"),
        ("MaxStepMax", "单步跳变上限"),
        ("StdDevMax", "波动标准差上限"),
        ("OscillationMax", "振荡次数上限")
    ];

    private static void CompareCurveSeries(
        List<ConfigurationBacktestChange> changes,
        List<string> warnings,
        string display,
        string curveKey,
        CurveDefinition oldCurve,
        CurveDefinition newCurve)
    {
        var oldSeries = (oldCurve.Series ?? []).Where(s => s is not null).ToDictionary(s => s.Id);
        var newSeries = (newCurve.Series ?? []).Where(s => s is not null).ToDictionary(s => s.Id);
        foreach (var seriesId in oldSeries.Keys.Union(newSeries.Keys))
        {
            oldSeries.TryGetValue(seriesId, out var oldItem);
            newSeries.TryGetValue(seriesId, out var newItem);
            var seriesKey = $"{curveKey}:series:{seriesId}";
            var seriesName = newItem?.Name ?? oldItem?.Name ?? $"#{seriesId}";
            var seriesDisplay = $"{display} · 序列 {seriesName}";
            if (oldItem is null || newItem is null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "CurveDefinition", "曲线结构",
                    oldItem is null ? KindAdded : KindRemoved,
                    "CurveSeries", seriesKey, seriesDisplay, null, null,
                    oldItem is null ? null : $"缩放 {FormatNumber(oldItem.Scale)} / 偏移 {FormatNumber(oldItem.Offset)}",
                    newItem is null ? null : $"缩放 {FormatNumber(newItem.Scale)} / 偏移 {FormatNumber(newItem.Offset)}",
                    Supported: false));
                warnings.Add($"曲线 {display} 的序列 {seriesName} 结构变更无法按历史特征重算，相关记录可能标记为无法回测。");
                continue;
            }

            if (oldItem.Scale != newItem.Scale || oldItem.Offset != newItem.Offset)
            {
                AddModified(changes, "CurveDefinition", "曲线结构", "CurveSeries", seriesKey, seriesDisplay,
                    "ScaleOffset", "序列缩放/偏移",
                    $"缩放 {FormatNumber(oldItem.Scale)} / 偏移 {FormatNumber(oldItem.Offset)}",
                    $"缩放 {FormatNumber(newItem.Scale)} / 偏移 {FormatNumber(newItem.Offset)}",
                    Supported: false);
                warnings.Add($"曲线 {display} 序列 {seriesName} 的缩放/偏移变更无法按历史特征重算，相关记录可能标记为无法回测。");
            }

            if (oldItem.DataType != newItem.DataType)
            {
                AddModified(changes, "CurveDefinition", "曲线结构", "CurveSeries", seriesKey, seriesDisplay,
                    "DataType", "序列数据类型", oldItem.DataType.ToString(), newItem.DataType.ToString(),
                    Supported: false);
                warnings.Add($"曲线 {display} 序列 {seriesName} 的数据类型变更无法按历史特征重算，相关记录可能标记为无法回测。");
            }
        }
    }

    private static void CompareRecipes(
        AppConfigurationSnapshot before,
        AppConfigurationSnapshot after,
        List<ConfigurationBacktestChange> changes)
    {
        var oldActiveCode = before.ActiveRecipe?.Code ?? "";
        var newActiveCode = after.ActiveRecipe?.Code ?? "";
        if (!string.Equals(oldActiveCode, newActiveCode, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(new ConfigurationBacktestChange(
                "Recipe", "型号配方", KindModified, "Recipe", "active-recipe", "当前生效型号", "ActiveRecipe", "当前生效型号",
                string.IsNullOrWhiteSpace(oldActiveCode) ? "（未选择）" : oldActiveCode,
                string.IsNullOrWhiteSpace(newActiveCode) ? "（未选择）" : newActiveCode,
                Supported: true));
        }

        var beforeRecipes = (before.Recipes ?? []).Where(r => r is not null).ToDictionary(r => r.Id);
        var afterRecipes = (after.Recipes ?? []).Where(r => r is not null).ToDictionary(r => r.Id);
        foreach (var key in beforeRecipes.Keys.Union(afterRecipes.Keys))
        {
            beforeRecipes.TryGetValue(key, out var oldRecipe);
            afterRecipes.TryGetValue(key, out var newRecipe);
            var recipeKey = $"recipe:{key}";
            if (oldRecipe is null && newRecipe is not null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "Recipe", "型号配方", KindAdded, "Recipe", recipeKey, $"{newRecipe.Code} {newRecipe.Name}".Trim(),
                    null, null, null, newRecipe.Enabled ? "启用" : "停用", Supported: true));
                continue;
            }

            if (oldRecipe is not null && newRecipe is null)
            {
                changes.Add(new ConfigurationBacktestChange(
                    "Recipe", "型号配方", KindRemoved, "Recipe", recipeKey, $"{oldRecipe.Code} {oldRecipe.Name}".Trim(),
                    null, null, oldRecipe.Enabled ? "启用" : "停用", null, Supported: true));
                continue;
            }

            if (oldRecipe is null || newRecipe is null)
            {
                continue;
            }

            var display = $"{newRecipe.Code} {newRecipe.Name}".Trim();
            CompareString(changes, "Recipe", "型号配方", "Recipe", recipeKey, display, "Code", "型号编码", oldRecipe.Code, newRecipe.Code);
            CompareString(changes, "Recipe", "型号配方", "Recipe", recipeKey, display, "Name", "型号名称", oldRecipe.Name, newRecipe.Name);
            CompareBool(changes, "Recipe", "型号配方", "Recipe", recipeKey, display, "Enabled", "启用", oldRecipe.Enabled, newRecipe.Enabled);
            CompareString(changes, "Recipe", "型号配方", "Recipe", recipeKey, display, "PreviousCodes", "旧编码", oldRecipe.PreviousCodes, newRecipe.PreviousCodes);

            var oldLimits = (oldRecipe.Limits ?? []).Where(l => l is not null).GroupBy(l => l.TagId).ToDictionary(g => g.Key, g => g.First());
            var newLimits = (newRecipe.Limits ?? []).Where(l => l is not null).GroupBy(l => l.TagId).ToDictionary(g => g.Key, g => g.First());
            foreach (var tagId in oldLimits.Keys.Union(newLimits.Keys))
            {
                oldLimits.TryGetValue(tagId, out var oldLimit);
                newLimits.TryGetValue(tagId, out var newLimit);
                var tagDisplay = FindTagDisplay(before, after, tagId);
                var limitDisplay = $"型号 {newRecipe.Code} · {tagDisplay}";
                var limitKey = $"{recipeKey}:limit:{tagId}";
                if (oldLimit is null && newLimit is not null)
                {
                    changes.Add(new ConfigurationBacktestChange(
                        "Recipe", "型号配方", KindAdded, "RecipeLimit", limitKey, limitDisplay, null, null, null,
                        DescribeRecipeLimit(newLimit), Supported: true));
                    continue;
                }

                if (oldLimit is not null && newLimit is null)
                {
                    changes.Add(new ConfigurationBacktestChange(
                        "Recipe", "型号配方", KindRemoved, "RecipeLimit", limitKey, limitDisplay, null, null,
                        DescribeRecipeLimit(oldLimit), null, Supported: true));
                    continue;
                }

                if (oldLimit is null || newLimit is null)
                {
                    continue;
                }

                foreach (var (field, label) in RecipeLimitFields)
                {
                    var oldValue = GetRecipeLimitValue(oldLimit, field);
                    var newValue = GetRecipeLimitValue(newLimit, field);
                    if (oldValue != newValue)
                    {
                        AddModified(changes, "Recipe", "型号配方", "RecipeLimit", limitKey, limitDisplay,
                            field, label, FormatNumber(oldValue), FormatNumber(newValue), Supported: true);
                    }
                }
            }
        }
    }

    private static void AddModified(
        List<ConfigurationBacktestChange> changes,
        string category,
        string categoryLabel,
        string entityType,
        string entityKey,
        string displayName,
        string field,
        string fieldLabel,
        string? before,
        string? after,
        bool Supported)
        => changes.Add(new ConfigurationBacktestChange(
            category, categoryLabel, KindModified, entityType, entityKey, displayName, field, fieldLabel, before, after, Supported));

    private static void CompareString(
        List<ConfigurationBacktestChange> changes,
        string category,
        string categoryLabel,
        string entityType,
        string entityKey,
        string displayName,
        string field,
        string fieldLabel,
        string? before,
        string? after)
    {
        if (string.Equals(before ?? "", after ?? "", StringComparison.Ordinal))
        {
            return;
        }

        AddModified(changes, category, categoryLabel, entityType, entityKey, displayName, field, fieldLabel,
            string.IsNullOrWhiteSpace(before) ? "（未设置）" : before,
            string.IsNullOrWhiteSpace(after) ? "（未设置）" : after,
            Supported: true);
    }

    private static void CompareEnum<T>(
        List<ConfigurationBacktestChange> changes,
        string category,
        string categoryLabel,
        string entityType,
        string entityKey,
        string displayName,
        string field,
        string fieldLabel,
        T before,
        T after)
        where T : struct, Enum
    {
        if (EqualityComparer<T>.Default.Equals(before, after))
        {
            return;
        }

        AddModified(changes, category, categoryLabel, entityType, entityKey, displayName, field, fieldLabel,
            before.ToString(), after.ToString(), Supported: true);
    }

    private static void CompareBool(
        List<ConfigurationBacktestChange> changes,
        string category,
        string categoryLabel,
        string entityType,
        string entityKey,
        string displayName,
        string field,
        string fieldLabel,
        bool before,
        bool after)
    {
        if (before == after)
        {
            return;
        }

        AddModified(changes, category, categoryLabel, entityType, entityKey, displayName, field, fieldLabel,
            before ? "是" : "否", after ? "是" : "否", Supported: true);
    }

    private static void CompareNullableInt(
        List<ConfigurationBacktestChange> changes,
        string category,
        string categoryLabel,
        string entityType,
        string entityKey,
        string displayName,
        string field,
        string fieldLabel,
        int? before,
        int? after)
    {
        if (before == after)
        {
            return;
        }

        AddModified(changes, category, categoryLabel, entityType, entityKey, displayName, field, fieldLabel,
            before?.ToString(CultureInfo.InvariantCulture) ?? "（未设置）",
            after?.ToString(CultureInfo.InvariantCulture) ?? "（未设置）",
            Supported: true);
    }

    private static Dictionary<string, TagEntry> FlattenTags(AppConfigurationSnapshot snapshot)
    {
        var result = new Dictionary<string, TagEntry>(StringComparer.Ordinal);
        foreach (var station in (snapshot.Stations ?? []).Where(s => s is not null))
        {
            foreach (var tag in (station.Tags ?? []).Where(t => t is not null))
            {
                var key = tag.Id > 0 ? $"tag:{tag.Id}" : $"tag:{station.Code}/{tag.Name}".ToLowerInvariant();
                result[key] = new TagEntry(tag, $"{station.Code}/{tag.Name}");
            }
        }

        return result;
    }

    private static Dictionary<string, CurveEntry> FlattenCurves(AppConfigurationSnapshot snapshot)
    {
        var result = new Dictionary<string, CurveEntry>(StringComparer.Ordinal);
        foreach (var station in (snapshot.Stations ?? []).Where(s => s is not null))
        {
            foreach (var curve in (station.Curves ?? []).Where(c => c is not null))
            {
                var key = curve.Id > 0 ? $"curve:{curve.Id}" : $"curve:{station.Code}/{curve.Code}".ToLowerInvariant();
                result[key] = new CurveEntry(curve, $"{station.Code}/{curve.Code} {curve.Name}".Trim());
            }
        }

        return result;
    }

    private sealed record TagEntry(TagDefinition Tag, string Display);

    private sealed record CurveEntry(CurveDefinition Curve, string Display);

    private static string FindTagDisplay(AppConfigurationSnapshot before, AppConfigurationSnapshot after, int tagId)
    {
        foreach (var snapshot in new[] { after, before })
        {
            foreach (var station in snapshot.Stations ?? [])
            {
                var tag = (station.Tags ?? []).FirstOrDefault(t => t is not null && t.Id == tagId);
                if (tag is not null)
                {
                    return $"{station.Code}/{tag.Name}";
                }
            }
        }

        return $"#{tagId}";
    }

    private static string DescribeTag(TagDefinition tag)
    {
        var limits = new List<string>();
        if (tag.LowerLimit is { } lower) limits.Add($"下限 {FormatNumber(lower)}");
        if (tag.UpperLimit is { } upper) limits.Add($"上限 {FormatNumber(upper)}");
        var limitText = limits.Count > 0 ? $"限值 {string.Join("/", limits)}" : "无限值";
        return $"{tag.Name}（{limitText}，{(tag.Enabled ? "启用" : "停用")}）";
    }

    private static string DescribeCurve(CurveDefinition curve)
        => $"{curve.Code} {curve.Name}（{curve.PointCount} 点，{curve.Criteria.Count} 条判据，{(curve.Enabled ? "启用" : "停用")}）";

    private static string DescribeCriterion(CurveCriterion criterion)
    {
        var values = new List<string>();
        foreach (var (field, label) in CurveCriterionFields)
        {
            var value = GetCurveCriterionValue(criterion, field);
            if (value is not null)
            {
                values.Add($"{label} {FormatNumber(value)}");
            }
        }

        return values.Count == 0 ? "未设置阈值" : string.Join("，", values);
    }

    private static string DescribeRecipeLimit(RecipeLimit limit)
    {
        var values = new List<string>();
        foreach (var (field, label) in RecipeLimitFields)
        {
            var value = GetRecipeLimitValue(limit, field);
            if (value is not null)
            {
                values.Add($"{label} {FormatNumber(value)}");
            }
        }

        return values.Count == 0 ? "全部沿用默认限值" : string.Join("，", values);
    }

    private static double? GetTagNumber(TagDefinition tag, string field) => field switch
    {
        "LowerLimit" => tag.LowerLimit,
        "UpperLimit" => tag.UpperLimit,
        "WarningLowerLimit" => tag.WarningLowerLimit,
        "WarningUpperLimit" => tag.WarningUpperLimit,
        _ => null
    };

    private static double? GetRecipeLimitValue(RecipeLimit limit, string field) => field switch
    {
        "LowerLimit" => limit.LowerLimit,
        "UpperLimit" => limit.UpperLimit,
        "WarningLowerLimit" => limit.WarningLowerLimit,
        "WarningUpperLimit" => limit.WarningUpperLimit,
        "TargetValue" => limit.TargetValue,
        _ => null
    };

    private static double? GetCurveCriterionValue(CurveCriterion criterion, string field) => field switch
    {
        "PeakMin" => criterion.PeakMin,
        "PeakMax" => criterion.PeakMax,
        "MeanMin" => criterion.MeanMin,
        "MeanMax" => criterion.MeanMax,
        "AreaMin" => criterion.AreaMin,
        "AreaMax" => criterion.AreaMax,
        "RiseSlopeMin" => criterion.RiseSlopeMin,
        "RiseSlopeMax" => criterion.RiseSlopeMax,
        "HoldSlopeMin" => criterion.HoldSlopeMin,
        "HoldSlopeMax" => criterion.HoldSlopeMax,
        "FallRatioMax" => criterion.FallRatioMax,
        "MaxStepMax" => criterion.MaxStepMax,
        "StdDevMax" => criterion.StdDevMax,
        "OscillationMax" => criterion.OscillationMax,
        _ => null
    };

    private static string FormatNumber(double? value)
        => value is { } number ? number.ToString("0.######", CultureInfo.InvariantCulture) : "（未设置）";

    private static int CategoryOrder(string category) => category switch
    {
        "Limits" => 0,
        "ScaleOffset" => 1,
        "Calibration" => 2,
        "StatusCodeMap" => 3,
        "Recipe" => 4,
        "CurveCriteria" => 5,
        "ComputedExpression" => 6,
        "PointStructure" => 7,
        "PointOther" => 8,
        "CurveDefinition" => 9,
        _ => 10
    };
}
