using System.Globalization;
using System.Text.Json;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 回测数值换算：按配置侧的点位定义，用历史原始值重算工程值；原始值缺失且换算配置发生变化时标记为无法回测。
/// 换算口径与采集管线 TagSampleTransform 保持一致（PLC：标定/倍率偏移；文件/计算：仅精度与无效值规则）。
/// </summary>
internal static class ConfigurationBacktestValueResolver
{
    public static BacktestResolvedValue ResolveNonComputed(
        TagDefinition tag,
        TagDefinition? otherTag,
        TagValue stored,
        bool isOriginal)
    {
        if (tag.DataType == PlcDataType.String)
        {
            return new BacktestResolvedValue
            {
                HasStoredRow = true,
                State = BacktestValueState.Normal,
                Text = stored.TextValue,
                Numeric = stored.NumericValue
            };
        }

        if (tag.Source == TagDataSource.Plc)
        {
            if (stored.RawValue.HasValue)
            {
                return TransformPlc(tag, stored.RawValue.Value);
            }

            var storedEngineering = stored.ConvertedValue ?? stored.NumericValue;
            if (storedEngineering.HasValue)
            {
                if (!isOriginal && !ConversionUnchanged(otherTag, tag))
                {
                    return Unbacktestable(
                        ConfigurationBacktestUnbacktestableReason.MissingRawValue,
                        $"点位 {tag.Name} 缺少历史原始值，无法按新的倍率/偏移/标定配置重算");
                }

                if (stored.Quality == Domain.Enums.DataQuality.Invalid)
                {
                    return Invalid(stored.QualityReason ?? "历史记录标记为无效", stored.MatchedRule);
                }

                if (isOriginal)
                {
                    return Normal(storedEngineering.Value);
                }

                return Normal(DecimalPrecision.Apply(storedEngineering.Value, tag.StoragePrecision) ?? storedEngineering.Value);
            }

            if (stored.Quality == Domain.Enums.DataQuality.Invalid)
            {
                if (isOriginal || ConversionUnchanged(otherTag, tag))
                {
                    return Invalid(stored.QualityReason ?? "历史记录标记为无效", stored.MatchedRule);
                }

                return Unbacktestable(
                    ConfigurationBacktestUnbacktestableReason.MissingRawValue,
                    $"点位 {tag.Name} 缺少历史原始值，无法确认在新配置下是否仍为无效值");
            }

            return new BacktestResolvedValue
            {
                HasStoredRow = true,
                State = BacktestValueState.MissingRead
            };
        }

        // JSON 文件等按值来源的点位不做倍率/偏移/标定换算，仅应用精度与无效值规则。
        if (stored.RawValue.HasValue)
        {
            return TransformValueSource(tag, stored.RawValue.Value, stored.TextValue);
        }

        var storedValue = stored.ConvertedValue ?? stored.NumericValue;
        if (storedValue.HasValue)
        {
            if (!isOriginal && !ValuePipelineUnchanged(otherTag, tag))
            {
                return Unbacktestable(
                    ConfigurationBacktestUnbacktestableReason.MissingRawValue,
                    $"点位 {tag.Name} 缺少历史原始值，无法按新的精度/无效值规则重算");
            }

            if (stored.Quality == Domain.Enums.DataQuality.Invalid)
            {
                return Invalid(stored.QualityReason ?? "历史记录标记为无效", stored.MatchedRule);
            }

            if (isOriginal)
            {
                return Normal(storedValue.Value);
            }

            return Normal(DecimalPrecision.Apply(storedValue.Value, tag.StoragePrecision) ?? storedValue.Value);
        }

        if (stored.Quality == Domain.Enums.DataQuality.Invalid)
        {
            if (isOriginal || ValuePipelineUnchanged(otherTag, tag))
            {
                return Invalid(stored.QualityReason ?? "历史记录标记为无效", stored.MatchedRule);
            }

            return Unbacktestable(
                ConfigurationBacktestUnbacktestableReason.MissingRawValue,
                $"点位 {tag.Name} 缺少历史原始值，无法确认在新配置下是否仍为无效值");
        }

        return new BacktestResolvedValue
        {
            HasStoredRow = true,
            State = BacktestValueState.MissingRead
        };
    }

    public static BacktestResolvedValue TransformComputed(TagDefinition tag, double computed)
    {
        if (!double.IsFinite(computed))
        {
            return Invalid("计算结果不是有效数值", "CalculationError");
        }

        var raw = DecimalPrecision.Apply(computed, tag.RawPrecision) ?? computed;
        var engineering = DecimalPrecision.Apply(raw, tag.StoragePrecision) ?? raw;
        if (!double.IsFinite(engineering))
        {
            return Invalid("计算结果不是有效数值", "CalculationError");
        }

        if (InvalidValueRules.IsInvalid(raw, engineering, tag.InvalidValues))
        {
            return Invalid("计算结果命中无效值规则", "InvalidValue");
        }

        return new BacktestResolvedValue
        {
            HasStoredRow = true,
            State = BacktestValueState.Normal,
            Numeric = engineering,
            FromComputed = true
        };
    }

    public static string FormatValue(TagDefinition? tag, BacktestResolvedValue? value)
    {
        if (value is null || value.State != BacktestValueState.Normal)
        {
            return "—";
        }

        if (tag is not null && tag.DataType == PlcDataType.String)
        {
            return string.IsNullOrWhiteSpace(value.Text) ? "—" : value.Text!;
        }

        return DecimalPrecision.FormatWithUnit(value.Numeric, tag?.DisplayPrecision, tag?.Unit);
    }

