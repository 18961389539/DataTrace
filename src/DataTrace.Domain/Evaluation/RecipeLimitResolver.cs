using DataTrace.Domain.Entities;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 把"点位默认限值 + 当前型号覆盖"解析成一组生效限值。
/// 判定链路、预警统计、过程能力都必须走这里，否则会出现"采集按新限值判废、
/// 报表按旧限值算 Cpk"这种口径不一致。
/// </summary>
public static class RecipeLimitResolver
{
    /// <summary>
    /// 解析点位在当前型号下的生效限值。
    /// 没有型号、型号已停用、或该点位没有覆盖行时，都回落到点位默认限值。
    /// </summary>
    public static TagLimits Resolve(TagDefinition tag, Recipe? recipe)
        => ResolveWithSource(tag, recipe).Limits;

    /// <summary>解析生效限值并给出限值来源，供历史明细解释。</summary>
    public static (TagLimits Limits, string Source) ResolveWithSource(TagDefinition tag, Recipe? recipe)
    {
        // 按字段用途收敛：离散结果只保留规格限，身份/诊断字段不参与限值判定。
        // 配置里保留下来的预警限、目标值（隐藏草稿）不能因为这里漏过滤而悄悄生效。
        var fallback = TagLimits.From(tag).ForPurpose(tag.Purpose);
        if (recipe is null || !recipe.Enabled)
        {
            return (fallback, fallback.HasAny ? LimitSources.TagDefault : LimitSources.None);
        }

        var overrides = FindOverride(recipe, tag.Id);
        if (overrides is null)
        {
            return (fallback, fallback.HasAny ? LimitSources.TagDefault : LimitSources.None);
        }

        var resolved = fallback.Override(TagLimits.From(overrides).ForPurpose(tag.Purpose));
        return (resolved, resolved.HasAny ? LimitSources.RecipeOverride : LimitSources.None);
    }

    /// <summary>取某型号下某个点位的覆盖行；没有返回 null。</summary>
    public static RecipeLimit? FindOverride(Recipe recipe, int tagId)
        => recipe.Limits.FirstOrDefault(l => l.TagId == tagId);

    /// <summary>该型号实际覆盖了多少个点位（界面显示用）。</summary>
    public static int CountOverrides(Recipe recipe)
        => recipe.Limits.Select(l => l.TagId).Distinct().Count();
}
