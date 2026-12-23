using System.Globalization;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Globalization;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Dialogs;

public partial class TagEditDialog
{
    /// <summary>当前生产型号：优先取型号列表里的同一实例（含最新覆盖行），找不到再用传入快照。</summary>
    internal Recipe? CurrentProductionRecipe
        => ActiveRecipe is null
            ? null
            : Recipes.FirstOrDefault(recipe => recipe.Id == ActiveRecipe.Id) ?? ActiveRecipe;

    /// <summary>型号下拉选项：始终包含当前生产型号（即使它不在传入的型号列表里）。</summary>
    internal IReadOnlyList<Recipe> RecipeOptions
    {
        get
        {
            if (CurrentProductionRecipe is not { } current || Recipes.Any(recipe => recipe.Id == current.Id))
            {
                return Recipes;
            }

            return [current, .. Recipes];
        }
    }

    /// <summary>型号限值预览当前选中的型号；未选择或已不存在时为 null。</summary>
    internal Recipe? PreviewRecipe
        => _previewRecipeId > 0
            ? RecipeOptions.FirstOrDefault(recipe => recipe.Id == _previewRecipeId)
            : null;

    internal string PreviewRecipeName => PreviewRecipe is { } recipe ? RecipeDisplayName(recipe) : "";

    internal bool PreviewingCurrentProduction
        => PreviewRecipe is { } recipe && recipe.Id == CurrentProductionRecipe?.Id;

    /// <summary>当前预览型号的逐字段默认/覆盖/生效值、覆盖合法性与是否参与判定。</summary>
    internal RecipeLimitPreviewResult LimitPreview => RecipeLimitPreview.Build(_tag, PreviewRecipe);

    internal bool PreviewApplies => LimitPreview.Applies;

    internal bool PreviewHasOverrides => LimitPreview.HasOverrides;

    /// <summary>预览表按用途过滤后的字段行：离散结果只列规格上下限。</summary>
    internal IReadOnlyList<RecipeLimitFieldPreview> PreviewFields
    {
        get
        {
            var fields = LimitPreview.Fields;
            return ShowWarningLimits
                ? fields
                : fields.Where(item => item.Field is LimitField.SpecLower or LimitField.SpecUpper).ToList();
        }
    }

    internal IReadOnlyList<LimitFieldIssue> LimitPreviewIssues
        => LimitPreview.Applies ? LimitPreview.Issues : Array.Empty<LimitFieldIssue>();

    /// <summary>相对打开时的默认限值被改动的字段；新增/复制没有基线，视为没有改动。</summary>
    internal IReadOnlyList<LimitField> ModifiedDefaultFields
    {
        get
        {
            if (!ShowSpecLimits || _creating || _original is null)
            {
                return Array.Empty<LimitField>();
            }

            var purpose = _tag.Purpose;
            return RecipeLimitPreview.ChangedFields(
                TagLimits.From(_original).ForPurpose(purpose),
                TagLimits.From(_tag).ForPurpose(purpose));
        }
    }

    /// <summary>改动被预览型号覆盖的默认字段时，逐字段给出明确提示。</summary>
    internal IReadOnlyList<string> OverriddenFieldWarnings
    {
        get
        {
            var preview = LimitPreview;
            if (!preview.Applies || preview.Recipe is null || ModifiedDefaultFields.Count == 0)
            {
                return Array.Empty<string>();
            }

            var name = RecipeDisplayName(preview.Recipe);
            var messages = new List<string>();
            foreach (var changedField in ModifiedDefaultFields)
            {
                if (preview.Fields.Any(row => row.Field == changedField && row.IsOverridden))
                {
                    messages.Add(
                        $"当前型号 {name} 已覆盖{LimitFieldText(changedField)}。修改默认{LimitFieldShortName(changedField)}不会改变该型号的实际{LimitFieldEffectName(changedField)}。");
                }
            }

            return messages;
        }
    }

