using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.ValueObjects;

namespace DataTrace.Domain.Measurements;

/// <summary>
/// 质量测量字段完整模型：不再只保存一个 double 或格式化字符串。
/// 判定、SPC、报警与追溯都需要知道单位、精度、量程、参与范围与数据来源。
/// </summary>
public sealed record MeasurementField
{
    public required string FieldName { get; init; }
    public required MeasurementUnit Unit { get; init; }
    public int Decimals { get; init; }
    public double? RawValue { get; init; }
    public double? DisplayValue { get; init; }
    public string DisplayText { get; init; } = "";
    public double? MinRange { get; init; }
    public double? MaxRange { get; init; }
    public bool ParticipatesInQuality { get; init; }
    public bool ParticipatesInSpc { get; init; }
    public bool ParticipatesInAlarm { get; init; }
    public required string Source { get; init; }

    public bool HasValue => RawValue is not null;

    public bool? IsWithinRange
        => !HasValue || (MinRange is null && MaxRange is null)
            ? null
            : (MinRange is null || RawValue >= MinRange) && (MaxRange is null || RawValue <= MaxRange);

    public static bool TryCreate(
        string? fieldName,
        MeasurementValue value,
        bool participatesInQuality,
        bool participatesInSpc,
        bool participatesInAlarm,
        string? source,
        out MeasurementField field,
        out string? error)
    {
        field = null!;
        var name = fieldName?.Trim() ?? "";
        if (name.Length == 0)
        {
            error = "测量字段名称不能为空";
            return false;
        }

        if (name.Length > 128)
        {
            error = "测量字段名称不能超过 128 个字符";
            return false;
        }

        var origin = source?.Trim() ?? "";
        if (origin.Length == 0)
        {
            error = "测量字段必须声明数据来源";
            return false;
        }

        field = new MeasurementField
        {
            FieldName = name,
            Unit = value.Unit,
            Decimals = value.Decimals,
            RawValue = value.HasValue ? value.RawValue : null,
            DisplayValue = value.DisplayValue,
            DisplayText = value.DisplayText,
            MinRange = value.MinRange,
            MaxRange = value.MaxRange,
            ParticipatesInQuality = participatesInQuality,
            ParticipatesInSpc = participatesInSpc,
            ParticipatesInAlarm = participatesInAlarm,
            Source = origin
        };
        error = null;
        return true;
    }

    /// <summary>从点位定义构造完整测量字段模型（保留历史配置兼容语义）。</summary>
    public static MeasurementField FromTag(
        TagDefinition tag,
        double? rawValue,
        int? decimals = null,
        double? minRange = null,
        double? maxRange = null,
        string? source = null)
    {
        ArgumentNullException.ThrowIfNull(tag);
        var unit = MeasurementUnit.Parse(tag.Unit);
        var precision = decimals ?? MeasurementPrecision.DecimalsFor(tag.DataType, tag.Scale);
        var value = MeasurementValue.Create(rawValue, unit, precision, minRange, maxRange);
        var origin = string.IsNullOrWhiteSpace(source) ? tag.Source.ToString() : source.Trim();
        return new MeasurementField
        {
            FieldName = (tag.Name ?? "").Trim(),
            Unit = unit,
            Decimals = precision,
            RawValue = value.HasValue ? value.RawValue : null,
            DisplayValue = value.DisplayValue,
            DisplayText = value.DisplayText,
            MinRange = minRange,
            MaxRange = maxRange,
            ParticipatesInQuality = tag.Purpose.CanJudgeAgainstLimits(),
            ParticipatesInSpc = tag.Purpose == TagPurpose.QualityMeasurement,
            ParticipatesInAlarm = tag.Enabled && tag.Purpose != TagPurpose.Identity,
            Source = origin
        };
    }
}

/// <summary>精度推导规则：配置里没有单独的小数位列时，由缩放系数与数据类型给出稳定、可重演的默认值。</summary>
public static class MeasurementPrecision
{
    public static int DecimalsFor(PlcDataType dataType, double scale)
    {
        if (double.IsFinite(scale) && scale is > 0 and < 1)
        {
            var digits = (int)Math.Ceiling(-Math.Log10(scale));
            if (digits is >= 0 and <= 9)
            {
                return digits;
            }
        }

        return dataType is PlcDataType.Float or PlcDataType.Double ? 3 : 0;
    }
}
