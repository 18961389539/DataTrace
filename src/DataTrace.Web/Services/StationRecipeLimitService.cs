using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Web.Services;

public sealed class StationRecipeLimitRow
{
    public TagDefinition Tag { get; init; } = default!;
    public double? LowerLimit { get; set; }
    public double? UpperLimit { get; set; }
    public double? WarningLowerLimit { get; set; }
    public double? WarningUpperLimit { get; set; }
    public double? TargetValue { get; set; }

    public bool IsOverridden
        => LowerLimit.HasValue
           || UpperLimit.HasValue
           || WarningLowerLimit.HasValue
           || WarningUpperLimit.HasValue
           || TargetValue.HasValue;

    public TagLimits EffectiveLimits
    {
        get
        {
            var baseLimits = TagLimits.From(Tag);
            return ToRecipeLimitOrNull() is { } limit
                ? baseLimits.Override(TagLimits.From(limit))
                : baseLimits;
        }
    }

    public string? ValidationError => EffectiveLimits.ConsistencyError();

    public void ClearOverrides()
    {
        LowerLimit = null;
        UpperLimit = null;
        WarningLowerLimit = null;
        WarningUpperLimit = null;
        TargetValue = null;
    }

    public RecipeLimit? ToRecipeLimitOrNull(int recipeId = 0)
    {
        if (!IsOverridden)
        {
            return null;
        }

        return new RecipeLimit
        {
            RecipeId = recipeId,
            TagId = Tag.Id,
            LowerLimit = LowerLimit,
            UpperLimit = UpperLimit,
            WarningLowerLimit = WarningLowerLimit,
            WarningUpperLimit = WarningUpperLimit,
            TargetValue = TargetValue
        };
    }
}

public sealed record StationRecipeMatrixCell(
    int RecipeId,
    string RecipeCode,
    bool IsOverridden,
    string SummaryText);

public sealed record StationRecipeMatrixRow(
    TagDefinition Tag,
    string DefaultSummary,
    IReadOnlyList<StationRecipeMatrixCell> Cells);

public sealed record StationRecipeSaveResult(
    int OverriddenCount,
    bool SubmittedForReview,
    long? ReviewId,
    string Message);

/// <summary>
/// 单站维度产品型号限值覆盖服务：构建「点位 × 型号」覆写矩阵、校验合并后限值一致性，
/// 并在保存时保留同一型号下其他工站的覆写记录。
/// </summary>
public static class StationRecipeLimitService
{
    public static bool SupportsNumericLimits(TagDefinition tag)
        => tag.DataType is not (PlcDataType.Bool or PlcDataType.String);

    public static IReadOnlyList<StationRecipeMatrixRow> BuildStationMatrix(
        Station station,
        IReadOnlyList<Recipe> recipes)
    {
        ArgumentNullException.ThrowIfNull(station);
        recipes ??= [];

        var numericTags = station.Tags
            .Where(SupportsNumericLimits)
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderedRecipes = recipes
            .OrderByDescending(r => r.Enabled)
            .ThenBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rows = new List<StationRecipeMatrixRow>(numericTags.Count);
        foreach (var tag in numericTags)
        {
            var defaultText = FormatRange(tag.LowerLimit, tag.UpperLimit, tag.Unit);
            var cells = new List<StationRecipeMatrixCell>(orderedRecipes.Count);
            foreach (var recipe in orderedRecipes)
            {
                var limit = recipe.Limits.FirstOrDefault(l => l.TagId == tag.Id);
                var overridden = limit is not null && (
                    limit.LowerLimit.HasValue
                    || limit.UpperLimit.HasValue
                    || limit.WarningLowerLimit.HasValue
                    || limit.WarningUpperLimit.HasValue
                    || limit.TargetValue.HasValue);

                if (!overridden)
                {
                    cells.Add(new StationRecipeMatrixCell(recipe.Id, recipe.Code, false, "继承默认"));
                }
                else
                {
                    var eff = TagLimits.From(tag).Override(TagLimits.From(limit!));
                    cells.Add(new StationRecipeMatrixCell(
                        recipe.Id,
                        recipe.Code,
                        true,
                        FormatRange(eff.Lower, eff.Upper, tag.Unit)));
                }
            }

            rows.Add(new StationRecipeMatrixRow(tag, defaultText, cells));
        }

        return rows;
    }

