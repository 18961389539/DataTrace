using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Snapshots;

namespace DataTrace.Application.Configuration;

/// <summary>配置快照序列化/浅层工具：与修订落库使用同一套 JSON 形状。</summary>
public static class ConfigurationSnapshotJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        WriteIndented = false
    };

    public static readonly JsonSerializerOptions IndentedOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        WriteIndented = true
    };

    public static string Serialize<T>(T value, bool indented = false)
        => JsonSerializer.Serialize(value, indented ? IndentedOptions : Options);

    public static T? Deserialize<T>(string? json)
        => string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, Options);

    /// <summary>深拷贝整份配置快照，供"保存前预览/草稿"在不污染共享只读快照的前提下编辑候选配置。</summary>
    public static AppConfigurationSnapshot Clone(AppConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var cloned = Deserialize<AppConfigurationSnapshot>(Serialize(snapshot)) ?? new AppConfigurationSnapshot();
        var activeId = snapshot.ActiveRecipe?.Id ?? snapshot.Settings?.ActiveRecipeId;
        var active = activeId is { } id ? cloned.Recipes.FirstOrDefault(x => x.Id == id) : null;
        return new AppConfigurationSnapshot
        {
            Settings = cloned.Settings ?? new SystemSettings(),
            PlcConnections = cloned.PlcConnections ?? [],
            Stations = cloned.Stations ?? [],
            Recipes = cloned.Recipes ?? [],
            ActiveRecipe = active is { Enabled: true } ? active : null,
            Version = cloned.Version,
            ConfigurationRevisionId = cloned.ConfigurationRevisionId,
            ConfigurationOperator = cloned.ConfigurationOperator ?? snapshot.ConfigurationOperator
        };
    }
}

