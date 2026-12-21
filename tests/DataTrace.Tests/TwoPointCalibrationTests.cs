using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;

namespace DataTrace.Tests;

/// <summary>
/// 两点线性标定：由两个「原始值 → 工程值」标定点反推倍率与偏移。
/// 倍率 = (工程值2 - 工程值1) / (原始值2 - 原始值1)，偏移 = 工程值1 - 倍率 × 原始值1。
/// </summary>
public class TwoPointCalibrationTests
{
    private static TwoPointCalibrationResult Compute(
        double raw1, double engineering1, double raw2, double engineering2)
    {
        Assert.True(TwoPointCalibration.TryCompute(
            raw1, engineering1, raw2, engineering2, out var result, out var error), error);
        Assert.NotNull(result);
        Assert.Null(error);
        return result!;
    }

    private static string? ErrorOf(double raw1, double engineering1, double raw2, double engineering2)
    {
        Assert.False(TwoPointCalibration.TryCompute(
            raw1, engineering1, raw2, engineering2, out var result, out var error));
        Assert.Null(result);
        Assert.NotNull(error);
        return error;
    }

    [Fact]
    public void Pressure_sensor_example_computes_scale_and_offset()
    {
        // 需求示例：0 → 0 MPa、4000 → 10 MPa，倍率 = 10 / 4000 = 0.0025，偏移 = 0。
        var result = Compute(0, 0, 4000, 10);

        Assert.Equal(0.0025, result.Scale);
        Assert.Equal(0, result.Offset);

        // 代入两个标定点应还原对应的工程值。
        Assert.Equal(0, ValueCodec.ApplyConversion(0, result.Scale, result.Offset));
        Assert.Equal(10, ValueCodec.ApplyConversion(4000, result.Scale, result.Offset), 10);
    }

    [Fact]
    public void Non_zero_offset_is_computed_from_the_first_point()
    {
        // 原始值 100 → 2 MPa、1000 → 11 MPa：倍率 0.01，偏移 2 - 0.01 × 100 = 1。
        var result = Compute(100, 2, 1000, 11);

        Assert.Equal(0.01, result.Scale, 12);
        Assert.Equal(1, result.Offset, 12);
        Assert.Equal(2, ValueCodec.ApplyConversion(100, result.Scale, result.Offset), 10);
        Assert.Equal(11, ValueCodec.ApplyConversion(1000, result.Scale, result.Offset), 10);
    }

    [Fact]
    public void Reversed_points_produce_the_same_line()
    {
        var forward = Compute(0, 0, 4000, 10);
        var reversed = Compute(4000, 10, 0, 0);

        Assert.Equal(forward.Scale, reversed.Scale, 12);
        Assert.Equal(forward.Offset, reversed.Offset, 12);
    }

    [Fact]
    public void Negative_scale_is_allowed_and_marks_direction_reversal()
    {
        // 原始值 0 → 10 MPa、4000 → 0 MPa：倍率 -0.0025，偏移 10。
        var result = Compute(0, 10, 4000, 0);

        Assert.Equal(-0.0025, result.Scale, 12);
        Assert.Equal(10, result.Offset, 12);
    }

    [Fact]
    public void Negative_values_are_handled()
    {
        // 原始值 -100 → -5、100 → 5：倍率 5/100 = 0.05，偏移 0。
        var result = Compute(-100, -5, 100, 5);

        Assert.Equal(0.05, result.Scale, 12);
        Assert.Equal(0, result.Offset, 12);
    }

    [Fact]
    public void Equal_engineering_values_yield_zero_scale()
    {
        // 两点工程值相同：倍率 0 在数学上合法（后续由换算校验给出警告），偏移为工程值。
        var result = Compute(0, 5, 4000, 5);

        Assert.Equal(0, result.Scale);
        Assert.Equal(5, result.Offset);
    }

    [Fact]
    public void Identical_raw_values_are_rejected()
    {
        Assert.Equal("两个标定点的原始值不能相同，无法计算倍率", ErrorOf(100, 0, 100, 10));
    }

    [Theory]
    [InlineData(double.NaN, 0, 4000, 10)]
    [InlineData(0, double.NaN, 4000, 10)]
    [InlineData(0, 0, double.PositiveInfinity, 10)]
    [InlineData(0, 0, 4000, double.NegativeInfinity)]
    public void Non_finite_calibration_points_are_rejected(
        double raw1, double engineering1, double raw2, double engineering2)
    {
        Assert.Equal(
            "标定点的原始值与工程值必须是有效数字（不能是 NaN 或 Infinity）",
            ErrorOf(raw1, engineering1, raw2, engineering2));
    }

    [Fact]
    public void Result_overflow_is_rejected()
    {
        // 原始值跨度极小、工程值跨度极大：倍率超出 double 可表示范围。
        Assert.Equal(
            "标定计算结果超出可表示数值，请检查标定点数值",
            ErrorOf(0, 0, 1e-300, 1e300));
    }

    [Fact]
    public void Negative_zero_offset_is_normalized_to_zero()
    {
        var result = Compute(0, 0, 4000, 10);

        Assert.Equal(0, result.Offset);
        Assert.False(double.IsNegative(result.Offset));
    }
}
