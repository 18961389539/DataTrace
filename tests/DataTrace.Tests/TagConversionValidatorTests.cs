using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 倍率与偏移换算参数校验：零倍率明确警告、负倍率提示方向反转、禁止 NaN/Infinity、
/// 检查转换结果溢出与规格限是否落在数据类型可表示范围内。
/// </summary>
public class TagConversionValidatorTests
{
    private static TagDefinition PlcTag(
        PlcDataType dataType = PlcDataType.Int16,
        double scale = 1,
        double offset = 0,
        double? lower = null,
        double? upper = null,
        string? unit = null)
        => new()
        {
            Id = 1,
            Name = "测试点位",
            Address = "D100",
            DataType = dataType,
            Source = TagDataSource.Plc,
            Scale = scale,
            Offset = offset,
            LowerLimit = lower,
            UpperLimit = upper,
            Unit = unit
        };

    [Fact]
    public void Valid_parameters_produce_no_issues()
    {
        var issues = TagConversionValidator.Analyze(
            PlcTag(PlcDataType.Int16, 0.01, -0.2, lower: 4, upper: 6, unit: "MPa"));

        Assert.Empty(issues);
        Assert.False(TagConversionValidator.HasBlockingIssue(
            PlcTag(PlcDataType.Int16, 0.01, -0.2, lower: 4, upper: 6)));
    }

    [Fact]
    public void Zero_scale_is_a_clear_warning_that_does_not_block_saving()
    {
        var issues = TagConversionValidator.Analyze(PlcTag(scale: 0));

        var issue = Assert.Single(issues);
        Assert.Equal(TagConversionIssueSeverity.Warning, issue.Severity);
        Assert.False(issue.BlocksSave);
        Assert.Equal("倍率为 0：所有原始值都会换算成同一个偏移值，无法反映测量变化，请填写非 0 倍率", issue.Message);
        Assert.False(TagConversionValidator.HasBlockingIssue(PlcTag(scale: 0)));
    }

