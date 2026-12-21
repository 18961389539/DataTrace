using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 型号配方限值预览：逐字段给出点位默认值、型号覆盖值与最终生效值，
/// 并检查覆盖合并后的限值是否合法、统计有多少启用型号覆盖了改动的默认字段。
/// </summary>
public class RecipeLimitPreviewTests
{
    private static TagDefinition PressureTag(TagPurpose purpose = TagPurpose.QualityMeasurement) => new()
    {
        Id = 31,
        StationId = 10,
        Name = "压力",
        Address = "D100",
        DataType = PlcDataType.Int16,
        Source = TagDataSource.Plc,
        Purpose = purpose,
        Unit = "MPa",
        Scale = 0.01,
        LowerLimit = 4,
        WarningLowerLimit = 4.5,
        TargetValue = 5,
        WarningUpperLimit = 5.4,
        UpperLimit = 6,
        Enabled = true
    };

    private static Recipe Recipe(int id, string code, string model, bool enabled, params RecipeLimit[] limits)
        => new()
        {
            Id = id,
            Code = code,
            Name = $"{model} 名称",
            Model = model,
            Enabled = enabled,
            Limits = limits
        };

    private static RecipeLimit Override(int id, int recipeId, double? lower = null, double? upper = null,
        double? warningLower = null, double? warningUpper = null, double? target = null)
        => new()
        {
            Id = id,
            RecipeId = recipeId,
            TagId = 31,
            LowerLimit = lower,
            UpperLimit = upper,
            WarningLowerLimit = warningLower,
            WarningUpperLimit = warningUpper,
            TargetValue = target
        };

    [Fact]
    public void Build_lists_default_override_and_effective_values_in_form_order()
    {
        // 需求示例：默认 4 / 4.5 / 5 / 5.4 / 6，型号覆盖规格下限 4.2 与规格上限 5.5。
        var recipe = Recipe(7, "R-001", "Model-A", true, Override(1, 7, lower: 4.2, upper: 5.5));

        var preview = RecipeLimitPreview.Build(PressureTag(), recipe);

        Assert.True(preview.Applies);
        Assert.True(preview.HasOverrides);
        Assert.False(preview.HasIssues);
        Assert.Equal(
            [LimitField.SpecLower, LimitField.WarningLower, LimitField.TargetValue, LimitField.WarningUpper, LimitField.SpecUpper],
            preview.Fields.Select(item => item.Field).ToArray());

        var lower = preview.Fields.Single(item => item.Field == LimitField.SpecLower);
        Assert.Equal(4, lower.DefaultValue);
        Assert.Equal(4.2, lower.OverrideValue);
        Assert.Equal(4.2, lower.EffectiveValue);
        Assert.True(lower.IsOverridden);

        var warningLower = preview.Fields.Single(item => item.Field == LimitField.WarningLower);
        Assert.Equal(4.5, warningLower.DefaultValue);
        Assert.Null(warningLower.OverrideValue);
        Assert.Equal(4.5, warningLower.EffectiveValue);
        Assert.False(warningLower.IsOverridden);

        var target = preview.Fields.Single(item => item.Field == LimitField.TargetValue);
        Assert.Equal(5, target.DefaultValue);
        Assert.Null(target.OverrideValue);
        Assert.Equal(5, target.EffectiveValue);

        var warningUpper = preview.Fields.Single(item => item.Field == LimitField.WarningUpper);
        Assert.Equal(5.4, warningUpper.DefaultValue);
        Assert.Null(warningUpper.OverrideValue);
        Assert.Equal(5.4, warningUpper.EffectiveValue);

        var upper = preview.Fields.Single(item => item.Field == LimitField.SpecUpper);
        Assert.Equal(6, upper.DefaultValue);
        Assert.Equal(5.5, upper.OverrideValue);
        Assert.Equal(5.5, upper.EffectiveValue);
        Assert.True(upper.IsOverridden);
    }

    [Fact]
    public void Build_without_recipe_falls_back_to_point_defaults()
    {
        var preview = RecipeLimitPreview.Build(PressureTag(), null);

        Assert.False(preview.Applies);
        Assert.False(preview.HasOverrides);
        Assert.Empty(preview.Issues);
        Assert.All(preview.Fields, item =>
        {
            Assert.Null(item.OverrideValue);
            Assert.Equal(item.DefaultValue, item.EffectiveValue);
            Assert.False(item.IsOverridden);
        });
    }

    [Fact]
    public void Build_with_recipe_without_override_row_keeps_defaults()
    {
        var recipe = Recipe(7, "R-001", "Model-A", true);

        var preview = RecipeLimitPreview.Build(PressureTag(), recipe);

        Assert.True(preview.Applies);
        Assert.False(preview.HasOverrides);
        Assert.Empty(preview.Issues);
        Assert.Equal(6, preview.Effective.Upper);
        Assert.Equal(4, preview.Effective.Lower);
    }

    [Fact]
    public void Disabled_recipe_keeps_configured_overrides_but_effective_falls_back_to_defaults()
    {
        var recipe = Recipe(7, "R-001", "Model-A", enabled: false, Override(1, 7, lower: 4.2, upper: 5.5));

        var preview = RecipeLimitPreview.Build(PressureTag(), recipe);

        Assert.False(preview.Applies);
        Assert.True(preview.HasOverrides);
        Assert.Empty(preview.Issues);
        var upper = preview.Fields.Single(item => item.Field == LimitField.SpecUpper);
        Assert.Equal(5.5, upper.OverrideValue);
        Assert.Equal(6, upper.EffectiveValue);
        var lower = preview.Fields.Single(item => item.Field == LimitField.SpecLower);
        Assert.Equal(4.2, lower.OverrideValue);
        Assert.Equal(4, lower.EffectiveValue);
    }

