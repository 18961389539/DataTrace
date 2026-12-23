using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Evaluation;

/// <summary>单位换算结果说明。</summary>
public sealed record UnitConversionSummary(
    string FromUnit,
    string ToUnit,
    double Factor,
    bool ScaleAdjusted,
    IReadOnlyList<string> ConvertedFields);

/// <summary>
/// 工程单位自动换算：长度（mm / μm / cm / m）、力（N / kN / mN）、压力（Pa / kPa / MPa / bar）。
/// 只做同一量纲内的精确换算，跨量纲直接拒绝，避免把压力当长度换算。
/// </summary>
public static class UnitConverter
{
    public enum Quantity
    {
        Length,
        Force,
        Pressure
    }

    private static readonly Dictionary<string, (Quantity Quantity, double ToBase)> Units =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // 长度统一折算到 mm
            ["mm"] = (Quantity.Length, 1),
            ["μm"] = (Quantity.Length, 0.001),
            ["µm"] = (Quantity.Length, 0.001),
            ["um"] = (Quantity.Length, 0.001),
            ["cm"] = (Quantity.Length, 10),
            ["m"] = (Quantity.Length, 1000),
            // 力统一折算到 N
            ["N"] = (Quantity.Force, 1),
            ["kN"] = (Quantity.Force, 1000),
            ["mN"] = (Quantity.Force, 0.001),
            // 压力统一折算到 Pa
            ["Pa"] = (Quantity.Pressure, 1),
            ["kPa"] = (Quantity.Pressure, 1000),
            ["MPa"] = (Quantity.Pressure, 1_000_000),
            ["bar"] = (Quantity.Pressure, 100_000)
        };

    public static IReadOnlyList<string> SupportedUnits { get; } = Units.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList();

    public static IReadOnlyList<string> UnitsOf(Quantity quantity)
        => Units.Where(pair => pair.Value.Quantity == quantity)
            .Select(pair => pair.Key)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

    public static bool TryGetQuantity(string? unit, out Quantity quantity)
    {
        if (!string.IsNullOrWhiteSpace(unit) && Units.TryGetValue(unit.Trim(), out var info))
        {
            quantity = info.Quantity;
            return true;
        }

        quantity = default;
        return false;
    }

    /// <summary>取"旧单位 → 新单位"的乘法系数（新值 = 旧值 × 系数）。</summary>
    public static bool TryGetFactor(string? fromUnit, string? toUnit, out double factor, out string? error)
    {
        factor = 1;
        error = null;
        if (string.IsNullOrWhiteSpace(fromUnit) || string.IsNullOrWhiteSpace(toUnit))
        {
            error = "请先选择原单位与目标单位";
            return false;
        }

        var from = fromUnit.Trim();
        var to = toUnit.Trim();
        if (!Units.TryGetValue(from, out var fromInfo))
        {
            error = $"暂不支持的单位：{from}";
            return false;
        }

        if (!Units.TryGetValue(to, out var toInfo))
        {
            error = $"暂不支持的单位：{to}";
            return false;
        }

        if (fromInfo.Quantity != toInfo.Quantity)
        {
            error = $"单位 {from} 与 {to} 不属于同一量纲，无法自动换算";
            return false;
        }

        factor = fromInfo.ToBase / toInfo.ToBase;
        return true;
    }

    public static bool TryConvert(double value, string? fromUnit, string? toUnit, out double converted, out string? error)
    {
        converted = value;
        if (!TryGetFactor(fromUnit, toUnit, out var factor, out error))
        {
            return false;
        }

        converted = value * factor;
        if (!double.IsFinite(converted))
        {
            error = "换算结果超出数值范围";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 把点位配置整体换算到目标单位：限值、预警限、目标值以及 PLC 倍率/偏移同步按比例缩放。
    /// 跨量纲或不支持的单位时不改动任何字段。
    /// </summary>
    public static bool TryConvertTag(TagDefinition tag, string? newUnit, out UnitConversionSummary? summary, out string? error)
    {
        ArgumentNullException.ThrowIfNull(tag);
        summary = null;
        if (!TryGetFactor(tag.Unit, newUnit, out var factor, out error))
        {
            return false;
        }

        var fromUnit = tag.Unit!.Trim();
        var toUnit = newUnit!.Trim();
        if (string.Equals(fromUnit, toUnit, StringComparison.OrdinalIgnoreCase))
        {
            summary = new UnitConversionSummary(fromUnit, toUnit, 1, false, []);
            return true;
        }

        var convertedFields = new List<string>();
        tag.LowerLimit = Scale(tag.LowerLimit, factor, "规格下限", convertedFields);
        tag.UpperLimit = Scale(tag.UpperLimit, factor, "规格上限", convertedFields);
        tag.WarningLowerLimit = Scale(tag.WarningLowerLimit, factor, "预警下限", convertedFields);
        tag.WarningUpperLimit = Scale(tag.WarningUpperLimit, factor, "预警上限", convertedFields);
        tag.TargetValue = Scale(tag.TargetValue, factor, "目标值", convertedFields);

        var scaleAdjusted = false;
        if (tag.Source == TagDataSource.Plc)
        {
            tag.Scale *= factor;
            tag.Offset *= factor;
            scaleAdjusted = true;
            convertedFields.Add("倍率与偏移");
        }

        tag.Unit = toUnit;
        summary = new UnitConversionSummary(fromUnit, toUnit, factor, scaleAdjusted, convertedFields);
        return true;
    }

    private static double? Scale(double? value, double factor, string label, List<string> fields)
    {
        if (value is not { } number)
        {
            return null;
        }

        var scaled = number * factor;
        if (!double.IsFinite(scaled))
        {
            return number;
        }

        fields.Add(label);
        return scaled;
    }
}
