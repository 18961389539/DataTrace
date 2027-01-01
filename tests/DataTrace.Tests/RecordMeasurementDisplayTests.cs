using DataTrace.Globalization;

namespace DataTrace.Tests;

public sealed class RecordMeasurementDisplayTests
{
    [Fact]
    public void Missing_snapshot_unit_is_labeled_unknown_instead_of_blank()
    {
        Assert.Equal("单位未知", RecordMeasurementDisplay.UnitLabel(null));
        Assert.Equal("单位未知", RecordMeasurementDisplay.UnitLabel(""));
        Assert.Equal("单位未知", RecordMeasurementDisplay.UnitLabel("  "));
        Assert.Equal("kN", RecordMeasurementDisplay.UnitLabel(" kN "));
    }

    [Theory]
    [InlineData(13.5766, "13.577")]
    [InlineData(53.0106, "53.011")]
    [InlineData(12.5, "12.5")]
    [InlineData(5, "5")]
    public void Measurement_numbers_use_dashboard_precision(double value, string expected)
        => Assert.Equal(expected, RecordMeasurementDisplay.FormatNumber(value));

    [Fact]
    public void Numeric_values_and_limits_keep_the_snapshot_unit()
    {
        Assert.Equal("13.577 kN", RecordMeasurementDisplay.FormatValueWithUnit(null, 13.5766, "kN"));
        Assert.Equal("5 ~ 20 kN", RecordMeasurementDisplay.FormatLimitRange(5, 20, "kN"));
        Assert.Equal("0 ~ 80 单位未知", RecordMeasurementDisplay.FormatLimitRange(0, 80, null));
        Assert.Equal("未配置", RecordMeasurementDisplay.FormatLimitRange(null, null, "kN"));
    }

    [Fact]
    public void Text_points_do_not_attach_a_unit()
        => Assert.Equal("SN-01", RecordMeasurementDisplay.FormatValueWithUnit("SN-01", null, "kN"));
}
