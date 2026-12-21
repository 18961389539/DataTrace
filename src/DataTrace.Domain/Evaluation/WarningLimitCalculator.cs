namespace DataTrace.Domain.Evaluation;

/// <summary>预警限生成结果：按规格范围与内缩比例算出的预警上下限，或等待输入/校验失败的说明。</summary>
public sealed record WarningLimitSuggestion(
    bool IsComplete,
    double? WarningLower,
    double? WarningUpper,
    string? Error)
{
    /// <summary>规格限与内缩比例齐全且结果有效，可以生成待确认的预警限。</summary>
    public bool CanApply => IsComplete && Error is null && WarningLower is not null && WarningUpper is not null;
}

/// <summary>
/// 预警限自动生成：把规格范围按内缩比例向内收，得到预警上下限。
/// 例：规格范围 4～6、内缩比例 10% → 跨度 2、内缩量 0.2 → 预警下限 4.2、预警上限 5.8。
/// 只做计算，不直接改点位；由工程师确认后再应用。
/// </summary>
public static class WarningLimitCalculator
{
    public static WarningLimitSuggestion Compute(
        double? specLower,
        double? specUpper,
        double? insetPercent)
    {
        if (specLower is null || specUpper is null || insetPercent is null)
        {
            // 参数未填齐：不报错，界面继续等待输入。
            return new WarningLimitSuggestion(false, null, null, null);
        }

        var values = new[] { specLower.Value, specUpper.Value, insetPercent.Value };
        if (values.Any(value => !double.IsFinite(value)))
        {
            return new WarningLimitSuggestion(
                true, null, null, "规格限与内缩比例必须是有效数字（不能是 NaN 或 Infinity）");
        }

        if (specUpper.Value <= specLower.Value)
        {
            return new WarningLimitSuggestion(true, null, null, "规格上限需要大于规格下限，无法生成预警限");
        }

        if (insetPercent.Value <= 0)
        {
            return new WarningLimitSuggestion(true, null, null, "内缩比例必须大于 0%");
        }

        if (insetPercent.Value >= 50)
        {
            // 内缩量达到或超过半幅时预警下限不低于预警上限，黄线区间不再成立。
            return new WarningLimitSuggestion(
                true, null, null, "内缩比例必须小于 50%（否则预警上限不高于预警下限）");
        }

        var span = specUpper.Value - specLower.Value;
        var inset = span * insetPercent.Value / 100;
        var warningLower = specLower.Value + inset;
        var warningUpper = specUpper.Value - inset;

        if (!double.IsFinite(span) || !double.IsFinite(inset)
            || !double.IsFinite(warningLower) || !double.IsFinite(warningUpper))
        {
            return new WarningLimitSuggestion(
                true, null, null, "预警限计算结果溢出，请检查规格限与内缩比例");
        }

        if (warningUpper <= warningLower)
        {
            // 正常情况（比例 < 50%）不会走到这里；溢出/舍入边界兜底。
            return new WarningLimitSuggestion(
                true, null, null, "计算得到的预警上限不高于预警下限，请检查规格限与内缩比例");
        }

        return new WarningLimitSuggestion(
            true,
            NumericRounding.Normalize(warningLower),
            NumericRounding.Normalize(warningUpper),
            null);
    }
}
