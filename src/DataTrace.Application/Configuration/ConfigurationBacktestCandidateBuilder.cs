using System.Globalization;
using System.Text.Json;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

/// <summary>回测页可快速调整的单个配置参数（不落库，只用于生成候选快照）。</summary>
public sealed record ConfigurationBacktestParameter(
    string Key,
    string DisplayName,
    string Category,
    string CurrentValue,
    bool IsTextInput,
    string? Hint = null);

/// <summary>
/// 从当前在线配置克隆候选快照并按参数键应用临时调整。
/// 支持上下限、倍率/偏移、多点标定、状态码映射、型号限值覆盖、曲线判据和计算点位表达式。
/// </summary>
public static class ConfigurationBacktestCandidateBuilder
{
    public const string CategoryLimit = "上下限";
    public const string CategoryConversion = "倍率/偏移";
    public const string CategoryCalibration = "标定曲线";
    public const string CategoryStatusCodeMap = "状态码映射";
    public const string CategoryExpression = "计算表达式";
    public const string CategoryRecipeLimit = "型号配方";
    public const string CategoryCurveCriterion = "曲线判据";

    private const string TagPrefix = "tag:";
    private const string RecipePrefix = "recipe:";
    private const string CurvePrefix = "curve:";

    private static readonly (string Field, string Label)[] LimitFields =
    [
        ("LowerLimit", "规格下限"),
        ("UpperLimit", "规格上限"),
        ("WarningLowerLimit", "预警下限"),
        ("WarningUpperLimit", "预警上限")
    ];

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

    public static IReadOnlyList<ConfigurationBacktestParameter> ListParameters(AppConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var result = new List<ConfigurationBacktestParameter>();
        var stations = (snapshot.Stations ?? [])
            .Where(s => s is not null)
            .OrderBy(s => s.Sequence)
            .ThenBy(s => s.Id);
        foreach (var station in stations)
        {
            foreach (var tag in (station.Tags ?? [])
                         .Where(t => t is not null && t.Enabled)
                         .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(t => t.Id))
            {
                var prefix = $"{station.Code}/{tag.Name}";
                if (tag.DataType != PlcDataType.String && tag.EvaluationMode == TagEvaluationMode.NumericRange)
                {
                    foreach (var (field, label) in LimitFields)
                    {
                        result.Add(new ConfigurationBacktestParameter(
                            $"{TagPrefix}{tag.Id}:{field}",
                            $"{prefix} · {label}",
                            CategoryLimit,
                            FormatNumber(GetTagNullable(tag, field)),
                            false));
                    }
                }

                if (tag.Source == TagDataSource.Plc && tag.DataType != PlcDataType.String)
                {
                    result.Add(new ConfigurationBacktestParameter(
                        $"{TagPrefix}{tag.Id}:Scale",
                        $"{prefix} · 倍率",
                        CategoryConversion,
                        FormatNumber(tag.Scale),
                        false));
                    result.Add(new ConfigurationBacktestParameter(
                        $"{TagPrefix}{tag.Id}:Offset",
                        $"{prefix} · 偏移",
                        CategoryConversion,
                        FormatNumber(tag.Offset),
                        false));
                    result.Add(new ConfigurationBacktestParameter(
                        $"{TagPrefix}{tag.Id}:CalibrationJson",
                        $"{prefix} · 多点标定配置",
                        CategoryCalibration,
                        string.IsNullOrWhiteSpace(tag.CalibrationJson) ? "（未设置）" : tag.CalibrationJson!,
                        true,
                        "JSON：{mode:0分段线性/1线性拟合/2二次拟合, points:[{raw,eng}]}；留空表示使用倍率/偏移"));
                }

                if (tag.EvaluationMode == TagEvaluationMode.StatusCodeMap)
                {
                    result.Add(new ConfigurationBacktestParameter(
                        $"{TagPrefix}{tag.Id}:StatusCodeMapJson",
                        $"{prefix} · 状态码映射表",
                        CategoryStatusCodeMap,
                        string.IsNullOrWhiteSpace(tag.StatusCodeMapJson) ? "[]" : tag.StatusCodeMapJson!,
                        true,
                        "JSON 数组：[{code,displayName,verdict(0=OK/1=NG/2=待处理/3=异常),color}]"));
                }

                if (tag.Source == TagDataSource.Computed)
                {
                    result.Add(new ConfigurationBacktestParameter(
                        $"{TagPrefix}{tag.Id}:Expression",
                        $"{prefix} · 计算表达式",
                        CategoryExpression,
                        string.IsNullOrWhiteSpace(tag.Expression) ? "（未设置）" : tag.Expression!,
                        true,
                        "只允许引用同工站点位名称与白名单函数 AVG/MIN/MAX/SUM/ABS/SQRT/POW/ROUND"));
                }
            }

            foreach (var curve in (station.Curves ?? [])
                         .Where(c => c is not null && c.Enabled)
                         .OrderBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(c => c.Id))
            {
                foreach (var criterion in (curve.Criteria ?? [])
                             .Where(c => c is not null)
                             .OrderBy(c => c.Id))
                {
                    var seriesLabel = string.IsNullOrWhiteSpace(criterion.SeriesName) ? "主序列" : criterion.SeriesName.Trim();
                    var prefix = $"{station.Code}/{curve.Code} · {seriesLabel}";
                    foreach (var (field, label) in CurveCriterionFields)
                    {
                        result.Add(new ConfigurationBacktestParameter(
                            $"{CurvePrefix}{curve.Id}:{criterion.Id}:{field}",
                            $"{prefix} · {label}",
                            CategoryCurveCriterion,
                            FormatNumber(GetCurveCriterionNullable(criterion, field)),
                            false));
                    }
                }
            }
        }

        foreach (var recipe in (snapshot.Recipes ?? [])
                     .Where(r => r is not null)
                     .OrderBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(r => r.Id))
        {
            var tagLookup = (snapshot.Stations ?? [])
                .SelectMany(s => s?.Tags ?? [])
                .Where(t => t is not null)
                .GroupBy(t => t.Id)
                .ToDictionary(g => g.Key, g => g.First());
            foreach (var limit in (recipe.Limits ?? [])
                         .Where(l => l is not null)
                         .OrderBy(l => l.TagId))
            {
                if (!tagLookup.TryGetValue(limit.TagId, out var tag))
                {
                    continue;
                }

                var prefix = $"{recipe.Code} · {tag.Name}";
                foreach (var (field, label) in LimitFields)
                {
                    result.Add(new ConfigurationBacktestParameter(
                        $"{RecipePrefix}{recipe.Id}:{limit.TagId}:{field}",
                        $"{prefix} · {label}",
                        CategoryRecipeLimit,
                        FormatNumber(GetRecipeLimitNullable(limit, field)),
                        false,
                        "留空表示沿用点位默认限值"));
                }
            }
        }

        return result
            .OrderBy(p => CategoryOrder(p.Category))
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .ToList();
    }

