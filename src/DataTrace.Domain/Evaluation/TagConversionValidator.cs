using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Evaluation;

/// <summary>换算参数校验级别：警告不阻断保存，错误必须修正后才能保存。</summary>
public enum TagConversionIssueSeverity
{
    /// <summary>需要明确提示，但允许保存（如负倍率方向反转、规格限超出可表示范围）。</summary>
    Warning = 1,

    /// <summary>参数非法或换算结果不可用，禁止保存。</summary>
    Error = 2
}

/// <summary>一条换算参数校验结果，消息可直接展示给配置人员。</summary>
public sealed record TagConversionIssue(TagConversionIssueSeverity Severity, string Message)
{
    /// <summary>是否禁止保存。</summary>
    public bool BlocksSave => Severity == TagConversionIssueSeverity.Error;
}

/// <summary>
/// 倍率与偏移换算参数校验：检查 NaN/Infinity、零倍率、负倍率方向反转、转换结果溢出，
/// 以及规格限是否落在当前数据类型经倍率/偏移换算后可表示的范围内。
/// </summary>
/// <remarks>
/// 只针对 PLC 源的数值点位（Int16/Int32/Float/Double）；文件源不做数值换算，Bool 只按非 0 即 true 判定，
/// String 不参与换算，均不产生校验结果。
/// 线性换算下，数据类型原始范围的端点换算后即工程值可达范围的端点（负倍率时两端交换）。
/// </remarks>
public static class TagConversionValidator
{
    public static IReadOnlyList<TagConversionIssue> Analyze(TagDefinition tag)
    {
        var issues = new List<TagConversionIssue>();
        if (tag.Source != TagDataSource.Plc
            || tag.DataType is PlcDataType.Bool or PlcDataType.String)
        {
            return issues;
        }

        var scale = tag.Scale;
        var offset = tag.Offset;
        // 只有参与判定的限值才校验：离散结果不看预警限/目标值，身份与诊断字段不参与限值判定。
        var limits = TagLimits.From(tag).ForPurpose(tag.Purpose);

        // 1. 禁止 NaN / Infinity：倍率、偏移与生效限值都必须是有限数值。
        if (!double.IsFinite(scale))
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Error,
                "倍率不能是 NaN 或 Infinity（非有限数值），请填写有效数字"));
        }

        if (!double.IsFinite(offset))
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Error,
                "偏移不能是 NaN 或 Infinity（非有限数值），请填写有效数字"));
        }

        CheckFiniteLimit(issues, limits.Lower, "规格下限");
        CheckFiniteLimit(issues, limits.WarningLower, "预警下限");
        CheckFiniteLimit(issues, limits.Target, "目标值");
        CheckFiniteLimit(issues, limits.WarningUpper, "预警上限");
        CheckFiniteLimit(issues, limits.Upper, "规格上限");

        if (!double.IsFinite(scale) || !double.IsFinite(offset))
        {
            // 倍率/偏移本身非法时，后续范围与溢出判断没有意义。
            return issues;
        }

        // 2. 倍率为 0 明确警告；负倍率提示数值方向反转。
        if (scale == 0)
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Warning,
                "倍率为 0：所有原始值都会换算成同一个偏移值，无法反映测量变化，请填写非 0 倍率"));
        }
        else if (scale < 0)
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Warning,
                $"倍率为负数（{Format(scale)}）：数值方向反转，原始值越大工程值越小，请确认与 PLC 数据定义一致"));
        }

        // 3. 转换结果溢出：按数据类型原始范围的端点换算，任一端变成非有限值即溢出。
        var (rawMin, rawMax) = RawRange(tag.DataType);
        var convertedA = rawMin * scale + offset;
        var convertedB = rawMax * scale + offset;
        if (!double.IsFinite(convertedA) || !double.IsFinite(convertedB))
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Error,
                $"换算结果溢出：{tag.DataType} 的原始值范围按当前倍率（{Format(scale)}）和偏移（{Format(offset)}）" +
                "换算后超出可表示数值，请减小倍率绝对值或调整偏移"));
            return issues;
        }

        // 4. 数据类型可表示范围与规格限是否匹配。
        var engMin = Math.Min(convertedA, convertedB);
        var engMax = Math.Max(convertedA, convertedB);
        var unit = string.IsNullOrWhiteSpace(tag.Unit) ? "" : $" {tag.Unit.Trim()}";
        var rangeText = $"{Format(engMin)}～{Format(engMax)}{unit}";

        if (limits.Lower is { } lower && double.IsFinite(lower) && (lower < engMin || lower > engMax))
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Warning,
                $"规格下限 {Format(lower)}{unit} 超出 {tag.DataType} 在当前倍率/偏移下可表示的范围 {rangeText}，规格限与数据类型可表示范围不匹配"));
        }

        if (limits.Upper is { } upper && double.IsFinite(upper) && (upper < engMin || upper > engMax))
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Warning,
                $"规格上限 {Format(upper)}{unit} 超出 {tag.DataType} 在当前倍率/偏移下可表示的范围 {rangeText}，规格限与数据类型可表示范围不匹配"));
        }

        return issues;
    }

    /// <summary>是否有阻断保存的错误（NaN/Infinity、转换结果溢出）。</summary>
    public static bool HasBlockingIssue(TagDefinition tag)
        => Analyze(tag).Any(issue => issue.BlocksSave);

    private static void CheckFiniteLimit(List<TagConversionIssue> issues, double? limit, string label)
    {
        if (limit is { } value && !double.IsFinite(value))
        {
            issues.Add(new TagConversionIssue(
                TagConversionIssueSeverity.Error,
                $"{label}不能是 NaN 或 Infinity（非有限数值），请填写有效数字"));
        }
    }

    /// <summary>各数值数据类型可表示的原始值范围（闭区间）。</summary>
    private static (double Min, double Max) RawRange(PlcDataType dataType) => dataType switch
    {
        PlcDataType.Int16 => (short.MinValue, short.MaxValue),
        PlcDataType.Int32 => (int.MinValue, int.MaxValue),
        PlcDataType.Float => (-float.MaxValue, float.MaxValue),
        PlcDataType.Double => (-double.MaxValue, double.MaxValue),
        _ => (0, 0)
    };

    private static string Format(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
