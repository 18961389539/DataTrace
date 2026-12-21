namespace DataTrace.Domain.Evaluation;

/// <summary>两点线性标定的计算结果：倍率（斜率）与偏移（截距）。</summary>
public sealed record TwoPointCalibrationResult(double Scale, double Offset);

/// <summary>
/// 两点线性标定：由两个已知的「原始值 → 工程值」标定点反推线性换算参数。
/// 模型：工程值 = 原始值 × 倍率 + 偏移。
/// 倍率 = (工程值2 - 工程值1) / (原始值2 - 原始值1)，偏移 = 工程值1 - 倍率 × 原始值1。
/// </summary>
public static class TwoPointCalibration
{
    /// <summary>
    /// 按两个标定点计算倍率与偏移。失败时 <paramref name="error"/> 给出可直接展示的中文原因。
    /// 结果为同一工程值（倍率 0）在数学上合法，交由换算参数校验给出警告。
    /// </summary>
    public static bool TryCompute(
        double raw1,
        double engineering1,
        double raw2,
        double engineering2,
        out TwoPointCalibrationResult? result,
        out string? error)
    {
        result = null;

        if (!double.IsFinite(raw1) || !double.IsFinite(engineering1)
            || !double.IsFinite(raw2) || !double.IsFinite(engineering2))
        {
            error = "标定点的原始值与工程值必须是有效数字（不能是 NaN 或 Infinity）";
            return false;
        }

        var rawSpan = raw2 - raw1;
        if (rawSpan == 0)
        {
            error = "两个标定点的原始值不能相同，无法计算倍率";
            return false;
        }

        if (!double.IsFinite(rawSpan))
        {
            error = "标定计算结果超出可表示数值，请检查标定点数值";
            return false;
        }

        var scale = (engineering2 - engineering1) / rawSpan;
        var offset = engineering1 - scale * raw1;
        // 消除 -0：0 与 -0 在展示和相等判断上应保持一致。
        if (offset == 0)
        {
            offset = 0;
        }

        if (!double.IsFinite(scale) || !double.IsFinite(offset))
        {
            error = "标定计算结果超出可表示数值，请检查标定点数值";
            return false;
        }

        error = null;
        result = new TwoPointCalibrationResult(scale, offset);
        return true;
    }
}