    public static string? TryRecoverStringCodeKey(TagValue stored)
    {
        if (string.IsNullOrWhiteSpace(stored.ExplanationJson))
        {
            return null;
        }

        try
        {
            var explanation = RuleExplanation.FromJson(stored.ExplanationJson);
            var message = explanation.Message;
            if (string.IsNullOrWhiteSpace(message) || !message.StartsWith("状态码 ", StringComparison.Ordinal))
            {
                return null;
            }

            var rest = message["状态码 ".Length..];
            var end = rest.IndexOf(" →", StringComparison.Ordinal);
            if (end < 0)
            {
                end = rest.IndexOf(" 未在映射表中定义", StringComparison.Ordinal);
            }

            if (end <= 0)
            {
                return null;
            }

            return rest[..end].Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static BacktestResolvedValue TransformPlc(TagDefinition tag, double raw)
    {
        if (!double.IsFinite(raw))
        {
            return Invalid("原始值不是有效数值", "NonFinite");
        }

        var rawRounded = DecimalPrecision.Apply(raw, tag.RawPrecision) ?? raw;
        double engineering;
        if (!string.IsNullOrWhiteSpace(tag.CalibrationJson))
        {
            if (!TagCalibration.TryApplyJson(tag.CalibrationJson, rawRounded, out engineering, out var calibrationError))
            {
                return Invalid(calibrationError ?? "标定换算失败", "CalibrationError");
            }
        }
        else
        {
            engineering = rawRounded * tag.Scale + tag.Offset;
        }

        if (!double.IsFinite(engineering))
        {
            return Invalid("工程值不是有效数值", "NonFinite");
        }

        engineering = DecimalPrecision.Apply(engineering, tag.StoragePrecision) ?? engineering;
        if (!double.IsFinite(engineering))
        {
            return Invalid("工程值不是有效数值", "NonFinite");
        }

        if (InvalidValueRules.IsInvalid(rawRounded, engineering, tag.InvalidValues))
        {
            return Invalid("命中无效值规则", "InvalidValue");
        }

        return Normal(engineering);
    }

    private static BacktestResolvedValue TransformValueSource(TagDefinition tag, double raw, string? text)
    {
        if (!double.IsFinite(raw))
        {
            return Invalid("原始值不是有效数值", "NonFinite");
        }

        var rawRounded = DecimalPrecision.Apply(raw, tag.RawPrecision) ?? raw;
        var engineering = DecimalPrecision.Apply(rawRounded, tag.StoragePrecision) ?? rawRounded;
        if (!double.IsFinite(engineering))
        {
            return Invalid("工程值不是有效数值", "NonFinite");
        }

        if (InvalidValueRules.IsInvalid(rawRounded, engineering, tag.InvalidValues))
        {
            return Invalid("命中无效值规则", "InvalidValue");
        }

        return new BacktestResolvedValue
        {
            HasStoredRow = true,
            State = BacktestValueState.Normal,
            Numeric = engineering,
            Text = text
        };
    }

    private static bool ConversionUnchanged(TagDefinition? oldTag, TagDefinition newTag)
    {
        if (oldTag is null || oldTag.Source != newTag.Source || oldTag.DataType != newTag.DataType)
        {
            return false;
        }

        return oldTag.Scale == newTag.Scale
               && oldTag.Offset == newTag.Offset
               && string.Equals((oldTag.CalibrationJson ?? "").Trim(), (newTag.CalibrationJson ?? "").Trim(), StringComparison.Ordinal)
               && oldTag.RawPrecision == newTag.RawPrecision
               && oldTag.StoragePrecision == newTag.StoragePrecision
               && string.Equals((oldTag.InvalidValues ?? "").Trim(), (newTag.InvalidValues ?? "").Trim(), StringComparison.Ordinal);
    }

    private static bool ValuePipelineUnchanged(TagDefinition? oldTag, TagDefinition newTag)
    {
        if (oldTag is null || oldTag.Source != newTag.Source || oldTag.DataType != newTag.DataType)
        {
            return false;
        }

        return oldTag.RawPrecision == newTag.RawPrecision
               && oldTag.StoragePrecision == newTag.StoragePrecision
               && string.Equals((oldTag.InvalidValues ?? "").Trim(), (newTag.InvalidValues ?? "").Trim(), StringComparison.Ordinal);
    }

    private static BacktestResolvedValue Normal(double numeric)
        => new()
        {
            HasStoredRow = true,
            State = BacktestValueState.Normal,
            Numeric = numeric
        };

    private static BacktestResolvedValue Invalid(string reason, string? rule)
        => new()
        {
            HasStoredRow = true,
            State = BacktestValueState.Invalid,
            Reason = reason,
            Rule = rule ?? "InvalidValue"
        };

    private static BacktestResolvedValue Unbacktestable(
        ConfigurationBacktestUnbacktestableReason reason,
        string detail)
        => new()
        {
            HasStoredRow = true,
            State = BacktestValueState.Unbacktestable,
            UnbacktestableReason = reason,
            UnbacktestableDetail = detail,
            Reason = detail
        };

    public static string FormatLimits(TagLimits limits)
    {
        var parts = new List<string>();
        if (limits.Lower is { } lower) parts.Add($"下限 {Format(lower)}");
        if (limits.Upper is { } upper) parts.Add($"上限 {Format(upper)}");
        if (limits.WarningLower is { } warningLower) parts.Add($"预警下限 {Format(warningLower)}");
        if (limits.WarningUpper is { } warningUpper) parts.Add($"预警上限 {Format(warningUpper)}");
        return parts.Count == 0 ? "无限值" : string.Join("，", parts);
    }

    private static string Format(double value)
        => value.ToString("0.######", CultureInfo.InvariantCulture);
}
