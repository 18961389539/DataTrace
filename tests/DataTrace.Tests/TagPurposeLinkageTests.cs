using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 字段用途与参数联动：配置里保留下来的隐藏草稿（预警限、目标值、规格限、换算参数）
/// 在各用途下是否真正参与计算/判定，必须有统一口径。
/// </summary>
public class TagPurposeLinkageTests
{
    private static TagDefinition Tag(
        TagPurpose purpose,
        PlcDataType dataType = PlcDataType.Int16,
        double scale = 0.01,
        double offset = 0,
        double? lower = 4,
        double? warningLower = 4.5,
        double? target = 5,
        double? warningUpper = 5.5,
        double? upper = 6)
        => new()
        {
            Id = 1,
            Name = "压力",
            Address = "D100",
            DataType = dataType,
            Source = TagDataSource.Plc,
            Purpose = purpose,
            Scale = scale,
            Offset = offset,
            LowerLimit = lower,
            WarningLowerLimit = warningLower,
            TargetValue = target,
            WarningUpperLimit = warningUpper,
            UpperLimit = upper,
            Unit = "MPa"
        };

    [Fact]
    public void Quality_measurement_keeps_all_limits()
    {
        var limits = TagLimits.From(Tag(TagPurpose.QualityMeasurement)).ForPurpose(TagPurpose.QualityMeasurement);

        Assert.Equal(4, limits.Lower);
        Assert.Equal(4.5, limits.WarningLower);
        Assert.Equal(5, limits.Target);
        Assert.Equal(5.5, limits.WarningUpper);
        Assert.Equal(6, limits.Upper);
    }

    [Fact]
    public void Discrete_result_only_uses_spec_limits()
    {
        var limits = TagLimits.From(Tag(TagPurpose.DiscreteResult)).ForPurpose(TagPurpose.DiscreteResult);

        Assert.Equal(4, limits.Lower);
        Assert.Equal(6, limits.Upper);
        Assert.Null(limits.WarningLower);
        Assert.Null(limits.WarningUpper);
        Assert.Null(limits.Target);
    }

    [Theory]
    [InlineData(TagPurpose.Identity)]
    [InlineData(TagPurpose.Diagnostic)]
    public void Identity_and_diagnostic_tags_do_not_use_limits(TagPurpose purpose)
    {
        var limits = TagLimits.From(Tag(purpose)).ForPurpose(purpose);

        Assert.False(limits.HasAny);
        Assert.Null(limits.Lower);
        Assert.Null(limits.Upper);
        Assert.Null(limits.Target);
    }

    [Fact]
    public void Resolver_strips_warning_limits_for_discrete_results()
    {
        var tag = Tag(TagPurpose.DiscreteResult);
        var recipe = new Recipe
        {
            Id = 7,
            Code = "R-001",
            Name = "型号A",
            Enabled = true,
            Limits =
            [
                // 型号覆盖里也写了预警上限与目标值：离散结果同样不采用。
                new RecipeLimit
                {
                    Id = 1, RecipeId = 7, TagId = 1, LowerLimit = 3, WarningUpperLimit = 5, TargetValue = 4.5, UpperLimit = 8
                }
            ]
        };

        var resolved = RecipeLimitResolver.Resolve(tag, recipe);

        Assert.Equal(3, resolved.Lower);
        Assert.Equal(8, resolved.Upper);
        Assert.Null(resolved.WarningLower);
        Assert.Null(resolved.WarningUpper);
        Assert.Null(resolved.Target);
    }

    [Fact]
    public void Resolver_keeps_quality_limits_with_recipe_overrides()
    {
        var tag = Tag(TagPurpose.QualityMeasurement);
        var recipe = new Recipe
        {
            Id = 7,
            Code = "R-001",
            Name = "型号A",
            Enabled = true,
            Limits =
            [
                new RecipeLimit { Id = 1, RecipeId = 7, TagId = 1, WarningUpperLimit = 5.8 }
            ]
        };

        var resolved = RecipeLimitResolver.Resolve(tag, recipe);

        Assert.Equal(5.8, resolved.WarningUpper);
        Assert.Equal(5, resolved.Target);
        Assert.Equal(4, resolved.Lower);
    }

    [Fact]
    public void Discrete_result_judges_spec_limits_only()
    {
        var tag = Tag(TagPurpose.DiscreteResult);
        var limits = RecipeLimitResolver.Resolve(tag, null);

        // 5.8 落在原预警上限 5.5 与规格上限 6 之间：离散结果只按规格限判定，应为合格。
        var evaluation = LimitEvaluator.Explain(limits, 5.8, tag.IsRequired);

        Assert.Equal(LimitStatus.InSpec, evaluation.Status);
    }

    [Fact]
    public void Identity_numeric_tag_is_not_judged_against_limits()
    {
        var tag = Tag(TagPurpose.Identity);
        var limits = RecipeLimitResolver.Resolve(tag, null);

        var evaluation = LimitEvaluator.Explain(limits, 999, tag.IsRequired);

        Assert.Equal(LimitStatus.None, evaluation.Status);
    }

    [Fact]
    public void Hidden_non_finite_warning_limit_does_not_block_saving_discrete_result()
    {
        var tag = Tag(TagPurpose.DiscreteResult, warningUpper: double.NaN);

        Assert.Empty(TagConversionValidator.Analyze(tag));
        Assert.False(TagConversionValidator.HasBlockingIssue(tag));
    }

    [Fact]
    public void Hidden_spec_limits_do_not_trigger_conversion_range_warnings_for_identity_tag()
    {
        // 身份字段不参与限值判定：规格限超出数据类型可表示范围也不应产生警告。
        var tag = Tag(TagPurpose.Identity, lower: -400, upper: 400);

        Assert.Empty(TagConversionValidator.Analyze(tag));
    }

    [Fact]
    public void Participating_spec_limits_are_still_checked_for_discrete_result()
    {
        var tag = Tag(TagPurpose.DiscreteResult, lower: -400, upper: 400);

        var issues = TagConversionValidator.Analyze(tag);

        Assert.Equal(2, issues.Count);
        Assert.All(issues, issue => Assert.Equal(TagConversionIssueSeverity.Warning, issue.Severity));
    }
}