    [Fact]
    public void Merged_limits_that_conflict_are_reported_on_the_offending_field()
    {
        // 型号把规格上限压到 5.2，而点位默认预警上限 5.4 仍沿用 → 预警上限超过规格上限。
        var recipe = Recipe(7, "R-001", "Model-A", true, Override(1, 7, lower: 4.2, upper: 5.2));

        var preview = RecipeLimitPreview.Build(PressureTag(), recipe);

        Assert.True(preview.HasIssues);
        var issue = Assert.Single(preview.Issues);
        Assert.Equal(LimitField.WarningUpper, issue.Field);
        Assert.Equal("预警上限 5.4 超过规格上限 5.2，请调整。", issue.Message);
    }

    [Fact]
    public void Target_only_override_is_valid_and_marked_overridden()
    {
        var recipe = Recipe(7, "R-001", "Model-A", true, Override(1, 7, target: 5.2));

        var preview = RecipeLimitPreview.Build(PressureTag(), recipe);

        Assert.True(preview.HasOverrides);
        Assert.False(preview.HasIssues);
        var target = preview.Fields.Single(item => item.Field == LimitField.TargetValue);
        Assert.Equal(5.2, target.OverrideValue);
        Assert.Equal(5.2, target.EffectiveValue);
    }

    [Fact]
    public void Discrete_result_purpose_ignores_warning_and_target_overrides()
    {
        var recipe = Recipe(7, "R-001", "Model-A", true,
            Override(1, 7, upper: 5.5, warningUpper: 5.2, target: 5));

        var preview = RecipeLimitPreview.Build(PressureTag(TagPurpose.DiscreteResult), recipe);

        Assert.True(preview.Applies);
        Assert.True(preview.HasOverrides);
        Assert.Equal(5.5, preview.Effective.Upper);
        Assert.Null(preview.Effective.WarningUpper);
        Assert.Null(preview.Effective.Target);
        var warningUpper = preview.Fields.Single(item => item.Field == LimitField.WarningUpper);
        Assert.False(warningUpper.IsOverridden);
        Assert.Null(warningUpper.EffectiveValue);
        var upper = preview.Fields.Single(item => item.Field == LimitField.SpecUpper);
        Assert.True(upper.IsOverridden);
        Assert.Equal(5.5, upper.EffectiveValue);
    }

    [Fact]
    public void Changed_fields_are_reported_per_field()
    {
        var before = new TagLimits(4, 6, 4.5, 5.4, 5);
        var after = new TagLimits(4.2, 7, 4.5, 5.4, 5);

        Assert.Equal(
            [LimitField.SpecLower, LimitField.SpecUpper],
            RecipeLimitPreview.ChangedFields(before, after).ToArray());
        Assert.Empty(RecipeLimitPreview.ChangedFields(before, before));
    }

    [Fact]
    public void Changed_field_override_count_only_counts_enabled_recipes_overriding_changed_fields()
    {
        var tag = PressureTag();
        var recipes = new List<Recipe>
        {
            // 覆盖规格上限（改动的字段）→ 计入（该型号生效上限仍取覆盖值 5.5）
            Recipe(7, "R-001", "Model-A", true, Override(1, 7, lower: 4.2, upper: 5.5)),
            // 只覆盖预警下限（未改动的字段）→ 不计入
            Recipe(8, "R-002", "Model-B", true, Override(2, 8, warningLower: 4.6)),
            // 覆盖规格上限但已停用 → 不计入
            Recipe(9, "R-003", "Model-C", false, Override(3, 9, upper: 5.7)),
            // 没有任何覆盖行（规格上限继承默认值）→ 不计入：它虽未覆盖改动字段，但不属于覆盖型号
            Recipe(10, "R-004", "Model-D", true)
        };

        var baseline = new TagLimits(4, 6, 4.5, 5.4, 5);
        var current = new TagLimits(4, 7, 4.5, 5.4, 5);

        Assert.Equal(1, RecipeLimitPreview.CountAffectedRecipes(tag, recipes, baseline, current));
        // 没改任何字段时不影响任何型号。
        Assert.Equal(0, RecipeLimitPreview.CountAffectedRecipes(tag, recipes, baseline, baseline));
        // 改预警下限（4.5 → 4.3）只命中 Model-B，已停用的不算。
        var warningChanged = new TagLimits(4, 6, 4.3, 5.4, 5);
        Assert.Equal(1, RecipeLimitPreview.CountAffectedRecipes(tag, recipes, baseline, warningChanged));
        // 改目标值（没有任何启用型号覆盖）→ 0。
        var targetChanged = new TagLimits(4, 6, 4.5, 5.4, 5.1);
        Assert.Equal(0, RecipeLimitPreview.CountAffectedRecipes(tag, recipes, baseline, targetChanged));
    }

    [Fact]
    public void Changed_field_override_count_ignores_fields_hidden_by_purpose()
    {
        var tag = PressureTag(TagPurpose.DiscreteResult);
        var recipes = new List<Recipe>
        {
            Recipe(7, "R-001", "Model-A", true, Override(1, 7, warningUpper: 5.2))
        };
        var baseline = new TagLimits(4, 6, 4.5, 5.4, 5);
        var current = new TagLimits(4, 6, 4.5, 5.6, 5);

        // 离散结果只看规格限：改预警上限不会计入这个只覆盖预警上限的型号。
        Assert.Equal(0, RecipeLimitPreview.CountAffectedRecipes(tag, recipes, baseline, current));
    }
}
