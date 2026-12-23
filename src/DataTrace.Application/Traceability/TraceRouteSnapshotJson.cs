using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataTrace.Application.Traceability;

/// <summary>
/// 工艺路线快照的序列化格式：会话开始时把当时的工站顺序固化下来。
/// </summary>
/// <remarks>
/// 单独存一份而不是从配方快照里翻，是因为配方快照的形状会随版本演进
/// （v1 只有限值覆盖行），而"这条产线当时是哪几个站、按什么顺序"必须一直读得出来。
/// 存的是精简后的工站清单，不含点位与曲线，历史月库里的体积也可控。
/// </remarks>
public static class TraceRouteSnapshotJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    /// <summary>把工站路线序列化成快照 JSON（按顺序 + Id 稳定排序）。</summary>
    public static string Serialize(IEnumerable<TraceRouteStation> stations)
    {
        var ordered = stations
            .OrderBy(x => x.Sequence)
            .ThenBy(x => x.Id)
            .Select(x => new TraceRouteStation(x.Id, x.Code, x.Name, x.Sequence))
            .ToList();
        return JsonSerializer.Serialize(ordered, Options);
    }

    /// <summary>
    /// 解析路线快照 JSON；格式不认识或内容损坏时返回空集合（宁可"无法确认"，不要给错路线）。
    /// </summary>
    public static IReadOnlyList<TraceRouteStation> TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<TraceRouteStation>>(json, Options);
            if (parsed is null)
            {
                return [];
            }

            return parsed
                .Where(x => x.Id > 0)
                .OrderBy(x => x.Sequence)
                .ThenBy(x => x.Id)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
