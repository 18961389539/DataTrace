using System.Text.Json;
using DataTrace.Contracts;
using Microsoft.AspNetCore.WebUtilities;

namespace DataTrace.Api;

/// <summary>REST API 游标分页工具：对偏移量进行 Base64Url 不透明编码。</summary>
public static class ApiCursor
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
            throw new DataTraceApiException(ApiErrorCodes.Validation, "分页游标 cursor 无效，请从第一页重新查询。");
        }
    }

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
