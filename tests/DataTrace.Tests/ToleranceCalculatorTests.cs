using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 公差换算：按图纸标称值与偏差计算规格上下限。
/// 对称公差复用上偏差参数作为 ± 偏差，非对称/仅上限/仅下限分别使用上、下偏差。
/// </summary>
public class ToleranceCalculatorTests
{
    [Fact]
    public void None_mode_clears_both_limits_without_requiring_parameters()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.None, null, null, null);

        Assert.True(result.IsComplete);
        Assert.True(result.CanApply);
        Assert.Null(result.LowerLimit);
        Assert.Null(result.UpperLimit);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Symmetric_tolerance_computes_nominal_plus_minus_deviation()
    {
        // 图纸示例：5 ± 0.2 → 规格下限 4.8、规格上限 5.2。
        var result = ToleranceCalculator.Compute(ToleranceMode.Symmetric, 5, 0.2, null);

        Assert.True(result.CanApply);
        Assert.Equal(4.8, result.LowerLimit!.Value, 10);
        Assert.Equal(5.2, result.UpperLimit!.Value, 10);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Symmetric_tolerance_supports_negative_nominal()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.Symmetric, -5, 0.1, null);

        Assert.Equal(-5.1, result.LowerLimit!.Value, 10);
        Assert.Equal(-4.9, result.UpperLimit!.Value, 10);
    }

    [Fact]
    public void Asymmetric_tolerance_adds_each_deviation_to_nominal()
    {
        // 图纸示例：5 +0.2 / -0.1 → 规格下限 4.9、规格上限 5.2。
        var result = ToleranceCalculator.Compute(ToleranceMode.Asymmetric, 5, 0.2, -0.1);

        Assert.True(result.CanApply);
        Assert.Equal(4.9, result.LowerLimit!.Value, 10);
        Assert.Equal(5.2, result.UpperLimit!.Value, 10);
    }

    [Fact]
    public void Asymmetric_tolerance_accepts_positive_lower_and_negative_upper_deviation()
    {
        // 下偏差为正、上偏差为负在数学上仍可得到一组合法区间，由计算决定是否有效。
        var result = ToleranceCalculator.Compute(ToleranceMode.Asymmetric, 5, 0.3, 0.1);

        Assert.Equal(5.1, result.LowerLimit!.Value, 10);
        Assert.Equal(5.3, result.UpperLimit!.Value, 10);
    }

    [Fact]
    public void Upper_only_tolerance_leaves_lower_limit_empty()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.UpperOnly, 5, 0.2, null);

        Assert.True(result.CanApply);
        Assert.Null(result.LowerLimit);
        Assert.Equal(5.2, result.UpperLimit!.Value, 10);
    }

    [Fact]
    public void Lower_only_tolerance_leaves_upper_limit_empty()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.LowerOnly, 5, null, -0.2);

        Assert.True(result.CanApply);
        Assert.Equal(4.8, result.LowerLimit!.Value, 10);
        Assert.Null(result.UpperLimit);
    }

    [Fact]
    public void Upper_only_ignores_lower_deviation_and_vice_versa()
    {
        var upperOnly = ToleranceCalculator.Compute(ToleranceMode.UpperOnly, 5, 0.2, double.NaN);
        var lowerOnly = ToleranceCalculator.Compute(ToleranceMode.LowerOnly, 5, double.NaN, -0.2);
        var symmetric = ToleranceCalculator.Compute(ToleranceMode.Symmetric, 5, 0.2, double.NaN);

        Assert.True(upperOnly.CanApply);
        Assert.True(lowerOnly.CanApply);
        Assert.True(symmetric.CanApply);
        Assert.Equal(5.2, upperOnly.UpperLimit!.Value, 10);
        Assert.Equal(4.8, lowerOnly.LowerLimit!.Value, 10);
        Assert.Equal(4.8, symmetric.LowerLimit!.Value, 10);
    }

    [Theory]
    [InlineData(ToleranceMode.Symmetric, null, 0.2, null)]
    [InlineData(ToleranceMode.Symmetric, 5d, null, null)]
    [InlineData(ToleranceMode.Asymmetric, 5d, 0.2, null)]
    [InlineData(ToleranceMode.Asymmetric, 5d, null, -0.2)]
    [InlineData(ToleranceMode.Asymmetric, null, 0.2, -0.2)]
    [InlineData(ToleranceMode.UpperOnly, 5d, null, null)]
    [InlineData(ToleranceMode.UpperOnly, null, 0.2, null)]
    [InlineData(ToleranceMode.LowerOnly, 5d, null, null)]
    [InlineData(ToleranceMode.LowerOnly, null, null, -0.2)]
    public void Incomplete_parameters_wait_for_input_without_error(
        ToleranceMode mode, double? nominal, double? upperDeviation, double? lowerDeviation)
    {
        var result = ToleranceCalculator.Compute(mode, nominal, upperDeviation, lowerDeviation);

        Assert.False(result.IsComplete);
        Assert.False(result.CanApply);
        Assert.Null(result.LowerLimit);
        Assert.Null(result.UpperLimit);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Symmetric_tolerance_rejects_negative_deviation()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.Symmetric, 5, -0.2, null);

        Assert.True(result.IsComplete);
        Assert.False(result.CanApply);
        Assert.Equal("对称公差的偏差不能为负数（上下偏差互为相反数）", result.Error);
        Assert.Null(result.LowerLimit);
        Assert.Null(result.UpperLimit);
    }

    [Fact]
    public void Symmetric_tolerance_rejects_zero_deviation()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.Symmetric, 5, 0, null);

        Assert.False(result.CanApply);
        Assert.Equal("对称公差的偏差必须大于 0（规格上限需要大于规格下限）", result.Error);
    }

    [Fact]
    public void Asymmetric_tolerance_rejects_upper_not_above_lower()
    {
        // 上偏差 -0.2、下偏差 +0.2：上限 4.8 不高于下限 5.2。
        var result = ToleranceCalculator.Compute(ToleranceMode.Asymmetric, 5, -0.2, 0.2);

        Assert.False(result.CanApply);
        Assert.Equal(
            "计算得到的规格上限（4.8）不高于规格下限（5.2），请检查上偏差与下偏差",
            result.Error);
    }

    [Fact]
    public void Asymmetric_tolerance_rejects_equal_bounds()
    {
        var result = ToleranceCalculator.Compute(ToleranceMode.Asymmetric, 5, 0, 0);

        Assert.False(result.CanApply);
        Assert.Equal(
            "计算得到的规格上限（5）不高于规格下限（5），请检查上偏差与下偏差",
            result.Error);
    }

    [Theory]
    [InlineData(ToleranceMode.Symmetric, double.NaN, 0.2, null)]
    [InlineData(ToleranceMode.Symmetric, 5d, double.PositiveInfinity, null)]
    [InlineData(ToleranceMode.Asymmetric, 5d, double.NegativeInfinity, -0.1)]
    [InlineData(ToleranceMode.UpperOnly, double.NaN, 0.2, null)]
    [InlineData(ToleranceMode.LowerOnly, 5d, null, double.NaN)]
    public void Non_finite_parameters_are_rejected(
        ToleranceMode mode, double? nominal, double? upperDeviation, double? lowerDeviation)
    {
        var result = ToleranceCalculator.Compute(mode, nominal, upperDeviation, lowerDeviation);

        Assert.False(result.CanApply);
        Assert.Equal("公差参数必须是有效数字（不能是 NaN 或 Infinity）", result.Error);
    }

    [Fact]
    public void Overflowing_result_is_rejected()
    {
        // 标称值与偏差都接近 double 上限：相加后溢出为 Infinity。
        var result = ToleranceCalculator.Compute(ToleranceMode.UpperOnly, 1e308, 1e308, null);

        Assert.False(result.CanApply);
        Assert.Equal("公差计算结果溢出，请检查标称值与偏差", result.Error);
    }
}
