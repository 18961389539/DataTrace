using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 预警限自动生成：按规格范围与内缩比例算出预警上下限。
/// 例：规格范围 4～6、内缩比例 10% → 跨度 2、内缩量 0.2 → 预警下限 4.2、预警上限 5.8。
/// </summary>
public class WarningLimitCalculatorTests
{
    [Fact]
    public void Ten_percent_inset_on_4_to_6_yields_4_point_2_and_5_point_8()
    {
        // 需求示例：规格范围 4～6，内缩比例 10%。
        var result = WarningLimitCalculator.Compute(4, 6, 10);

        Assert.True(result.IsComplete);
        Assert.True(result.CanApply);
        Assert.Null(result.Error);
        Assert.Equal(4.2, result.WarningLower);
        Assert.Equal(5.8, result.WarningUpper);
    }

    [Fact]
    public void Custom_inset_ratio_scales_with_the_spec_span()
    {
        // 跨度 2 × 25% = 0.5 → 4.5 / 5.5。
        var result = WarningLimitCalculator.Compute(4, 6, 25);

        Assert.Equal(4.5, result.WarningLower);
        Assert.Equal(5.5, result.WarningUpper);
    }

    [Fact]
    public void Results_are_normalized_to_remove_binary_rounding_tail()
    {
        // 0 + 10 × 3% = 0.30000000000000004，规整后应正好是 0.3；9.7 同理。
        var result = WarningLimitCalculator.Compute(0, 10, 3);

        Assert.Equal(0.3, result.WarningLower);
        Assert.Equal(9.7, result.WarningUpper);
    }

    [Fact]
    public void Negative_spec_range_is_supported()
    {
        // 跨度 8，内缩量 0.8 → -9.2 / -2.8。
        var result = WarningLimitCalculator.Compute(-10, -2, 10);

        Assert.Equal(-9.2, result.WarningLower);
        Assert.Equal(-2.8, result.WarningUpper);
    }

    [Fact]
    public void Fractional_inset_ratio_and_tiny_ratio_are_supported()
    {
        var fractional = WarningLimitCalculator.Compute(4, 6, 12.5);
        var tiny = WarningLimitCalculator.Compute(4, 6, 0.01);

        Assert.Equal(4.25, fractional.WarningLower);
        Assert.Equal(5.75, fractional.WarningUpper);
        Assert.Equal(4.0002, tiny.WarningLower);
        Assert.Equal(5.9998, tiny.WarningUpper);
    }

    [Theory]
    [InlineData(null, 6d, 10d)]
    [InlineData(4d, null, 10d)]
    [InlineData(4d, 6d, null)]
    [InlineData(null, null, null)]
    public void Incomplete_parameters_wait_for_input_without_error(
        double? specLower, double? specUpper, double? insetPercent)
    {
        var result = WarningLimitCalculator.Compute(specLower, specUpper, insetPercent);

        Assert.False(result.IsComplete);
        Assert.False(result.CanApply);
        Assert.Null(result.WarningLower);
        Assert.Null(result.WarningUpper);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData(4d, 4d, 10d)]
    [InlineData(6d, 4d, 10d)]
    public void Spec_upper_must_be_greater_than_spec_lower(double lower, double upper, double percent)
    {
        var result = WarningLimitCalculator.Compute(lower, upper, percent);

        Assert.True(result.IsComplete);
        Assert.False(result.CanApply);
        Assert.Equal("规格上限需要大于规格下限，无法生成预警限", result.Error);
        Assert.Null(result.WarningLower);
        Assert.Null(result.WarningUpper);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-5d)]
    public void Non_positive_inset_ratio_is_rejected(double percent)
    {
        var result = WarningLimitCalculator.Compute(4, 6, percent);

        Assert.False(result.CanApply);
        Assert.Equal("内缩比例必须大于 0%", result.Error);
    }

    [Theory]
    [InlineData(50d)]
    [InlineData(60d)]
    public void Inset_ratio_of_half_or_more_is_rejected(double percent)
    {
        var result = WarningLimitCalculator.Compute(4, 6, percent);

        Assert.False(result.CanApply);
        Assert.Equal("内缩比例必须小于 50%（否则预警上限不高于预警下限）", result.Error);
    }

    [Theory]
    [InlineData(double.NaN, 6d, 10d)]
    [InlineData(4d, double.PositiveInfinity, 10d)]
    [InlineData(4d, 6d, double.NaN)]
    [InlineData(4d, 6d, double.NegativeInfinity)]
    public void Non_finite_parameters_are_rejected(double lower, double upper, double percent)
    {
        var result = WarningLimitCalculator.Compute(lower, upper, percent);

        Assert.False(result.CanApply);
        Assert.Equal("规格限与内缩比例必须是有效数字（不能是 NaN 或 Infinity）", result.Error);
    }

    [Fact]
    public void Overflowing_span_is_rejected()
    {
        // 规格上限 - 规格下限溢出为 Infinity。
        var result = WarningLimitCalculator.Compute(-1e308, 1e308, 10);

        Assert.False(result.CanApply);
        Assert.Equal("预警限计算结果溢出，请检查规格限与内缩比例", result.Error);
    }
}
