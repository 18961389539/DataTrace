using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>数值规整：消除二进制浮点运算产生的尾差，避免把 4.7999999999999998 这类值写进配置或界面。</summary>
internal static class NumericRounding
{
    /// <summary>
    /// 按 15 位有效数字规整（double 的可靠精度内）：既消除 5 - 0.2 这类加减尾差，
    /// 又不损失有意义的小数位；-0 归一为 0。
    /// </summary>
    public static double Normalize(double value)
        => value == 0
            ? 0
            : double.Parse(value.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
