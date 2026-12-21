using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>图纸公差输入模式：按标称值与偏差自动换算规格上下限。</summary>
public enum ToleranceMode
{
    /// <summary>不限制：不设置规格上下限。</summary>
    None = 0,

    /// <summary>对称公差：标称值 ± 偏差。</summary>
    Symmetric = 1,

    /// <summary>非对称公差：标称值 +上偏差 / 下偏差（下偏差通常为负数）。</summary>
    Asymmetric = 2,

    /// <summary>仅上限：只由标称值与上偏差得到规格上限。</summary>
    UpperOnly = 3,

    /// <summary>仅下限：只由标称值与下偏差得到规格下限。</summary>
    LowerOnly = 4
}

/// <summary>公差换算结果：上下规格限与可直接展示的校验提示。</summary>
public sealed record ToleranceComputation(
    bool IsComplete,
    double? LowerLimit,
    double? UpperLimit,
    string? Error)
{
    /// <summary>所需参数已填齐且结果有效，可以应用到点位规格限。</summary>
    public bool CanApply => IsComplete && Error is null;
}

/// <summary>
/// 公差换算：把图纸上的标称值与偏差换算成规格上下限。
/// 对称公差复用上偏差参数作为 ± 偏差；非对称/仅上限/仅下限分别使用上、下偏差。
/// </summary>
public static class ToleranceCalculator
{
    public static ToleranceComputation Compute(
        ToleranceMode mode,
        double? nominal,
        double? upperDeviation,
        double? lowerDeviation)
    {
        if (mode == ToleranceMode.None)
        {
            return new ToleranceComputation(true, null, null, null);
        }

        var requiresUpper = mode is ToleranceMode.Symmetric or ToleranceMode.Asymmetric or ToleranceMode.UpperOnly;
        var requiresLower = mode is ToleranceMode.Asymmetric or ToleranceMode.LowerOnly;
        if (nominal is null
            || (requiresUpper && upperDeviation is null)
            || (requiresLower && lowerDeviation is null))
        {
            // 参数未填齐：不报错，界面继续等待输入。
            return new ToleranceComputation(false, null, null, null);
        }

        var values = new List<double> { nominal.Value };
        if (requiresUpper)
        {
            values.Add(upperDeviation!.Value);
        }

        if (requiresLower)
        {
            values.Add(lowerDeviation!.Value);
        }

        if (values.Any(value => !double.IsFinite(value)))
        {
            return new ToleranceComputation(
                true, null, null, "公差参数必须是有效数字（不能是 NaN 或 Infinity）");
        }

        double? lower = null;
        double? upper = null;
        switch (mode)
        {
            case ToleranceMode.Symmetric:
            {
                var deviation = upperDeviation!.Value;
                if (deviation < 0)
                {
                    return new ToleranceComputation(
                        true, null, null, "对称公差的偏差不能为负数（上下偏差互为相反数）");
                }

                if (deviation == 0)
                {
                    return new ToleranceComputation(
                        true, null, null, "对称公差的偏差必须大于 0（规格上限需要大于规格下限）");
                }

                lower = nominal.Value - deviation;
                upper = nominal.Value + deviation;
                break;
            }
            case ToleranceMode.Asymmetric:
                lower = nominal.Value + lowerDeviation!.Value;
                upper = nominal.Value + upperDeviation!.Value;
                if (upper.Value <= lower.Value)
                {
                    return new ToleranceComputation(
                        true,
                        null,
                        null,
                        $"计算得到的规格上限（{Format(upper.Value)}）不高于规格下限（{Format(lower.Value)}），请检查上偏差与下偏差");
                }

                break;
            case ToleranceMode.UpperOnly:
                upper = nominal.Value + upperDeviation!.Value;
                break;
            case ToleranceMode.LowerOnly:
                lower = nominal.Value + lowerDeviation!.Value;
                break;
        }

        if (upper is { } upperValue && !double.IsFinite(upperValue)
            || lower is { } lowerValue && !double.IsFinite(lowerValue))
        {
            return new ToleranceComputation(
                true, null, null, "公差计算结果溢出，请检查标称值与偏差");
        }

        return new ToleranceComputation(
            true,
            lower is { } normalizedLower ? Normalize(normalizedLower) : null,
            upper is { } normalizedUpper ? Normalize(normalizedUpper) : null,
            null);
    }

    /// <summary>
    /// 规整换算结果：二进制浮点做加减会出现尾差（如 5 - 0.2 = 4.7999999999999998），
    /// 直接写进规格限会在输入框里显示一长串数字。按 15 位有效数字规整（double 的可靠精度内），
    /// 既消除尾差又不损失有意义的小数位。
    /// </summary>
    private static double Normalize(double value)
        => value == 0
            ? 0
            : double.Parse(value.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static string Format(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
