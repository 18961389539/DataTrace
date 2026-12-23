using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;

namespace DataTrace.Collector;

/// <summary>点位工程值变换结果：原始精度、多点标定/倍率偏移、存储精度与无效值识别统一走这里。</summary>
public readonly record struct TagNumberTransform(
    double? Raw,
    double? Engineering,
    bool Invalid,
    string? QualityReason,
    string? Error)
{
    public DataQuality Quality => Error is not null || Invalid ? DataQuality.Invalid : DataQuality.Normal;
    public string? Reason => Error ?? QualityReason;
}

/// <summary>
/// 点位数值处理规则：正式采集解码、工站试读、单点试读与多点联合试读共用同一份口径。
/// </summary>
public static class TagSampleTransform
{
    /// <summary>PLC 原始数值 → 原始精度 → 多点标定或倍率/偏移 → 存储精度 → 无效值识别。</summary>
    public static TagNumberTransform FromPlc(TagDefinition tag, double? decodedRaw)
    {
        if (decodedRaw is not { } raw || !double.IsFinite(raw))
        {
            return new TagNumberTransform(decodedRaw, decodedRaw, true, "原始值非有限数值", null);
        }

        var rawRounded = DecimalPrecision.Apply(raw, tag.RawPrecision) ?? raw;
        double engineering;
        if (!string.IsNullOrWhiteSpace(tag.CalibrationJson))
        {
            if (!TagCalibration.TryApplyJson(tag.CalibrationJson, rawRounded, out engineering, out var calibrationError))
            {
                return new TagNumberTransform(rawRounded, null, true, calibrationError, calibrationError);
            }
        }
        else
        {
            engineering = ValueCodec.ApplyConversion(rawRounded, tag.Scale, tag.Offset);
        }

        if (!double.IsFinite(engineering))
        {
            return new TagNumberTransform(rawRounded, null, true, "换算结果不是有限数值", "换算结果不是有限数值");
        }

        engineering = DecimalPrecision.Apply(engineering, tag.StoragePrecision) ?? engineering;
        var invalid = InvalidValueRules.IsInvalid(rawRounded, engineering, tag.InvalidValues);
        return new TagNumberTransform(
            rawRounded,
            engineering,
            invalid,
            invalid ? $"命中无效值规则（{InvalidValueRules.Describe(tag.InvalidValues)}）" : null,
            null);
    }

    /// <summary>文件源/计算点位数值：不做 PLC 倍率换算，只应用存储精度与无效值识别。</summary>
    public static TagNumberTransform FromValue(TagDefinition tag, double? value, bool applyStoragePrecision = true)
    {
        if (value is not { } number || !double.IsFinite(number))
        {
            return new TagNumberTransform(value, value, true, "数值不是有限数值", null);
        }

        var raw = applyStoragePrecision ? DecimalPrecision.Apply(number, tag.RawPrecision) ?? number : number;
        var engineering = applyStoragePrecision ? DecimalPrecision.Apply(raw, tag.StoragePrecision) ?? raw : raw;
        var invalid = InvalidValueRules.IsInvalid(raw, engineering, tag.InvalidValues);
        return new TagNumberTransform(
            raw,
            engineering,
            invalid,
            invalid ? $"命中无效值规则（{InvalidValueRules.Describe(tag.InvalidValues)}）" : null,
            null);
    }

    public static string FormatDisplay(TagDefinition tag, string? text, double? numeric)
    {
        if (text is not null)
        {
            return string.IsNullOrWhiteSpace(text) ? "（空）" : text;
        }

        return DecimalPrecision.FormatWithUnit(numeric, tag.DisplayPrecision, tag.Unit);
    }
}
