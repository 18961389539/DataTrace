using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>
/// MCP 分页游标：对偏移量做不透明编码，客户端只需回传上一页的 nextCursor，
/// 不再暴露 skip 语义，也不依赖底层查询是否原生支持游标。
/// </summary>
public static class McpCursor
{
    private const int CurrentVersion = 1;

    private sealed record State(int V, int Skip);

    public static string EncodeSkip(int skip)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new State(CurrentVersion, Math.Max(0, skip)));
        return WebEncoders.Base64UrlEncode(bytes);
    }

    public static int DecodeSkip(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return 0;
        }

        try
        {
            var bytes = WebEncoders.Base64UrlDecode(cursor.Trim());
            var state = JsonSerializer.Deserialize<State>(bytes);
            if (state is null || state.V != CurrentVersion || state.Skip < 0)
            {
                throw new FormatException("cursor 版本或偏移无效");
            }
            return state.Skip;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
        {
            throw new McpException("cursor 无效，请从第一页重新查询。");
        }
    }

    /// <summary>统一解析分页偏移：优先使用 cursor，兼容旧的 skip 入参。</summary>
    public static int ResolveSkip(string? cursor, int skip, ICollection<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return Math.Max(0, skip);
        }
        if (skip > 0)
        {
            warnings.Add("同时提供 cursor 与 skip 时以 cursor 为准。");
        }
        return DecodeSkip(cursor);
    }

    /// <summary>当前页之后还有数据时生成下一页游标；否则返回 null。</summary>
    public static string? NextSkipCursor(int skip, int returned, int total)
    {
        if (returned <= 0)
        {
            return null;
        }
        var next = skip + returned;
        return next < total ? EncodeSkip(next) : null;
    }
}
