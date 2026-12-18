using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Web.Components.Dialogs;
using MudBlazor;

namespace DataTrace.Web.Services;

/// <summary>
/// 配置保存前的候选快照构造、差异预览与确认对话框。
/// </summary>
/// <remarks>
/// 页面在打开时保留一份基线快照（深拷贝），保存前只把本次要写的实体合并到候选快照里，
/// 再交给 <see cref="ConfigurationDiffEngine"/> 计算变更摘要与影响范围。
/// 这样既不会修改基线，也能在真正落库前告诉用户“哪些修改需要停止采集”。
/// </remarks>
public static class ConfigChangeSummary
{
    private static readonly DialogOptions SummaryOptions = new()
    {
        MaxWidth = MaxWidth.Medium,
        FullWidth = true,
        CloseOnEscapeKey = true
    };

    public static AppConfigurationSnapshot Clone(AppConfigurationSnapshot snapshot)
        => ConfigurationSnapshotJson.Clone(snapshot);

    public static T CloneEntity<T>(T entity)
        => ConfigurationSnapshotJson.Deserialize<T>(ConfigurationSnapshotJson.Serialize(entity))!;

    public static AppConfigurationSnapshot WithPlc(AppConfigurationSnapshot baseline, PlcConnection connection)
        => Rebuild(baseline, plcs: Upsert(baseline.PlcConnections, connection, p => p.Id, connection.Id));

    public static AppConfigurationSnapshot WithoutPlc(AppConfigurationSnapshot baseline, int id)
        => Rebuild(baseline, plcs: baseline.PlcConnections.Where(p => p.Id != id).ToList());

    public static AppConfigurationSnapshot WithStation(AppConfigurationSnapshot baseline, Station station)
        => Rebuild(baseline, stations: Upsert(baseline.Stations, station, s => s.Id, station.Id));

    public static AppConfigurationSnapshot WithoutStation(AppConfigurationSnapshot baseline, int id)
        => Rebuild(baseline, stations: baseline.Stations.Where(s => s.Id != id).ToList());

    public static AppConfigurationSnapshot WithStationChild(
        AppConfigurationSnapshot baseline,
        int stationId,
        Func<Station, Station> mutate)
    {
        var stations = baseline.Stations.ToList();
        var index = stations.FindIndex(s => s.Id == stationId);
        if (index >= 0)
        {
            stations[index] = mutate(CloneEntity(stations[index]));
        }

        return Rebuild(baseline, stations: stations);
    }

    public static AppConfigurationSnapshot WithRecipe(AppConfigurationSnapshot baseline, Recipe recipe)
    {
        var recipes = Upsert(baseline.Recipes, recipe, r => r.Id, recipe.Id);
        return Rebuild(baseline, recipes: recipes, activeChanged: true, activeRecipeId: ActiveIdAfter(baseline, recipes));
    }

    public static AppConfigurationSnapshot WithRecipeLimits(AppConfigurationSnapshot baseline, int recipeId, IReadOnlyList<RecipeLimit> limits)
    {
        var recipes = baseline.Recipes.Select(recipe =>
        {
            if (recipe.Id != recipeId)
            {
                return recipe;
            }

            var clone = CloneEntity(recipe);
            clone.Limits = limits.Select(limit => new RecipeLimit
            {
                Id = limit.Id,
                RecipeId = recipeId,
                TagId = limit.TagId,
                LowerLimit = limit.LowerLimit,
                UpperLimit = limit.UpperLimit,
                WarningLowerLimit = limit.WarningLowerLimit,
                WarningUpperLimit = limit.WarningUpperLimit,
                TargetValue = limit.TargetValue
            }).ToList();
            return clone;
        }).ToList();
        return Rebuild(baseline, recipes: recipes, activeChanged: true, activeRecipeId: ActiveIdAfter(baseline, recipes));
    }

    public static AppConfigurationSnapshot WithoutRecipe(AppConfigurationSnapshot baseline, int id)
    {
        var recipes = baseline.Recipes.Where(r => r.Id != id).ToList();
        var activeId = baseline.ActiveRecipe?.Id == id ? null : baseline.ActiveRecipe?.Id;
        return Rebuild(baseline, recipes: recipes, activeChanged: true, activeRecipeId: activeId);
    }

