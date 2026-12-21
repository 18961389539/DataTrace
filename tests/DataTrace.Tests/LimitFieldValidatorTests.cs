using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 字段级限值一致性校验：每条错误都归属到具体字段并带上实际数值，
/// 界面据此把提示挂到对应输入框下并标红。
/// </summary>
public class LimitFieldValidatorTests
{
    [Fact]
    public void Consistent_limits_produce_no_issues()
    {
        Assert.Empty(LimitFieldValidator.Validate(new TagLimits(4, 6, 4.5, 5.5, 5)));
    }

    [Fact]
    public void Empty_limits_produce_no_issues()
    {
        Assert.Empty(LimitFieldValidator.Validate(default));
    }

    [Fact]
    public void Warning_upper_above_spec_upper_is_reported_on_warning_upper()
    {
        // 需求示例：预警上限 6.5 超过规格上限 6.0。
        var issues = LimitFieldValidator.Validate(new TagLimits(4, 6, 4.5, 6.5, 5));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.WarningUpper, issue.Field);
        Assert.Equal("预警上限 6.5 超过规格上限 6.0，请调整。", issue.Message);
    }

    [Fact]
    public void Warning_lower_below_spec_lower_is_reported_on_warning_lower()
    {
        var issues = LimitFieldValidator.Validate(new TagLimits(4, 6, 3.5, 5.5, 5));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.WarningLower, issue.Field);
        Assert.Equal("预警下限 3.5 低于规格下限 4.0，请调整。", issue.Message);
    }

    [Fact]
    public void Equal_spec_bounds_are_reported_on_spec_upper()
    {
        var issues = LimitFieldValidator.Validate(new TagLimits(4, 4, null, null, null));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.SpecUpper, issue.Field);
        Assert.Equal("规格上限 4.0 不高于规格下限 4.0，请调整。", issue.Message);
    }

    [Fact]
    public void Reversed_spec_bounds_are_reported_on_spec_upper()
    {
        var issues = LimitFieldValidator.Validate(new TagLimits(6, 4, null, null, null));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.SpecUpper, issue.Field);
        Assert.Equal("规格上限 4.0 不高于规格下限 6.0，请调整。", issue.Message);
    }

    [Fact]
    public void Warning_upper_not_above_warning_lower_is_reported_on_warning_upper()
    {
        var issues = LimitFieldValidator.Validate(new TagLimits(4, 6, 5, 5, null));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.WarningUpper, issue.Field);
        Assert.Equal("预警上限 5.0 不高于预警下限 5.0，请调整。", issue.Message);
    }

    [Fact]
    public void Target_below_spec_lower_is_reported_on_target()
    {
        var issues = LimitFieldValidator.Validate(new TagLimits(4, 6, null, null, 3));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.TargetValue, issue.Field);
        Assert.Equal("目标值 3.0 低于规格下限 4.0，请调整。", issue.Message);
    }

    [Fact]
    public void Target_above_spec_upper_is_reported_on_target()
    {
        var issues = LimitFieldValidator.Validate(new TagLimits(4, 6, null, null, 7));

        var issue = Assert.Single(issues);
        Assert.Equal(LimitField.TargetValue, issue.Field);
        Assert.Equal("目标值 7.0 超过规格上限 6.0，请调整。", issue.Message);
    }

    [Fact]
    public void Issues_are_ordered_by_field_position_in_the_form()
    {
        // 预警下限低于规格下限（字段 1）、目标值越界（字段 2）、预警上限高于规格上限（字段 3）：
        // 按界面从上到下的顺序输出，保存时聚焦的第一个错误字段才是所见即所得。
        var limits = new TagLimits(4, 6, 3, 7, 8);

        var issues = LimitFieldValidator.Validate(limits);

        Assert.Equal(
            new[] { LimitField.WarningLower, LimitField.TargetValue, LimitField.WarningUpper },
            issues.Select(issue => issue.Field).ToArray());
        Assert.Equal(
            new[]
            {
                "预警下限 3.0 低于规格下限 4.0，请调整。",
                "目标值 8.0 超过规格上限 6.0，请调整。",
                "预警上限 7.0 超过规格上限 6.0，请调整。"
            },
            issues.Select(issue => issue.Message).ToArray());
    }

    [Fact]
    public void Missing_fields_do_not_trigger_validation()
    {
        // 只填了规格下限：没有可比较对象，不报错。
        Assert.Empty(LimitFieldValidator.Validate(new TagLimits(4, null, null, null, null)));

        // 目标值在规格带内且无预警限：不报错。
        Assert.Empty(LimitFieldValidator.Validate(new TagLimits(4, 6, null, null, 5)));
    }

    [Fact]
    public void Fractional_and_negative_values_keep_meaningful_decimals()
    {
        var fractional = Assert.Single(LimitFieldValidator.Validate(new TagLimits(4, 6.125, null, 6.25, null)));
        var negative = Assert.Single(LimitFieldValidator.Validate(new TagLimits(-10, -2, -11, null, null)));

        Assert.Equal("预警上限 6.25 超过规格上限 6.125，请调整。", fractional.Message);
        Assert.Equal("预警下限 -11.0 低于规格下限 -10.0，请调整。", negative.Message);
    }
}