    public static AppConfigurationSnapshot ApplyOverrides(
        AppConfigurationSnapshot snapshot,
        IEnumerable<ConfigurationBacktestOverride> overrides)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(overrides);
        var candidate = ConfigurationSnapshotJson.Clone(snapshot);
        foreach (var item in overrides)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ParameterKey))
            {
                continue;
            }

            ApplyOne(candidate, item.ParameterKey.Trim(), item.NewValue ?? "");
        }

        return candidate;
    }

    private static void ApplyOne(AppConfigurationSnapshot snapshot, string key, string newValue)
    {
        if (key.StartsWith(TagPrefix, StringComparison.Ordinal))
        {
            ApplyTagOverride(snapshot, key, newValue);
            return;
        }

        if (key.StartsWith(RecipePrefix, StringComparison.Ordinal))
        {
            ApplyRecipeOverride(snapshot, key, newValue);
            return;
        }

        if (key.StartsWith(CurvePrefix, StringComparison.Ordinal))
        {
            ApplyCurveOverride(snapshot, key, newValue);
            return;
        }

        throw new ArgumentException($"无法识别的配置参数键：{key}");
    }

    private static void ApplyTagOverride(AppConfigurationSnapshot snapshot, string key, string newValue)
    {
        var parts = key.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tagId))
        {
            throw new ArgumentException($"无法识别的点位参数键：{key}");
        }

        var field = parts[2];
        TagDefinition? tag = null;
        Station? station = null;
        foreach (var candidateStation in snapshot.Stations ?? [])
        {
            var found = (candidateStation.Tags ?? []).FirstOrDefault(t => t is not null && t.Id == tagId);
            if (found is not null)
            {
                tag = found;
                station = candidateStation;
                break;
            }
        }

        if (tag is null)
        {
            throw new ArgumentException($"未找到点位参数 #{tagId}（{key}），请刷新配置后重试。");
        }

        var label = $"{station?.Code}/{tag.Name}";
        switch (field)
        {
            case "LowerLimit":
                tag.LowerLimit = ParseNullableNumber(newValue, $"{label} 规格下限");
                break;
            case "UpperLimit":
                tag.UpperLimit = ParseNullableNumber(newValue, $"{label} 规格上限");
                break;
            case "WarningLowerLimit":
                tag.WarningLowerLimit = ParseNullableNumber(newValue, $"{label} 预警下限");
                break;
            case "WarningUpperLimit":
                tag.WarningUpperLimit = ParseNullableNumber(newValue, $"{label} 预警上限");
                break;
            case "Scale":
                tag.Scale = ParseRequiredNumber(newValue, $"{label} 倍率");
                break;
            case "Offset":
                tag.Offset = ParseRequiredNumber(newValue, $"{label} 偏移");
                break;
            case "CalibrationJson":
                var calibration = newValue.Trim();
                if (calibration.Length == 0)
                {
                    tag.CalibrationJson = null;
                }
                else
                {
                    var calibrationError = TagCalibration.ValidateJson(calibration);
                    if (calibrationError is not null)
                    {
                        throw new ArgumentException($"{label} 多点标定配置无效：{calibrationError}");
                    }

                    tag.CalibrationJson = calibration;
                }

                break;
            case "StatusCodeMapJson":
                var mapText = newValue.Trim();
                if (mapText.Length == 0)
                {
                    tag.StatusCodeMapJson = null;
                }
                else
                {
                    ValidateStatusCodeMapJson(mapText, label);
                    tag.StatusCodeMapJson = mapText;
                }

                break;
            case "Expression":
                var expression = newValue.Trim();
                var allowedNames = (station?.Tags ?? []).Where(t => t is not null).Select(t => (t.Name ?? "").Trim());
                var expressionError = TagExpressionEngine.Validate(expression, allowedNames, out _);
                if (expressionError is not null)
                {
                    throw new ArgumentException($"{label} 计算表达式无效：{expressionError}");
                }

                tag.Expression = expression;
                break;
            default:
                throw new ArgumentException($"无法识别的点位参数字段：{field}（{key}）");
        }
    }

    private static void ApplyRecipeOverride(AppConfigurationSnapshot snapshot, string key, string newValue)
    {
        var parts = key.Split(':');
        if (parts.Length != 4
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var recipeId)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tagId))
        {
            throw new ArgumentException($"无法识别的型号配方参数键：{key}");
        }

        var recipe = (snapshot.Recipes ?? []).FirstOrDefault(r => r is not null && r.Id == recipeId)
                     ?? throw new ArgumentException($"未找到型号参数 #{recipeId}（{key}），请刷新配置后重试。");
        var limit = (recipe.Limits ?? []).FirstOrDefault(l => l is not null && l.TagId == tagId)
                    ?? throw new ArgumentException($"型号 {recipe.Code} 未配置点位 #{tagId} 的限值覆盖行，请先保存草稿后再回测。");
        var field = parts[3];
        var label = $"{recipe.Code} 点位 #{tagId}";
        switch (field)
        {
            case "LowerLimit":
                limit.LowerLimit = ParseNullableNumber(newValue, $"{label} 规格下限");
                break;
            case "UpperLimit":
                limit.UpperLimit = ParseNullableNumber(newValue, $"{label} 规格上限");
                break;
            case "WarningLowerLimit":
                limit.WarningLowerLimit = ParseNullableNumber(newValue, $"{label} 预警下限");
                break;
            case "WarningUpperLimit":
                limit.WarningUpperLimit = ParseNullableNumber(newValue, $"{label} 预警上限");
                break;
            default:
                throw new ArgumentException($"无法识别的型号配方参数字段：{field}（{key}）");
        }
    }

    private static void ApplyCurveOverride(AppConfigurationSnapshot snapshot, string key, string newValue)
    {
        var parts = key.Split(':');
        if (parts.Length != 4
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var curveId)
            || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var criterionId))
        {
            throw new ArgumentException($"无法识别的曲线判据参数键：{key}");
        }

        CurveCriterion? criterion = null;
        CurveDefinition? curve = null;
        foreach (var station in snapshot.Stations ?? [])
        {
            curve = (station.Curves ?? []).FirstOrDefault(c => c is not null && c.Id == curveId);
            if (curve is null)
            {
                continue;
            }

            criterion = (curve.Criteria ?? []).FirstOrDefault(c => c is not null && c.Id == criterionId);
            if (criterion is not null)
            {
                break;
            }
        }

        if (curve is null || criterion is null)
        {
            throw new ArgumentException($"未找到曲线判据参数 #{curveId}/#{criterionId}（{key}），请刷新配置后重试。");
        }

        var field = parts[3];
        var label = $"曲线 {curve.Code} 判据";
        if (field == "OscillationMax")
        {
            criterion.OscillationMax = ParseNullableInt(newValue, $"{label} 振荡次数上限");
            return;
        }

        switch (field)
        {
            case "PeakMin": criterion.PeakMin = ParseNullableNumber(newValue, $"{label} 峰值下限"); break;
            case "PeakMax": criterion.PeakMax = ParseNullableNumber(newValue, $"{label} 峰值上限"); break;
            case "MeanMin": criterion.MeanMin = ParseNullableNumber(newValue, $"{label} 均值下限"); break;
            case "MeanMax": criterion.MeanMax = ParseNullableNumber(newValue, $"{label} 均值上限"); break;
            case "AreaMin": criterion.AreaMin = ParseNullableNumber(newValue, $"{label} 面积下限"); break;
            case "AreaMax": criterion.AreaMax = ParseNullableNumber(newValue, $"{label} 面积上限"); break;
            case "RiseSlopeMin": criterion.RiseSlopeMin = ParseNullableNumber(newValue, $"{label} 上升段斜率下限"); break;
            case "RiseSlopeMax": criterion.RiseSlopeMax = ParseNullableNumber(newValue, $"{label} 上升段斜率上限"); break;
            case "HoldSlopeMin": criterion.HoldSlopeMin = ParseNullableNumber(newValue, $"{label} 保压段斜率下限"); break;
            case "HoldSlopeMax": criterion.HoldSlopeMax = ParseNullableNumber(newValue, $"{label} 保压段斜率上限"); break;
            case "FallRatioMax": criterion.FallRatioMax = ParseNullableNumber(newValue, $"{label} 回落比例上限"); break;
            case "MaxStepMax": criterion.MaxStepMax = ParseNullableNumber(newValue, $"{label} 单步跳变上限"); break;
            case "StdDevMax": criterion.StdDevMax = ParseNullableNumber(newValue, $"{label} 波动标准差上限"); break;
            default:
                throw new ArgumentException($"无法识别的曲线判据字段：{field}（{key}）");
        }
    }

    private static void ValidateStatusCodeMapJson(string json, string label)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException($"{label} 状态码映射必须是 JSON 数组");
            }

            var entries = JsonSerializer.Deserialize<List<StatusCodeEntry>>(json, ConfigurationSnapshotJson.Options);
            if (entries is null)
            {
                throw new ArgumentException($"{label} 状态码映射无法解析");
            }

            foreach (var entry in entries)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Code))
                {
                    throw new ArgumentException($"{label} 状态码映射存在缺少 code 的条目");
                }

                if (!Enum.IsDefined(entry.Verdict))
                {
                    throw new ArgumentException($"{label} 状态码映射条目 {entry.Code} 的 verdict 无效");
                }
            }
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"{label} 状态码映射不是合法 JSON：{ex.Message}");
        }
    }

    private static double? ParseNullableNumber(string value, string label)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value1)
             || double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value1))
            && double.IsFinite(value1))
        {
            return value1;
        }

        throw new ArgumentException($"{label} 的新值「{value}」不是有效数字");
    }

    private static double ParseRequiredNumber(string value, string label)
        => ParseNullableNumber(value, label) ?? throw new ArgumentException($"{label} 不能为空");

    private static int? ParseNullableInt(string value, string label)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        throw new ArgumentException($"{label} 的新值「{value}」不是有效整数");
    }

    private static int CategoryOrder(string category) => category switch
    {
        CategoryLimit => 0,
        CategoryConversion => 1,
        CategoryCalibration => 2,
        CategoryStatusCodeMap => 3,
        CategoryExpression => 4,
        CategoryRecipeLimit => 5,
        CategoryCurveCriterion => 6,
        _ => 9
    };

    private static string FormatNumber(double? value)
        => value is { } number ? number.ToString("0.######", CultureInfo.InvariantCulture) : "（未设置）";

    private static double? GetTagNullable(TagDefinition tag, string field) => field switch
    {
        "LowerLimit" => tag.LowerLimit,
        "UpperLimit" => tag.UpperLimit,
        "WarningLowerLimit" => tag.WarningLowerLimit,
        "WarningUpperLimit" => tag.WarningUpperLimit,
        _ => null
    };

    private static double? GetRecipeLimitNullable(RecipeLimit limit, string field) => field switch
    {
        "LowerLimit" => limit.LowerLimit,
        "UpperLimit" => limit.UpperLimit,
        "WarningLowerLimit" => limit.WarningLowerLimit,
        "WarningUpperLimit" => limit.WarningUpperLimit,
        _ => null
    };

    private static double? GetCurveCriterionNullable(CurveCriterion criterion, string field) => field switch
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
}