    /// <summary>覆盖了至少一个已改动默认字段的启用型号数（这些型号的对应生效值仍取覆盖值，不随默认值变化）。</summary>
    internal int OverridingRecipeCount
    {
        get
        {
            if (!ShowSpecLimits || _creating || _original is null || Recipes.Count == 0)
            {
                return 0;
            }

            return RecipeLimitPreview.CountAffectedRecipes(_tag, Recipes, TagLimits.From(_original), TagLimits.From(_tag));
        }
    }

    internal void OnPreviewRecipeChanged(int recipeId) => _previewRecipeId = recipeId;

    internal void SelectPreviewRecipe(Recipe recipe) => _previewRecipeId = recipe.Id;

    internal void ToggleAllOverrides() => _showAllOverrides = !_showAllOverrides;

    internal string OverrideListButtonText => _showAllOverrides
        ? "收起覆盖型号列表"
        : $"查看所有覆盖型号（{TagOverrides.Count}）";

    internal void JumpToRecipeConfig() => JumpToRecipeConfig(PreviewRecipe);

    /// <summary>跳到型号页定位该型号（带点位 Id，型号限值对话框打开后滚动到该点位行）。</summary>
    internal void JumpToRecipeConfig(Recipe? recipe)
    {
        if (recipe is null)
        {
            return;
        }

        var url = $"/config/recipes?recipe={Uri.EscapeDataString(recipe.Code)}";
        if (_tag.Id > 0)
        {
            url += $"&tagId={_tag.Id}";
        }

        Navigation.NavigateTo(url);
    }

    /// <summary>型号显示名：优先业务型号（如 Model-A），未填型号时退回名称。</summary>
    internal static string RecipeDisplayName(Recipe recipe)
        => string.IsNullOrWhiteSpace(recipe.Model) ? recipe.Name : recipe.Model!;

    internal static string RecipeOptionText(Recipe recipe)
    {
        var text = $"{RecipeDisplayName(recipe)}（{recipe.Code}）";
        if (!recipe.Enabled)
        {
            text += " · 已停用";
        }

        return text;
    }

    internal static string LimitFieldText(LimitField field) => field switch
    {
        LimitField.SpecLower => "规格下限",
        LimitField.WarningLower => "预警下限",
        LimitField.TargetValue => "目标值",
        LimitField.WarningUpper => "预警上限",
        LimitField.SpecUpper => "规格上限",
        _ => field.ToString()
    };

    /// <summary>提示语中的简称：规格上下限说「上限/下限」，其余沿用字段名。</summary>
    internal static string LimitFieldShortName(LimitField field) => field switch
    {
        LimitField.SpecLower => "下限",
        LimitField.SpecUpper => "上限",
        _ => LimitFieldText(field)
    };

    /// <summary>提示语中的实际效果名：规格限决定判定，预警限/目标值沿用字段名。</summary>
    internal static string LimitFieldEffectName(LimitField field) => field switch
    {
        LimitField.SpecLower => "判定下限",
        LimitField.SpecUpper => "判定上限",
        _ => LimitFieldText(field)
    };

    internal string LimitValueText(double? value)
        => value is { } number ? FormatNumber(number) + UnitSuffix : "—";

    internal IReadOnlyList<(Recipe Recipe, RecipeLimit Limit)> TagOverrides
    {
        get
        {
            if (_tag.Id <= 0 || Recipes.Count == 0)
            {
                return [];
            }

            var overrides = new List<(Recipe Recipe, RecipeLimit Limit)>();
            foreach (var recipe in Recipes)
            {
                foreach (var limit in recipe.Limits)
                {
                    if (limit.TagId == _tag.Id)
                    {
                        overrides.Add((recipe, limit));
                    }
                }
            }

            return overrides;
        }
    }

    internal string OverridePanelText => TagOverrides.Count == 0
        ? "型号限值覆盖"
        : $"型号限值覆盖 · {TagOverrides.Count} 个型号";
}
