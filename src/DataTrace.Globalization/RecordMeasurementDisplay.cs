using System.Globalization;

namespace DataTrace.Globalization;

/// <summary>
/// 记录明细与导出共用的测量值/限值展示口径。
/// 单位只取采集当时的快照，缺快照时明确写「单位未知」，不回查当前点位配置。
/// 数值精度与看板实时值一致，固定 <c>0.###</c>。
/// </summary>
public static class RecordMeasurementDisplay
{
    /// <summary>与看板 <c>StationLiveTag.Display</c>、规格限 <see cref="DisplayLabels.LimitRange"/> 同一精度。</summary>
    public const string NumberFormat = "0.###";

    public static string FormatNumber(double value)
        => value.ToString(NumberFormat, CultureInfo.InvariantCulture);

    public static string FormatNumber(double? value)
        => value is { } number ? FormatNumber(number) : "—";

    /// <summary>采集快照单位；空白视为历史未保存单位。</summary>
    public static string UnitLabel(string? unitSnapshot)
        => string.IsNullOrWhiteSpace(unitSnapshot) ? Units.Unknown : unitSnapshot.Trim();

    /// <summary>文本点位原样显示；数值按统一精度；都没有时用 -。</summary>
    public static string FormatValue(string? textValue, double? numericValue)
        => textValue ?? (numericValue is { } number ? FormatNumber(number) : "-");

    /// <summary>
    /// 数值测量附带采集时单位。文本点位不加单位，避免把流水号、状态字读成带单位的量。
    /// 无读数的数值点位仍标出单位，便于区分「没采到」和「单位未知」。
    /// </summary>
    public static string FormatValueWithUnit(string? textValue, double? numericValue, string? unitSnapshot)
    {
        var text = FormatValue(textValue, numericValue);
        return textValue is not null ? text : $"{text} {UnitLabel(unitSnapshot)}";
    }

    /// <summary>有任一端限值时附带单位；两端都未配置时保持「未配置」，不硬套单位。</summary>
    public static string FormatLimitRange(double? lower, double? upper, string? unitSnapshot)
    {
        var range = DisplayLabels.LimitRange(lower, upper);
        return lower is null && upper is null ? range : $"{range} {UnitLabel(unitSnapshot)}";
    }

    /// <summary>超差量与测量值同一精度，并带上同一单位。</summary>
    public static string FormatDeltaWithUnit(double delta, string? unitSnapshot)
        => $"{FormatNumber(delta)} {UnitLabel(unitSnapshot)}";
}