    public static AppConfigurationSnapshot WithActiveRecipe(AppConfigurationSnapshot baseline, int? recipeId)
        => Rebuild(baseline, recipes: baseline.Recipes, activeChanged: true, activeRecipeId: recipeId);

    public static async Task<ConfigurationPreview> PreviewAsync(
        IConfigRepository repository,
        AppConfigurationSnapshot baseline,
        AppConfigurationSnapshot candidate,
        CancellationToken cancellationToken = default)
    {
        var errors = await repository.ValidateSnapshotAsync(candidate, cancellationToken);
        var sessions = await repository.GetActiveSessionSummariesAsync(cancellationToken);
        return ConfigurationDiffEngine.Analyze(baseline, candidate, sessions, errors);
    }

    /// <summary>显示保存前摘要并等待确认；测试替身默认确认通过。</summary>
    public static async Task<bool> ConfirmAsync(
        IDialogService dialogs,
        string title,
        ConfigurationPreview preview,
        string? note = null,
        string confirmText = "确认保存并发布")
    {
        var parameters = new DialogParameters
        {
            ["Title"] = title,
            ["Preview"] = preview,
            ["Note"] = note,
            ["ConfirmText"] = confirmText
        };
        var dialog = await dialogs.ShowAsync<ConfigSaveSummaryDialog>(title, parameters, SummaryOptions);
        if (dialog is null)
        {
            return false;
        }

        var result = await dialog.Result;
        return result is not null && !result.Canceled && result.Data is true;
    }

    public static async Task<bool> ConfirmLinesAsync(
        IDialogService dialogs,
        string title,
        IReadOnlyList<ConfigSaveSummaryDialog.SummaryLine> lines,
        string? note = null,
        string confirmText = "确认保存")
    {
        var parameters = new DialogParameters
        {
            ["Title"] = title,
            ["Lines"] = lines,
            ["Note"] = note,
            ["ConfirmText"] = confirmText
        };
        var dialog = await dialogs.ShowAsync<ConfigSaveSummaryDialog>(title, parameters, SummaryOptions);
        if (dialog is null)
        {
            return false;
        }

        var result = await dialog.Result;
        return result is not null && !result.Canceled && result.Data is true;
    }

    private static IReadOnlyList<T> Upsert<T>(IReadOnlyList<T> source, T item, Func<T, int> idOf, int itemId)
    {
        var list = source.ToList();
        var index = itemId > 0 ? list.FindIndex(existing => idOf(existing) == itemId) : -1;
        if (index >= 0)
        {
            list[index] = item;
        }
        else
        {
            list.Add(item);
        }

        return list;
    }

    private static int? ActiveIdAfter(AppConfigurationSnapshot baseline, IReadOnlyList<Recipe> recipes)
    {
        var activeId = baseline.ActiveRecipe?.Id ?? baseline.Settings.ActiveRecipeId;
        if (activeId is null)
        {
            return null;
        }

        var active = recipes.FirstOrDefault(recipe => recipe.Id == activeId);
        return active is { Enabled: true } ? active.Id : null;
    }

    private static AppConfigurationSnapshot Rebuild(
        AppConfigurationSnapshot baseline,
        IReadOnlyList<PlcConnection>? plcs = null,
        IReadOnlyList<Station>? stations = null,
        IReadOnlyList<Recipe>? recipes = null,
        bool activeChanged = false,
        int? activeRecipeId = null)
    {
        var nextRecipes = recipes ?? baseline.Recipes;
        var nextActive = activeChanged
            ? (activeRecipeId is { } id ? nextRecipes.FirstOrDefault(recipe => recipe.Id == id && recipe.Enabled) : null)
            : baseline.ActiveRecipe;
        var settings = activeChanged ? CloneEntity(baseline.Settings) : baseline.Settings;
        if (activeChanged && settings.ActiveRecipeId != nextActive?.Id)
        {
            settings.ActiveRecipeId = nextActive?.Id;
        }

        return new AppConfigurationSnapshot
        {
            Settings = settings,
            PlcConnections = plcs ?? baseline.PlcConnections,
            Stations = stations ?? baseline.Stations,
            Recipes = nextRecipes,
            ActiveRecipe = nextActive,
            Version = baseline.Version,
            ConfigurationRevisionId = baseline.ConfigurationRevisionId
        };
    }
}
