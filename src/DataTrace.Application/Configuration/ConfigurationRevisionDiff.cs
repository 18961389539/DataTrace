using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataTrace.Application.Configuration;

/// <summary>配置修订的路径级完整差异（与历史 DiffJson 形状保持兼容，供页面差异查看与回滚确认使用）。</summary>
public static class ConfigurationRevisionDiff
{
    public static string Build(string? previousJson, string currentJson, long? previousRevisionId)
    {
        var changes = new List<object>();
        var previous = previousJson is null ? null : JsonNode.Parse(previousJson);
        var current = JsonNode.Parse(currentJson);
        AddDiff(previous, current, "$", changes);
        return JsonSerializer.Serialize(
            new { previousRevisionId, changes },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false });
    }

    private static void AddDiff(JsonNode? before, JsonNode? after, string path, List<object> changes)
    {
        if (JsonNode.DeepEquals(before, after)) return;
        if (before is JsonObject beforeObject && after is JsonObject afterObject)
        {
            foreach (var key in beforeObject.Select(x => x.Key)
                         .Union(afterObject.Select(x => x.Key), StringComparer.Ordinal)
                         .OrderBy(x => x, StringComparer.Ordinal))
            {
                AddDiff(beforeObject[key], afterObject[key], $"{path}.{key}", changes);
            }

            return;
        }

        if (before is JsonArray beforeArray && after is JsonArray afterArray)
        {
            var count = Math.Max(beforeArray.Count, afterArray.Count);
            for (var i = 0; i < count; i++)
            {
                AddDiff(i < beforeArray.Count ? beforeArray[i] : null, i < afterArray.Count ? afterArray[i] : null,
                    $"{path}[{i}]", changes);
            }

            return;
        }

        changes.Add(new { path, before = before?.DeepClone(), after = after?.DeepClone() });
    }
}
