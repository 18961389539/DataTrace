using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Traceability;

/// <summary>
/// 工艺路线来源：判定跳站/漏站时用的工站顺序是从哪里来的。
/// </summary>
/// <remarks>
/// 现场最常见的一条误报是"12 月 20 日新增了 ST025，回头查 12 月 1 日的产品却提示缺 ST025"——
/// 根因是用<b>当前</b>工站列表去回溯<b>历史</b>生产过程。所以路线来源必须分清楚，
/// 拿不准时只能说"无法确认"，不能硬报漏站。
/// </remarks>
public enum TraceRouteBasis
{
    /// <summary>无法还原：既没有会话冻结快照，也没有对应的配置修订。</summary>
    Unavailable = 0,

    /// <summary>会话开始时固化的工艺路线快照。</summary>
    SessionSnapshot = 1,

    /// <summary>采集记录引用的配置修订快照（采集时点的权威配置）。</summary>
    ConfigurationRevision = 2,

    /// <summary>当前启用工站：仅当配置自采集以来未变更时可信。</summary>
    CurrentConfiguration = 3
}

/// <summary>
/// 一次判定所依据的工艺路线。IsHistorical 为 false 时不能据此判定漏站/跳站。
/// </summary>
public sealed record TraceRouteResolution(
    IReadOnlyList<TraceRouteStation> Stations,
    TraceRouteBasis Basis,
    long? ConfigurationRevisionId,
    bool IsHistorical,
    string Description)
{
    /// <summary>路线可信，可以据此判定跳站/漏站。</summary>
    public bool CanJudgeCoverage => IsHistorical && Stations.Count > 0;
}

/// <summary>还原路线时可用的原始来源。</summary>
public sealed record TraceRouteInputs(
    /// <summary>会话开始时固化的工艺路线快照 JSON（可空）。</summary>
    string? SessionRouteSnapshot,

    /// <summary>会话配方快照 JSON（可空，v4 起内嵌完整配置图）。</summary>
    string? SessionRecipeSnapshot,

    /// <summary>配置修订的拆分快照 JSON（可空）。</summary>
    string? RevisionComponentsJson,

    /// <summary>配置修订的完整快照 JSON（可空）。</summary>
    string? RevisionSnapshotJson,

    /// <summary>当前已发布配置修订号（可空），用于判断配置是否变更过。</summary>
    long? CurrentPublishedRevisionId,

    /// <summary>当前启用工站（兜底用）。</summary>
    IReadOnlyList<TraceRouteStation> CurrentStations);

/// <summary>
/// 工艺路线还原器：把"当时到底走的是哪条路线"从多种来源里还原出来。
/// </summary>
/// <remarks>
/// 还原顺序（先权威、后兜底）：
/// <list type="number">
/// <item>会话开始时固化的工艺路线快照；</item>
/// <item>会话配方快照里内嵌的完整配置图（v4 起）；</item>
/// <item>采集记录引用的配置修订（ConfigurationRevisionId）——采集时点的完整配置图；</item>
/// <item>配置自采集以来未变更时，当前启用工站就是当时的路线；</item>
/// <item>以上都不可得 → 无法确认，不判定漏站/跳站。</item>
/// </list>
/// 解析只取判定需要的字段（id/编码/名称/顺序/启用），不把整张配置图反序列化出来。
/// </remarks>
public static class TraceRouteResolver
{
    /// <summary>
    /// 还原一条生产过程所用的工艺路线。
    /// </summary>
    /// <param name="records">该生产过程的采集记录（用于取配置修订号）。</param>
    /// <param name="inputs">可用的原始来源。</param>
    public static TraceRouteResolution Resolve(
        IReadOnlyList<CollectRecord> records,
        TraceRouteInputs inputs)
    {
        var revisionId = records
            .Select(x => x.ConfigurationRevisionId)
            .FirstOrDefault(x => x is > 0);

        var sessionRoute = TraceRouteSnapshotJson.TryParse(inputs.SessionRouteSnapshot);
        if (sessionRoute.Count > 0)
        {
            return new TraceRouteResolution(
                sessionRoute,
                TraceRouteBasis.SessionSnapshot,
                revisionId,
                IsHistorical: true,
                "按会话开始时固化的工艺路线快照还原");
        }

        var recipeStations = TraceRouteResolver.ParseSessionStations(inputs.SessionRecipeSnapshot);
        if (recipeStations.Count > 0)
        {
            return new TraceRouteResolution(
                recipeStations,
                TraceRouteBasis.SessionSnapshot,
                revisionId,
                IsHistorical: true,
                "按会话开始时冻结的工艺路线快照还原");
        }

        if (revisionId is > 0)
        {
            var stations = ParseRevisionStations(inputs.RevisionComponentsJson, inputs.RevisionSnapshotJson);
            if (stations.Count > 0)
            {
                return new TraceRouteResolution(
                    stations,
                    TraceRouteBasis.ConfigurationRevision,
                    revisionId,
                    IsHistorical: true,
                    $"按采集时配置修订 #{revisionId} 还原工艺路线");
            }
        }

        // 采集时的配置修订就是当前已发布的那一版：配置自采集以来没有变更，当前路线就是当时的路线。
        if (revisionId is > 0 && inputs.CurrentPublishedRevisionId == revisionId && inputs.CurrentStations.Count > 0)
        {
            return new TraceRouteResolution(
                inputs.CurrentStations,
                TraceRouteBasis.CurrentConfiguration,
                revisionId,
                IsHistorical: true,
                "配置自采集以来未变更，按当前工站路线还原");
        }

        return new TraceRouteResolution(
            inputs.CurrentStations,
            TraceRouteBasis.Unavailable,
            revisionId,
            IsHistorical: false,
            "历史工艺路线无法还原，无法确认是否存在跳站/漏站");
    }