    [Fact]
    public void Negative_scale_warns_about_direction_reversal()
    {
        var issues = TagConversionValidator.Analyze(PlcTag(scale: -0.01));

        var issue = Assert.Single(issues);
        Assert.Equal(TagConversionIssueSeverity.Warning, issue.Severity);
        Assert.False(issue.BlocksSave);
        Assert.Equal(
            "倍率为负数（-0.01）：数值方向反转，原始值越大工程值越小，请确认与 PLC 数据定义一致",
            issue.Message);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Non_finite_scale_is_rejected_and_blocks_saving(double scale)
    {
        var issues = TagConversionValidator.Analyze(PlcTag(scale: scale));

        var issue = Assert.Single(issues);
        Assert.Equal(TagConversionIssueSeverity.Error, issue.Severity);
        Assert.True(issue.BlocksSave);
        Assert.Equal("倍率不能是 NaN 或 Infinity（非有限数值），请填写有效数字", issue.Message);
        Assert.True(TagConversionValidator.HasBlockingIssue(PlcTag(scale: scale)));
    }

    [Fact]
    public void Infinity_offset_is_rejected_and_blocks_saving()
    {
        var issues = TagConversionValidator.Analyze(PlcTag(offset: double.PositiveInfinity));

        var issue = Assert.Single(issues);
        Assert.Equal(TagConversionIssueSeverity.Error, issue.Severity);
        Assert.True(issue.BlocksSave);
        Assert.Equal("偏移不能是 NaN 或 Infinity（非有限数值），请填写有效数字", issue.Message);
    }

    [Fact]
    public void Non_finite_limits_are_rejected()
    {
        var issues = TagConversionValidator.Analyze(
            PlcTag(lower: double.NaN, upper: double.PositiveInfinity));

        Assert.Equal(2, issues.Count);
        Assert.All(issues, issue =>
        {
            Assert.Equal(TagConversionIssueSeverity.Error, issue.Severity);
            Assert.True(issue.BlocksSave);
        });
        Assert.Contains(issues, issue => issue.Message == "规格下限不能是 NaN 或 Infinity（非有限数值），请填写有效数字");
        Assert.Contains(issues, issue => issue.Message == "规格上限不能是 NaN 或 Infinity（非有限数值），请填写有效数字");
    }

    [Fact]
    public void Conversion_overflow_is_an_error_that_blocks_saving()
    {
        // Double 的原始范围再乘以 10 会超出 double 可表示上限。
        var issues = TagConversionValidator.Analyze(PlcTag(PlcDataType.Double, scale: 10));

        var issue = Assert.Single(issues);
        Assert.Equal(TagConversionIssueSeverity.Error, issue.Severity);
        Assert.True(issue.BlocksSave);
        Assert.Equal(
            "换算结果溢出：Double 的原始值范围按当前倍率（10）和偏移（0）换算后超出可表示数值，请减小倍率绝对值或调整偏移",
            issue.Message);
        Assert.True(TagConversionValidator.HasBlockingIssue(PlcTag(PlcDataType.Double, scale: 10)));

        // Float 原始范围乘极大倍率同样溢出。
        var floatIssues = TagConversionValidator.Analyze(PlcTag(PlcDataType.Float, scale: 1e300));
        Assert.Contains(floatIssues, issue => issue.BlocksSave && issue.Message.StartsWith("换算结果溢出：Float", StringComparison.Ordinal));
    }

    [Fact]
    public void Spec_limits_outside_the_representable_range_are_warnings()
    {
        // Int16：-32768×0.01-0.2=-327.88，32767×0.01-0.2=327.47。
        var issues = TagConversionValidator.Analyze(
            PlcTag(PlcDataType.Int16, 0.01, -0.2, lower: -400, upper: 400, unit: "MPa"));

        Assert.Equal(2, issues.Count);
        Assert.All(issues, issue =>
        {
            Assert.Equal(TagConversionIssueSeverity.Warning, issue.Severity);
            Assert.False(issue.BlocksSave);
        });
        Assert.Contains(
            issues,
            issue => issue.Message
                == "规格下限 -400 MPa 超出 Int16 在当前倍率/偏移下可表示的范围 -327.88～327.47 MPa，规格限与数据类型可表示范围不匹配");
        Assert.Contains(
            issues,
            issue => issue.Message
                == "规格上限 400 MPa 超出 Int16 在当前倍率/偏移下可表示的范围 -327.88～327.47 MPa，规格限与数据类型可表示范围不匹配");
        Assert.False(TagConversionValidator.HasBlockingIssue(
            PlcTag(PlcDataType.Int16, 0.01, -0.2, lower: -400, upper: 400, unit: "MPa")));
    }

    [Fact]
    public void Only_the_limit_outside_the_range_is_flagged()
    {
        var issues = TagConversionValidator.Analyze(
            PlcTag(PlcDataType.Int16, 0.01, -0.2, lower: 4, upper: 500));

        var issue = Assert.Single(issues);
        Assert.Equal(TagConversionIssueSeverity.Warning, issue.Severity);
        Assert.StartsWith("规格上限 500 超出 Int16", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Negative_scale_checks_limits_against_the_swapped_range()
    {
        // 负倍率时范围端点交换：Int16 × -0.01 的可表示范围为 -327.67～327.68。
        var negativeOnly = Assert.Single(TagConversionValidator.Analyze(
            PlcTag(PlcDataType.Int16, -0.01, lower: 4, upper: 6)));
        Assert.StartsWith("倍率为负数", negativeOnly.Message, StringComparison.Ordinal);

        var issues = TagConversionValidator.Analyze(
            PlcTag(PlcDataType.Int16, -0.01, lower: 4, upper: 400));

        Assert.Contains(issues, issue => issue.Severity == TagConversionIssueSeverity.Warning && issue.Message.Contains("规格上限 400"));
        Assert.Contains(issues, issue => issue.Message.Contains("范围 -327.67～327.68"));
    }

    [Theory]
    [InlineData(PlcDataType.String)]
    [InlineData(PlcDataType.Bool)]
    public void Non_numeric_plc_types_are_not_checked(PlcDataType dataType)
    {
        Assert.Empty(TagConversionValidator.Analyze(PlcTag(dataType, scale: 0)));
        Assert.Empty(TagConversionValidator.Analyze(PlcTag(dataType, scale: double.NaN)));
    }

    [Fact]
    public void File_source_tags_are_not_checked()
    {
        var tag = PlcTag(scale: 0, offset: double.PositiveInfinity);
        tag.Source = TagDataSource.JsonFile;

        Assert.Empty(TagConversionValidator.Analyze(tag));
    }
}