/// <summary>打包服务端保存的规范 JSON 哈希工具。</summary>
public static class ConfigurationHash
{
    private static readonly JsonSerializerOptions HashOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static string Sha256<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, HashOptions);
        return Sha256(json);
    }

    public static string Sha256(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>
/// 拆分后的不可变配置快照组件集合：设备连接、工站点位、配方、限值、报警、算法，外加系统参数。
/// 采集记录只保存配置修订号，读取修订时由本对象提供该版本当时完整的判定依据。
/// </summary>
public sealed record ConfigurationSnapshotBundle(
    string ContentHash,
    ConfigurationSystemSnapshot System,
    DeviceConnectionSnapshot Devices,
    StationPointSnapshot Stations,
    RecipeCatalogSnapshot Recipes,
    LimitSnapshot Limits,
    AlarmSnapshot Alarms,
    AlgorithmSnapshot Algorithm)
{
    public int SchemaVersion => 1;
}

public sealed record ConfigurationSystemSnapshot(
    int Id,
    int ScanIntervalMs,
    int WriteRetryCount,
    int WriteRetryDelayMs,
    int RetentionYears,
    int AuditRetentionYears,
    string CurveRootPath,
    string SpoolPath,
    string RuntimeDbPath,
    bool CollectEnabled,
    bool MesEnabled,
    string? MesEndpoint,
    int MesTimeoutSeconds,
    bool SimulatorAutoRun,
    int SimulatorIntervalMs,
    int SimulatorNgPercent,
    int SimulatorPalletPool,
    int? ActiveRecipeId,
    int ShiftStartHour,
    int ShiftLengthHours,
    string? AlarmWebhookUrl,
    string BusinessTimeZoneId = "",
    MesReceiptMode MesReceiptMode = MesReceiptMode.LegacyHttp2xx,
    string MesSuccessField = "success",
    string MesBusinessCodeField = "code",
    string MesReceiptNoField = "receiptNo",
    string MesErrorMessageField = "message",
    string MesRetryableField = "retryable",
    string MesSuccessValues = "true,0,OK,SUCCESS",
    string MesAcceptedValues = "202,ACCEPTED,PENDING,PROCESSING",
    string? MesQueryEndpoint = null,
    int MesAcceptedTimeoutMinutes = 30);

public sealed record DeviceConnectionSnapshot(
    string ComponentHash,
    IReadOnlyList<PlcConnectionSnapshot> Connections);

public sealed record PlcConnectionSnapshot(
    int Id,
    string Name,
    PlcBrand Brand,
    string Host,
    int Port,
    int TimeoutMs,
    FloatWordOrder FloatWordOrder,
    bool StringHighByteFirst,
    int MergeGapWords,
    bool Enabled,
    string? Extra,
    HeartbeatSnapshot? Heartbeat,
    HandshakeAckMode HandshakeAckMode = HandshakeAckMode.ResultCode);

public sealed record HeartbeatSnapshot(
    string Address,
    int IntervalMs,
    HeartbeatMode Mode,
    bool Enabled);

public sealed record StationPointSnapshot(
    string ComponentHash,
    IReadOnlyList<StationSnapshot> Stations);

public sealed record StationSnapshot(
    int Id,
    int PlcConnectionId,
    string Code,
    string Name,
    int Sequence,
    bool IsFirstStation,
    bool IsLastStation,
    string TriggerAddress,
    short TriggerValue,
    string EventIdAddress,
    string ConfirmationRequestAddress,
    string ConfirmationAckAddress,
    string PalletCodeAddress,
    int PalletCodeLength,
    PlcDataType PalletCodeDataType,
    int PositionCount,
    bool Enabled,
    string DataFilePath,
    DataFileFormat DataFileFormat,
    IReadOnlyList<ProductPositionSnapshot> Positions,
    IReadOnlyList<TagPointSnapshot> Tags,
    string DataFileEventField = "",
    int DataFileStabilityWindowMs = 200,
    int DataFileMaxAgeMs = 300000,
    string AcquisitionStrategyJson = "",
    string DeviceStateAddress = "",
    string DeviceStateMapJson = "",
    string HeartbeatAddress = "");

public sealed record ProductPositionSnapshot(
    int Id,
    int Index,
    string Name,
    string? OccupiedAddress);

public sealed record TagPointSnapshot(
    int Id,
    int StationId,
    string Name,
    string Address,
    PlcDataType DataType,
    int Length,
    double Scale,
    double Offset,
    string? Unit,
    TagPurpose Purpose,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit,
    double? TargetValue,
    bool IsRequired,
    int PositionIndex,
    bool Enabled,
    TagDataSource Source,
    int? SpcRuleMask,
    double? ControlCenterLine,
    double? ControlUpperLimit,
    double? ControlLowerLimit,
    int? ControlSampleCount,
    DateTime? ControlCapturedAt,
    string? ControlCapturedBy);

public sealed record RecipeCatalogSnapshot(
    string ComponentHash,
    IReadOnlyList<RecipeSnapshotItem> Recipes,
    int? ActiveRecipeId,
    string? ActiveRecipeCode);

public sealed record RecipeSnapshotItem(
    int Id,
    string Code,
    string Name,
    string? Model,
    bool Enabled,
    string? Remark,
    string? PreviousCodes);

public sealed record LimitSnapshot(
    string ComponentHash,
    IReadOnlyList<TagDefaultLimitSnapshot> TagDefaults,
    IReadOnlyList<RecipeLimitSnapshot> RecipeOverrides,
    IReadOnlyList<EffectiveLimitSnapshot> EffectiveLimits);

public sealed record TagDefaultLimitSnapshot(
    int TagId,
    string StationCode,
    int StationId,
    string TagName,
    bool Enabled,
    TagPurpose Purpose,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit,
    double? TargetValue);

public sealed record RecipeLimitSnapshot(
    int Id,
    int RecipeId,
    string RecipeCode,
    int TagId,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit,
    double? TargetValue);

public sealed record EffectiveLimitSnapshot(
    int RecipeId,
    string RecipeCode,
    int TagId,
    string StationCode,
    string TagName,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit,
    double? TargetValue,
    bool FromRecipeOverride);

public sealed record AlarmSnapshot(
    string ComponentHash,
    IReadOnlyList<StationAlarmSnapshot> Alarms);

public sealed record StationAlarmSnapshot(
    int Id,
    int StationId,
    string StationCode,
    string Name,
    bool Enabled,
    int? TagDefinitionId,
    StationAlarmCompare Compare,
    double? Limit,
    int SampleIntervalMs,
    string? Remark,
    string? PlcAddress = null,
    bool TriggerWhenTrue = true,
    AlarmSeverity Severity = AlarmSeverity.Critical);

public sealed record AlgorithmSnapshot(
    string ComponentHash,
    string EvaluatorVersion,
    string SpcRulesVersion,
    string CurveFeatureVersion,
    string CurveTemplateVersion,
    IReadOnlyDictionary<string, string> CalculationParameters,
    IReadOnlyList<CurveDefinitionSnapshot> Curves,
    string QualityRuleDigest);

public sealed record CurveDefinitionSnapshot(
    int Id,
    int StationId,
    string StationCode,
    string Code,
    string Name,
    int PointCount,
    int PositionIndex,
    bool Enabled,
    IReadOnlyList<CurveSeriesSnapshot> Series,
    IReadOnlyList<CurveCriterionSnapshot> Criteria);

public sealed record CurveSeriesSnapshot(
    int Id,
    string Name,
    SeriesRole Role,
    string StartAddress,
    PlcDataType DataType,
    int StrideWords,
    double Scale,
    double Offset,
    string? Unit);

public sealed record CurveCriterionSnapshot(
    int Id,
    string SeriesName,
    bool Enabled,
    double? PeakMin,
    double? PeakMax,
    double? MeanMin,
    double? MeanMax,
    double? AreaMin,
    double? AreaMax,
    double? RiseSlopeMin,
    double? RiseSlopeMax,
    double? HoldSlopeMin,
    double? HoldSlopeMax,
    double? FallRatioMax,
    double? MaxStepMax,
    double? StdDevMax,
    int? OscillationMax);

/// <summary>从完整配置快照构建拆分快照组件；所有集合按稳定主键/业务键排序，保证摘要可复现。</summary>
public static class ConfigurationSnapshotComponents
{
    public static ConfigurationSnapshotBundle Build(AppConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var settings = snapshot.Settings ?? new SystemSettings();
        var system = ToSystem(settings);

        var plcs = (snapshot.PlcConnections ?? [])
            .Where(x => x is not null)
            .OrderBy(x => x.Id)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .Select(ToPlc)
            .ToList();
        var devices = new DeviceConnectionSnapshot("", plcs);
        devices = devices with { ComponentHash = ConfigurationHash.Sha256(plcs) };

        var stationsOrdered = (snapshot.Stations ?? [])
            .Where(x => x is not null)
            .OrderBy(x => x.Sequence)
            .ThenBy(x => x.Id)
            .ToList();
        var stationSnapshots = stationsOrdered.Select(ToStation).ToList();
        var stations = new StationPointSnapshot("", stationSnapshots);
        stations = stations with { ComponentHash = ConfigurationHash.Sha256(stationSnapshots) };

        var recipesOrdered = (snapshot.Recipes ?? [])
            .Where(x => x is not null)
            .OrderBy(x => x.Id)
            .ToList();
        var active = snapshot.ActiveRecipe ?? (settings.ActiveRecipeId is { } activeId
            ? recipesOrdered.FirstOrDefault(x => x.Id == activeId && x.Enabled)
            : null);
        var recipeItems = recipesOrdered.Select(ToRecipe).ToList();
        var recipes = new RecipeCatalogSnapshot("", recipeItems, settings.ActiveRecipeId, active?.Code);
        recipes = recipes with { ComponentHash = ConfigurationHash.Sha256(recipeItems) };

        var limits = BuildLimits(stationsOrdered, recipesOrdered);
        var alarms = BuildAlarms(stationsOrdered);
        var curves = BuildCurves(stationsOrdered);
        var algorithm = BuildAlgorithm(curves, stationSnapshots);

        var draft = new ConfigurationSnapshotBundle(
            "",
            system,
            devices,
            stations,
            recipes,
            limits,
            alarms,
            algorithm);
        return draft with { ContentHash = ConfigurationHash.Sha256(draft) };
    }

    public static ConfigurationSnapshotBundle FromJson(string? componentsJson, AppConfigurationSnapshot? fallbackSnapshot = null)
    {
        if (!string.IsNullOrWhiteSpace(componentsJson))
        {
            var parsed = ConfigurationSnapshotJson.Deserialize<ConfigurationSnapshotBundle>(componentsJson);
            if (parsed is not null && !string.IsNullOrEmpty(parsed.ContentHash))
            {
                return parsed;
            }
        }

        return Build(fallbackSnapshot ?? new AppConfigurationSnapshot());
    }

    private static ConfigurationSystemSnapshot ToSystem(SystemSettings s)
        => new(
            s.Id,
            s.ScanIntervalMs,
            s.WriteRetryCount,
            s.WriteRetryDelayMs,
            s.RetentionYears,
            s.AuditRetentionYears,
            s.CurveRootPath,
            s.SpoolPath,
            s.RuntimeDbPath,
            s.CollectEnabled,
            s.MesEnabled,
            s.MesEndpoint,
            s.MesTimeoutSeconds,
            s.SimulatorAutoRun,
            s.SimulatorIntervalMs,
            s.SimulatorNgPercent,
            s.SimulatorPalletPool,
            s.ActiveRecipeId,
            s.ShiftStartHour,
            s.ShiftLengthHours,
            s.AlarmWebhookUrl,
            s.BusinessTimeZoneId,
            s.MesReceiptMode,
            s.MesSuccessField,
            s.MesBusinessCodeField,
            s.MesReceiptNoField,
            s.MesErrorMessageField,
            s.MesRetryableField,
            s.MesSuccessValues,
            s.MesAcceptedValues,
            s.MesQueryEndpoint,
            s.MesAcceptedTimeoutMinutes);

    private static PlcConnectionSnapshot ToPlc(PlcConnection p)
        => new(
            p.Id,
            p.Name,
            p.Brand,
            p.Host,
            p.Port,
            p.TimeoutMs,
            p.FloatWordOrder,
            p.StringHighByteFirst,
            p.MergeGapWords,
            p.Enabled,
            p.Extra,
            p.Heartbeat is { } h
                ? new HeartbeatSnapshot(h.Address, h.IntervalMs, h.Mode, h.Enabled)
                : null,
            p.HandshakeAckMode);

    private static StationSnapshot ToStation(Station s)
        => new(
            s.Id,
            s.PlcConnectionId,
            s.Code,
            s.Name,
            s.Sequence,
            s.IsFirstStation,
            s.IsLastStation,
            s.TriggerAddress,
            s.TriggerValue,
            s.EventIdAddress,
            s.ConfirmationRequestAddress,
            s.ConfirmationAckAddress,
            s.PalletCodeAddress,
            s.PalletCodeLength,
            s.PalletCodeDataType,
            s.PositionCount,
            s.Enabled,
            s.DataFilePath,
            s.DataFileFormat,
            (s.Positions ?? [])
                .OrderBy(x => x.Index)
                .ThenBy(x => x.Id)
                .Select(x => new ProductPositionSnapshot(x.Id, x.Index, x.Name, x.OccupiedAddress))
                .ToList(),
            (s.Tags ?? [])
                .OrderBy(x => x.Id)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .Select(ToTag)
                .ToList(),
            s.DataFileEventField,
            s.DataFileStabilityWindowMs,
            s.DataFileMaxAgeMs,
            s.AcquisitionStrategyJson ?? "",
            s.DeviceStateAddress ?? "",
            s.DeviceStateMapJson ?? "",
            s.HeartbeatAddress ?? "");

    private static TagPointSnapshot ToTag(TagDefinition t)
        => new(
            t.Id,
            t.StationId,
            t.Name,
            t.Address,
            t.DataType,
            t.Length,
            t.Scale,
            t.Offset,
            t.Unit,
            t.Purpose,
            t.LowerLimit,
            t.UpperLimit,
            t.WarningLowerLimit,
            t.WarningUpperLimit,
            t.TargetValue,
            t.IsRequired,
            t.PositionIndex,
            t.Enabled,
            t.Source,
            t.SpcRuleMask,
            t.ControlCenterLine,
            t.ControlUpperLimit,
            t.ControlLowerLimit,
            t.ControlSampleCount,
            t.ControlCapturedAt,
            t.ControlCapturedBy);

    private static RecipeSnapshotItem ToRecipe(Recipe r)
        => new(r.Id, r.Code, r.Name, r.Model, r.Enabled, r.Remark, r.PreviousCodes);

    private static LimitSnapshot BuildLimits(IReadOnlyList<Station> stations, IReadOnlyList<Recipe> recipes)
    {
        var tags = stations.SelectMany(s => (s.Tags ?? []).Select(t => (Station: s, Tag: t)))
            .OrderBy(x => x.Station.Sequence)
            .ThenBy(x => x.Tag.Id)
            .ToList();

        var tagDefaults = tags.Select(x => new TagDefaultLimitSnapshot(
                x.Tag.Id,
                x.Station.Code,
                x.Station.Id,
                x.Tag.Name,
                x.Tag.Enabled,
                x.Tag.Purpose,
                x.Tag.LowerLimit,
                x.Tag.UpperLimit,
                x.Tag.WarningLowerLimit,
                x.Tag.WarningUpperLimit,
                x.Tag.TargetValue))
            .ToList();

        var overrides = recipes
            .SelectMany(r => (r.Limits ?? []).Select(l => new RecipeLimitSnapshot(
                l.Id,
                r.Id,
                r.Code,
                l.TagId,
                l.LowerLimit,
                l.UpperLimit,
                l.WarningLowerLimit,
                l.WarningUpperLimit,
                l.TargetValue)))
            .OrderBy(x => x.RecipeId)
            .ThenBy(x => x.TagId)
            .ToList();

        var effective = new List<EffectiveLimitSnapshot>();
        foreach (var recipe in recipes.OrderBy(x => x.Id))
        {
            foreach (var (station, tag) in tags.Where(x => RecipeLimitScope.CanOverride(x.Tag)))
            {
                var limit = RecipeLimitResolver.Resolve(tag, recipe);
                effective.Add(new EffectiveLimitSnapshot(
                    recipe.Id,
                    recipe.Code,
                    tag.Id,
                    station.Code,
                    tag.Name,
                    limit.Lower,
                    limit.Upper,
                    limit.WarningLower,
                    limit.WarningUpper,
                    limit.Target,
                    RecipeLimitResolver.FindOverride(recipe, tag.Id) is not null));
            }
        }

        var snapshot = new LimitSnapshot("", tagDefaults, overrides, effective);
        return snapshot with { ComponentHash = ConfigurationHash.Sha256(new { tagDefaults, overrides, effective }) };
    }

    private static AlarmSnapshot BuildAlarms(IReadOnlyList<Station> stations)
    {
        var alarms = stations
            .SelectMany(s => (s.Alarms ?? []).Select(a => new StationAlarmSnapshot(
                a.Id,
                s.Id,
                s.Code,
                a.Name,
                a.Enabled,
                a.TagDefinitionId,
                a.Compare,
                a.Limit,
                a.SampleIntervalMs,
                a.Remark,
                a.PlcAddress,
                a.TriggerWhenTrue,
                a.Severity)))
            .OrderBy(x => x.StationId)
            .ThenBy(x => x.Id)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToList();
        return new AlarmSnapshot(ConfigurationHash.Sha256(alarms), alarms);
    }

    private static List<(int StationId, string StationCode, CurveDefinitionSnapshot Curve)> BuildCurveEntries(
        IReadOnlyList<Station> stations)
        => stations
            .SelectMany(s => (s.Curves ?? []).Select(c => (StationId: s.Id, StationCode: s.Code, Curve: ToCurve(s.Code, c))))
            .OrderBy(x => x.Curve.Id)
            .ThenBy(x => x.StationCode, StringComparer.Ordinal)
            .ThenBy(x => x.Curve.Code, StringComparer.Ordinal)
            .ToList();

    private static List<CurveDefinitionSnapshot> BuildCurves(IReadOnlyList<Station> stations)
        => BuildCurveEntries(stations).Select(x => x.Curve).ToList();

    private static CurveDefinitionSnapshot ToCurve(string stationCode, CurveDefinition c)
        => new(
            c.Id,
            c.StationId,
            stationCode,
            c.Code,
            c.Name,
            c.PointCount,
            c.PositionIndex,
            c.Enabled,
            (c.Series ?? [])
                .OrderBy(x => x.Id)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .Select(x => new CurveSeriesSnapshot(
                    x.Id, x.Name, x.Role, x.StartAddress, x.DataType, x.StrideWords, x.Scale, x.Offset, x.Unit))
                .ToList(),
            (c.Criteria ?? [])
                .OrderBy(x => x.Id)
                .ThenBy(x => x.SeriesName, StringComparer.Ordinal)
                .Select(x => new CurveCriterionSnapshot(
                    x.Id, x.SeriesName, x.Enabled,
                    x.PeakMin, x.PeakMax, x.MeanMin, x.MeanMax, x.AreaMin, x.AreaMax,
                    x.RiseSlopeMin, x.RiseSlopeMax, x.HoldSlopeMin, x.HoldSlopeMax,
                    x.FallRatioMax, x.MaxStepMax, x.StdDevMax, x.OscillationMax))
                .ToList());

    private static AlgorithmSnapshot BuildAlgorithm(
        IReadOnlyList<CurveDefinitionSnapshot> curves,
        IReadOnlyList<StationSnapshot> stations)
    {
        var parameters = new SortedDictionary<string, string>(
            EvaluationParameterDefaults.Create().ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal),
            StringComparer.Ordinal);
        var qualityRuleSource = new
        {
            tags = stations.SelectMany(s => s.Tags).OrderBy(x => x.Id).Select(t => new
            {
                t.Id,
                t.Enabled,
                t.Purpose,
                t.Unit,
                t.Scale,
                t.Offset,
                t.LowerLimit,
                t.UpperLimit,
                t.WarningLowerLimit,
                t.WarningUpperLimit,
                t.TargetValue,
                t.SpcRuleMask,
                t.ControlCenterLine,
                t.ControlUpperLimit,
                t.ControlLowerLimit,
                t.ControlSampleCount
            }),
            curves
        };
        var qualityRuleDigest = ConfigurationHash.Sha256(qualityRuleSource);
        var snapshot = new AlgorithmSnapshot(
            "",
            EvaluationVersions.Evaluator,
            EvaluationVersions.SpcRules,
            EvaluationVersions.CurveFeature,
            EvaluationVersions.CurveTemplate,
            new SortedDictionary<string, string>(parameters, StringComparer.Ordinal),
            curves,
            qualityRuleDigest);
        return snapshot with
        {
            ComponentHash = ConfigurationHash.Sha256(new
            {
                snapshot.EvaluatorVersion,
                snapshot.SpcRulesVersion,
                snapshot.CurveFeatureVersion,
                snapshot.CurveTemplateVersion,
                snapshot.CalculationParameters,
                snapshot.Curves,
                snapshot.QualityRuleDigest
            })
        };
    }

    /// <summary>供界面/测试生成稳定可读的组件摘要文本。</summary>
    public static string DescribeHash(ConfigurationSnapshotBundle bundle)
        => $"v1:{bundle.ContentHash[..Math.Min(16, bundle.ContentHash.Length)]}";
}
