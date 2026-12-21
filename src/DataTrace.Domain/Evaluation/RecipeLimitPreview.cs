using DataTrace.Domain.Entities;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 型号限值预览的一行：某个限值字段的点位默认值、型号覆盖值与最终生效值。
/// 覆盖值为 null 表示该型号没有覆盖这个字段（沿用点位默认值）。
/// </summary>
public readonly record struct RecipeLimitFieldPreview(
    LimitField Field,
    double? DefaultValue,
    double? OverrideValue,
    double? EffectiveValue)
{
    /// <summary>该字段是否配置了型号覆盖值（停用型号也会保留配置值，是否生效看 <see cref="RecipeLimitPreviewResult.Applies"/>）。</summary>
    public bool IsOverridden => OverrideValue is not null;
}

/// <summary>
/// 某型号对某个点位限值覆盖的完整预览：
/// 逐字段的默认/覆盖/生效值、覆盖合并后限值是否合法，以及该型号是否参与判定。
/// </summary>
public sealed record RecipeLimitPreviewResult(
    Recipe? Recipe,
    bool Applies,
    TagLimits Defaults,
    TagLimits Effective,
    IReadOnlyList<RecipeLimitFieldPreview> Fields,
    IReadOnlyList<LimitFieldIssue> Issues)
{
    /// <summary>该型号是否为此点位配置了任何生效字段的覆盖值。</summary>
    public bool HasOverrides => Fields.Any(item => item.IsOverridden);

    /// <summary>覆盖合并后的生效限值是否通过字段级一致性校验。</summary>
    public bool HasIssues => Issues.Count > 0;
}

/// <summary>
/// 型号配方限值预览：按「点位默认限值 + 型号覆盖行」逐字段给出默认值、覆盖值与最终生效值。
/// 判定链路走 <see cref="RecipeLimitResolver"/>，这里只负责把同一套解析结果摊到字段维度，
/// 保证弹窗里看到的生效值与采集判定完全一致。
/// </summary>
public static class RecipeLimitPreview
{
    /// <summary>限值字段的展示顺序：规格下限 → 预警下限 → 目标值 → 预警上限 → 规格上限（从小到大）。</summary>
    private static readonly LimitField[] FormOrder =
    [
        LimitField.SpecLower,
        LimitField.WarningLower,
        LimitField.TargetValue,
        LimitField.WarningUpper,
        LimitField.SpecUpper
    ];

    /// <summary>
    /// 构造指定型号的限值预览。型号为 null 时全部字段按点位默认值展示；
    /// 型号已停用时保留其覆盖配置值，但生效值按 <see cref="RecipeLimitResolver"/> 的规则回落到点位默认限值。
    /// </summary>
    public static RecipeLimitPreviewResult Build(TagDefinition tag, Recipe? recipe)
    {
        ArgumentNullException.ThrowIfNull(tag);

        var purpose = tag.Purpose;
        var defaults = TagLimits.From(tag).ForPurpose(purpose);
        var overrideRow = recipe is null ? null : RecipeLimitResolver.FindOverride(recipe, tag.Id);
        var overrideLimits = overrideRow is null ? default : TagLimits.From(overrideRow).ForPurpose(purpose);
        var applies = recipe is { Enabled: true };
        var effective = RecipeLimitResolver.Resolve(tag, recipe);

        var fields = new List<RecipeLimitFieldPreview>(FormOrder.Length);
        foreach (var field in FormOrder)
        {
            fields.Add(new RecipeLimitFieldPreview(
                field,
                ValueOf(defaults, field),
                overrideRow is null ? null : ValueOf(overrideLimits, field),
                ValueOf(effective, field)));
        }

        // 只有启用型号且真的配了覆盖值时才校验"覆盖合并后"的限值：
        // 没有覆盖行时合并结果就是点位自身的默认限值，重复报同一组错误只会干扰阅读。
        var hasOverrideValues = overrideRow is not null && (overrideLimits.HasAny || overrideLimits.Target is not null);
        var issues = applies && hasOverrideValues
            ? LimitFieldValidator.Validate(effective)
            : Array.Empty<LimitFieldIssue>();

        return new RecipeLimitPreviewResult(recipe, applies, defaults, effective, fields, issues);
    }

    /// <summary>取一套限值中某个字段的值，供逐字段比较与展示。</summary>
    public static double? ValueOf(TagLimits limits, LimitField field) => field switch
    {
        LimitField.SpecLower => limits.Lower,
        LimitField.WarningLower => limits.WarningLower,
        LimitField.TargetValue => limits.Target,
        LimitField.WarningUpper => limits.WarningUpper,
        LimitField.SpecUpper => limits.Upper,
        _ => null
    };

    /// <summary>按表单顺序列出两套限值之间发生变化的字段。</summary>
    public static IReadOnlyList<LimitField> ChangedFields(TagLimits before, TagLimits after)
    {
        var changed = new List<LimitField>();
        foreach (var field in FormOrder)
        {
            if (ValueOf(before, field) != ValueOf(after, field))
            {
                changed.Add(field);
            }
        }

        return changed;
    }

    /// <summary>
    /// 统计启用中、且覆盖了至少一个「默认值已改动字段」的型号数。
    /// 这些型号对应字段的生效值仍取覆盖值、不随默认值变化，因此该数量回答的是
    /// 「有多少启用型号覆盖了本次修改的字段」，不代表生效限值实际发生变化的型号数。
    /// 停用型号不参与判定（生效值回落到点位默认），因此不计入。
    /// </summary>
    public static int CountAffectedRecipes(
        TagDefinition tag,
        IEnumerable<Recipe> recipes,
        TagLimits baselineDefaults,
        TagLimits currentDefaults)
    {
        ArgumentNullException.ThrowIfNull(tag);
        ArgumentNullException.ThrowIfNull(recipes);

        var purpose = tag.Purpose;
        var changed = ChangedFields(baselineDefaults.ForPurpose(purpose), currentDefaults.ForPurpose(purpose));
        if (changed.Count == 0)
        {
            return 0;
        }

        var affected = 0;
        foreach (var recipe in recipes)
        {
            if (!recipe.Enabled)
            {
                continue;
            }

            var row = RecipeLimitResolver.FindOverride(recipe, tag.Id);
            if (row is null)
            {
                continue;
            }

            var overrides = TagLimits.From(row).ForPurpose(purpose);
            if (changed.Any(field => ValueOf(overrides, field) is not null))
            {
                affected++;
            }
        }

        return affected;
    }
}