    /// <summary>
    /// 从配置修订里取工站顺序（只取启用工站）。
    /// </summary>
    /// <remarks>
    /// 拆分快照（ComponentsJson）是结构化的首选来源；老修订没有拆分快照时退回完整快照 JSON。
    /// </remarks>
    public static IReadOnlyList<TraceRouteStation> ParseRevisionStations(string? componentsJson, string? snapshotJson)
    {
        if (!string.IsNullOrWhiteSpace(componentsJson))
        {
            try
            {
                var bundle = ConfigurationSnapshotJson
                    .Deserialize<ConfigurationSnapshotBundle>(componentsJson);
                if (bundle?.Stations?.Stations is { Count: > 0 } snapshots)
                {
                    var stations = snapshots
                        .Where(x => x.Enabled && x.Id > 0)
                        .OrderBy(x => x.Sequence)
                        .ThenBy(x => x.Id)
                        .Select(x => new TraceRouteStation(x.Id, x.Code ?? "", x.Name ?? "", x.Sequence))
                        .ToList();
                    if (stations.Count > 0)
                    {
                        return stations;
                    }
                }
            }
            catch (JsonException)
            {
                // 拆分快照损坏时继续尝试完整快照。
            }
        }

        // 完整快照的根节点就是配置图本身，工站数组在 "stations" 下。
        return ParseStationsFromConfigGraph(snapshotJson);
    }

    /// <summary>
    /// 从会话配方快照里取工站顺序（只取启用工站）。
    /// </summary>
    /// <remarks>
    /// v4 起的配方快照内嵌了完整配置图（"configuration" 段），字段名按 camelCase 序列化。
    /// 这里只读需要的几个字段，避免把整张配置图（含点位、曲线）反序列化出来。
    /// </remarks>
    public static IReadOnlyList<TraceRouteStation> ParseSessionStations(string? recipeSnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(recipeSnapshotJson))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(recipeSnapshotJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("configuration", out var configuration)
                || configuration.ValueKind != JsonValueKind.Object
                || !configuration.TryGetProperty("stations", out var stations))
            {
                return [];
            }

            return ReadStations(stations);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// 从配置图 JSON 根节点下取工站数组并解析成路线（只取启用工站）。
    /// </summary>
    public static IReadOnlyList<TraceRouteStation> ParseStationsFromConfigGraph(string? configGraphJson)
    {
        if (string.IsNullOrWhiteSpace(configGraphJson))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(configGraphJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("stations", out var stations))
            {
                return [];
            }

            return ReadStations(stations);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<TraceRouteStation> ReadStations(JsonElement stations)
    {
        if (stations.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<TraceRouteStation>();
        foreach (var station in stations.EnumerateArray())
        {
            if (station.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = ReadInt(station, "id");
            if (id <= 0)
            {
                continue;
            }

            if (!ReadBool(station, "enabled", defaultValue: true))
            {
                continue;
            }

            result.Add(new TraceRouteStation(
                id,
                ReadString(station, "code"),
                ReadString(station, "name"),
                ReadInt(station, "sequence")));
        }

        return result
            .OrderBy(x => x.Sequence)
            .ThenBy(x => x.Id)
            .ToList();
    }

    private static string ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static int ReadInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
            ? number
            : 0;

    private static bool ReadBool(JsonElement element, string name, bool defaultValue)
        => element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : defaultValue;
}
