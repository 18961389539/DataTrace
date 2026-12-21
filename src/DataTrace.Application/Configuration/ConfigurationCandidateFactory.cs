using DataTrace.Domain.Entities;

namespace DataTrace.Application.Configuration;

/// <summary>把一次常规保存命令映射为候选配置快照，用于在落库前统一做影响分级与双审拦截。</summary>
public static class ConfigurationCandidateFactory
{
    public static AppConfigurationSnapshot Clone(AppConfigurationSnapshot source)
        => ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(ConfigurationSnapshotJson.Serialize(source))
           ?? throw new InvalidOperationException("无法克隆配置快照");

    public static AppConfigurationSnapshot WithStation(AppConfigurationSnapshot source, Station station)
    {
        var snapshot = Clone(source);
        var copy = CloneEntity(station);
        var stations = snapshot.Stations.ToList();
        var index = stations.FindIndex(x => x.Id == copy.Id && copy.Id > 0);
        if (index >= 0)
        {
            stations[index] = copy;
        }
        else
        {
            if (copy.Id <= 0) copy.Id = stations.Count == 0 ? 1 : stations.Max(x => x.Id) + 1;
            stations.Add(copy);
        }

        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithoutStation(AppConfigurationSnapshot source, int id)
    {
        var snapshot = Clone(source);
        return WithStations(snapshot, snapshot.Stations.Where(x => x.Id != id).ToList());
    }

    public static AppConfigurationSnapshot WithTag(AppConfigurationSnapshot source, TagDefinition tag)
    {
        var snapshot = Clone(source);
        var copy = CloneEntity(tag);
        var stations = snapshot.Stations.Select(station =>
        {
            if (station.Id != copy.StationId) return station;
            var tags = station.Tags.ToList();
            var index = tags.FindIndex(x => x.Id == copy.Id && copy.Id > 0);
            if (index >= 0) tags[index] = copy;
            else
            {
                if (copy.Id <= 0) copy.Id = tags.Count == 0 ? 1 : tags.Max(x => x.Id) + 1;
                tags.Add(copy);
            }

            station.Tags = tags;
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithoutTag(AppConfigurationSnapshot source, int id)
    {
        var snapshot = Clone(source);
        var stations = snapshot.Stations.Select(station =>
        {
            station.Tags = station.Tags.Where(x => x.Id != id).ToList();
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithCurve(AppConfigurationSnapshot source, CurveDefinition curve)
    {
        var snapshot = Clone(source);
        var copy = CloneEntity(curve);
        var stations = snapshot.Stations.Select(station =>
        {
            if (station.Id != copy.StationId) return station;
            var curves = station.Curves.ToList();
            var index = curves.FindIndex(x => x.Id == copy.Id && copy.Id > 0);
            if (index >= 0) curves[index] = copy;
            else
            {
                if (copy.Id <= 0) copy.Id = curves.Count == 0 ? 1 : curves.Max(x => x.Id) + 1;
                curves.Add(copy);
            }

            station.Curves = curves;
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithoutCurve(AppConfigurationSnapshot source, int id)
    {
        var snapshot = Clone(source);
        var stations = snapshot.Stations.Select(station =>
        {
            station.Curves = station.Curves.Where(x => x.Id != id).ToList();
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithCurveCriteria(
        AppConfigurationSnapshot source,
        int curveId,
        IReadOnlyList<CurveCriterion> criteria)
    {
        var snapshot = Clone(source);
        var copies = criteria.Select(CloneEntity).ToList();
        var stations = snapshot.Stations.Select(station =>
        {
            station.Curves = station.Curves.Select(curve =>
            {
                if (curve.Id == curveId) curve.Criteria = copies;
                return curve;
            }).ToList();
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithAlarm(AppConfigurationSnapshot source, StationAlarmDefinition alarm)
    {
        var snapshot = Clone(source);
        var copy = CloneEntity(alarm);
        var stations = snapshot.Stations.Select(station =>
        {
            if (station.Id != copy.StationId) return station;
            var alarms = station.Alarms.ToList();
            var index = alarms.FindIndex(x => x.Id == copy.Id && copy.Id > 0);
            if (index >= 0) alarms[index] = copy;
            else
            {
                if (copy.Id <= 0) copy.Id = alarms.Count == 0 ? 1 : alarms.Max(x => x.Id) + 1;
                alarms.Add(copy);
            }

            station.Alarms = alarms;
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithoutAlarm(AppConfigurationSnapshot source, int id)
    {
        var snapshot = Clone(source);
        var stations = snapshot.Stations.Select(station =>
        {
            station.Alarms = station.Alarms.Where(x => x.Id != id).ToList();
            return station;
        }).ToList();
        return WithStations(snapshot, stations);
    }

    public static AppConfigurationSnapshot WithRecipe(AppConfigurationSnapshot source, Recipe recipe)
    {
        var snapshot = Clone(source);
        var copy = CloneEntity(recipe);
        var recipes = snapshot.Recipes.ToList();
        var index = recipes.FindIndex(x => x.Id == copy.Id && copy.Id > 0);
        if (index >= 0) recipes[index] = copy;
        else
        {
            if (copy.Id <= 0) copy.Id = recipes.Count == 0 ? 1 : recipes.Max(x => x.Id) + 1;
            recipes.Add(copy);
        }

        return WithRecipes(snapshot, recipes);
    }

    public static AppConfigurationSnapshot WithRecipeLimits(
        AppConfigurationSnapshot source,
        int recipeId,
        IReadOnlyList<RecipeLimit> limits)
    {
        var snapshot = Clone(source);
        var copies = limits.Select(CloneEntity).ToList();
        var recipes = snapshot.Recipes.Select(recipe =>
        {
            if (recipe.Id == recipeId)
            {
                recipe.Limits = copies;
            }

            return recipe;
        }).ToList();
        return WithRecipes(snapshot, recipes);
    }

    public static AppConfigurationSnapshot WithoutRecipe(AppConfigurationSnapshot source, int id)
    {
        var snapshot = Clone(source);
        var recipes = snapshot.Recipes.Where(x => x.Id != id).ToList();
        return WithRecipes(snapshot, recipes);
    }

    public static AppConfigurationSnapshot WithActiveRecipe(AppConfigurationSnapshot source, int? recipeId)
    {
        var snapshot = Clone(source);
        snapshot.Settings.ActiveRecipeId = recipeId;
        return WithSettings(snapshot, snapshot.Settings);
    }

    public static AppConfigurationSnapshot WithPlc(AppConfigurationSnapshot source, PlcConnection connection)
    {
        var snapshot = Clone(source);
        var copy = CloneEntity(connection);
        var connections = snapshot.PlcConnections.ToList();
        var index = connections.FindIndex(x => x.Id == copy.Id && copy.Id > 0);
        if (index >= 0) connections[index] = copy;
        else
        {
            if (copy.Id <= 0) copy.Id = connections.Count == 0 ? 1 : connections.Max(x => x.Id) + 1;
            connections.Add(copy);
        }

        return WithConnections(snapshot, connections);
    }

    public static AppConfigurationSnapshot WithoutPlc(AppConfigurationSnapshot source, int id)
    {
        var snapshot = Clone(source);
        return WithConnections(snapshot, snapshot.PlcConnections.Where(x => x.Id != id).ToList());
    }

    public static AppConfigurationSnapshot WithSettings(AppConfigurationSnapshot source, SystemSettings settings)
    {
        var snapshot = Clone(source);
        var clonedSettings = CloneEntity(settings);
        var active = snapshot.Recipes.FirstOrDefault(x => x.Id == clonedSettings.ActiveRecipeId && x.Enabled);
        return new AppConfigurationSnapshot
        {
            Settings = clonedSettings,
            PlcConnections = snapshot.PlcConnections,
            Stations = snapshot.Stations,
            Recipes = snapshot.Recipes,
            ActiveRecipe = active,
            Version = snapshot.Version,
            ConfigurationRevisionId = snapshot.ConfigurationRevisionId
        };
    }

    private static AppConfigurationSnapshot WithStations(AppConfigurationSnapshot snapshot, List<Station> stations)
        => new()
        {
            Settings = snapshot.Settings,
            PlcConnections = snapshot.PlcConnections,
            Stations = stations,
            Recipes = snapshot.Recipes,
            ActiveRecipe = snapshot.ActiveRecipe,
            Version = snapshot.Version,
            ConfigurationRevisionId = snapshot.ConfigurationRevisionId
        };

    private static AppConfigurationSnapshot WithRecipes(
        AppConfigurationSnapshot snapshot,
        List<Recipe> recipes,
        Recipe? activeOverride = null)
        => new()
        {
            Settings = snapshot.Settings,
            PlcConnections = snapshot.PlcConnections,
            Stations = snapshot.Stations,
            Recipes = recipes,
            ActiveRecipe = activeOverride ?? recipes.FirstOrDefault(x => x.Id == snapshot.Settings.ActiveRecipeId && x.Enabled),
            Version = snapshot.Version,
            ConfigurationRevisionId = snapshot.ConfigurationRevisionId
        };

    private static AppConfigurationSnapshot WithConnections(
        AppConfigurationSnapshot snapshot,
        List<PlcConnection> connections)
        => new()
        {
            Settings = snapshot.Settings,
            PlcConnections = connections,
            Stations = snapshot.Stations,
            Recipes = snapshot.Recipes,
            ActiveRecipe = snapshot.ActiveRecipe,
            Version = snapshot.Version,
            ConfigurationRevisionId = snapshot.ConfigurationRevisionId
        };

    private static T CloneEntity<T>(T entity)
        => ConfigurationSnapshotJson.Deserialize<T>(ConfigurationSnapshotJson.Serialize(entity))
           ?? throw new InvalidOperationException($"无法克隆配置实体 {typeof(T).Name}");
}
