using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 小数精度规则：原始精度作用于解码原始值，存储精度作用于换算后的工程值，显示精度只影响展示。
/// null 表示不强制取整，保持原始双精度值。
/// </summary>
public static class DecimalPrecision
{
    public const int MinPlaces = 0;
    public const int MaxPlaces = 12;

    public static bool IsValid(int? places) => places is null or (>= MinPlaces and <= MaxPlaces);

    public static int? Normalize(int? places)
        => places is null ? null : Math.Clamp(places.Value, MinPlaces, MaxPlaces);

    /// <summary>按指定小数位四舍五入（远离零）；null 或非有限值原样返回。</summary>
    public static double? Apply(double? value, int? places)
    {
        if (value is not { } number || !double.IsFinite(number))
        {
            return value;
        }

        if (places is not { } digits)
        {
            return number;
        }

        return Math.Round(number, Math.Clamp(digits, MinPlaces, MaxPlaces), MidpointRounding.AwayFromZero);
    }

    /// <summary>显示格式化：指定小数位时固定尾零，否则用紧凑格式（最多 6 位有效小数）。</summary>
    public static string Format(double? value, int? places)
    {
        if (value is not { } number)
        {
            return "—";
        }

        if (!double.IsFinite(number))
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        return places is { } digits
            ? number.ToString("F" + Math.Clamp(digits, MinPlaces, MaxPlaces), CultureInfo.InvariantCulture)
            : number.ToString("0.######", CultureInfo.InvariantCulture);
    }

    /// <summary>显示精度有效时返回带单位的文本，否则返回紧凑格式。</summary>
    public static string FormatWithUnit(double? value, int? places, string? unit)
    {
        var text = Format(value, places);
        return text == "—" || string.IsNullOrWhiteSpace(unit) ? text : $"{text} {unit.Trim()}";
    }
}
