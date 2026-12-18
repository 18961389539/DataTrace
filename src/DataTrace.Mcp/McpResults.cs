using DataTrace.Mcp.Models;

namespace DataTrace.Mcp;

/// <summary>构造统一 MCP 工具返回外壳，并集中处理分页上限、截断标记与耗时。</summary>
public static class McpResults
{
    /// <summary>
    /// 构造成功返回。<paramref name="query"/> 传生效后的查询参数；<paramref name="dataFreshness"/>
    /// 缺省为生成时刻，传 <see cref="default"/> 表示尚无数据时间戳（输出空串）。
    /// </summary>
    public static McpToolResult<T> Ok<T>(
        McpCallContext call,
        T data,
        object? query = null,
        IReadOnlyList<string>? warnings = null,
        string? nextCursor = null,
        bool truncated = false,
        DateTime? dataFreshness = null,
        long? elapsedMs = null)
    {
        var generatedAt = call.Now;
        var generatedText = McpJson.FormatTimestamp(generatedAt);
        var freshnessText = dataFreshness is null
            ? generatedText
            : dataFreshness.Value == default ? "" : McpJson.FormatTimestamp(dataFreshness.Value);

        return new McpToolResult<T>(
            true,
            data,
            query ?? new Dictionary<string, object?>(),
            warnings ?? [],
            nextCursor,
            truncated,
            generatedText,
            freshnessText,
            elapsedMs ?? call.ElapsedMs,
            call.CorrelationId);
    }

    /// <summary>按固定上限钳制 take，超过上限时写入 warnings。</summary>
    public static int ClampTake(int take, int fallback, int max, ICollection<string> warnings)
    {
        var effective = take <= 0 ? fallback : Math.Clamp(take, 1, max);
        if (take > max)
        {
            warnings.Add($"take={take} 超过上限 {max}，已按 {max} 返回。");
        }
        return effective;
    }

    /// <summary>按上限截断集合，超过时写入 warnings 并置 truncated。</summary>
    public static IReadOnlyList<T> Cap<T>(
        IReadOnlyList<T> items,
        int max,
        string field,
        ICollection<string> warnings,
        ref bool truncated)
    {
        if (items.Count <= max)
        {
            return items;
        }
        truncated = true;
        warnings.Add($"{field} 共 {items.Count} 条，超过上限 {max}，仅返回前 {max} 条。");
        return items.Take(max).ToList();
    }
}