    public static List<StationRecipeLimitRow> BuildEditableRows(Station station, Recipe recipe)
    {
        ArgumentNullException.ThrowIfNull(station);
        ArgumentNullException.ThrowIfNull(recipe);

        var limitsByTagId = recipe.Limits.ToDictionary(l => l.TagId);
        return station.Tags
            .Where(SupportsNumericLimits)
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Select(tag =>
            {
                limitsByTagId.TryGetValue(tag.Id, out var limit);
                return new StationRecipeLimitRow
                {
                    Tag = tag,
                    LowerLimit = limit?.LowerLimit,
                    UpperLimit = limit?.UpperLimit,
                    WarningLowerLimit = limit?.WarningLowerLimit,
                    WarningUpperLimit = limit?.WarningUpperLimit,
                    TargetValue = limit?.TargetValue
                };
            })
            .ToList();
    }

    public static async Task<StationRecipeSaveResult> SaveStationRecipeLimitsAsync(
        Station station,
        Recipe recipe,
        IReadOnlyList<StationRecipeLimitRow> editedRows,
        string actor,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(station);
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(editedRows);

        var firstInvalid = editedRows.FirstOrDefault(r => r.ValidationError is not null);
        if (firstInvalid is not null)
        {
            throw new InvalidOperationException($"点位「{firstInvalid.Tag.Name}」限值矛盾：{firstInvalid.ValidationError}");
        }

        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var currentRecipe = snapshot.Recipes.FirstOrDefault(r => r.Id == recipe.Id) ?? recipe;
        var stationTagIds = station.Tags.Select(t => t.Id).Where(id => id > 0).ToHashSet();

        // 保留同型号下其他工站的点位覆写，仅替换当前工站的点位覆写。
        var merged = currentRecipe.Limits
            .Where(l => !stationTagIds.Contains(l.TagId))
            .Select(l => new RecipeLimit
            {
                RecipeId = recipe.Id,
                TagId = l.TagId,
                LowerLimit = l.LowerLimit,
                UpperLimit = l.UpperLimit,
                WarningLowerLimit = l.WarningLowerLimit,
                WarningUpperLimit = l.WarningUpperLimit,
                TargetValue = l.TargetValue
            })
            .ToList();

        var stationOverrides = editedRows
            .Where(r => r.Tag.Id > 0)
            .Select(r => r.ToRecipeLimitOrNull(recipe.Id))
            .Where(l => l is not null)
            .Cast<RecipeLimit>()
            .ToList();

        merged.AddRange(stationOverrides);

        var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        var audit = new ConfigAudit(
            actor,
            "SaveRecipeLimits",
            "Recipe",
            recipe.Code,
            null,
            $"工站 {station.Code} 型号 {recipe.Code} 限值覆写（{stationOverrides.Count} 项）",
            $"工站 {station.Code} 型号限值覆写",
            ver);

        try
        {
            await changes.SaveRecipeLimitsAsync(recipe.Id, merged, audit, cancellationToken).ConfigureAwait(false);
            return new StationRecipeSaveResult(
                stationOverrides.Count,
                false,
                null,
                $"已保存工站 {station.Code} 在型号 {recipe.Code} 下的限值覆写（{stationOverrides.Count} 个点位）");
        }
        catch (ConfigurationReviewRequiredException)
        {
            var candidate = ConfigurationSnapshotJson.Clone(snapshot);
            var targetRecipe = candidate.Recipes.FirstOrDefault(r => r.Id == recipe.Id);
            if (targetRecipe is not null)
            {
                targetRecipe.Limits = merged;
            }

            var review = await changes.SubmitForReviewAsync(candidate, audit, cancellationToken).ConfigureAwait(false);
            return new StationRecipeSaveResult(
                stationOverrides.Count,
                true,
                review.Id,
                $"已提交双人审核（#{review.Id}）：工站 {station.Code} 在型号 {recipe.Code} 下的限值覆写");
        }
    }

    public static string FormatRange(double? lower, double? upper, string? unit)
    {
        var l = lower?.ToString("0.###") ?? "—";
        var u = upper?.ToString("0.###") ?? "—";
        var suffix = string.IsNullOrWhiteSpace(unit) ? "" : $" {unit}";
        return $"{l} ~ {u}{suffix}";
    }
}
