namespace DataTrace.Mcp.Models;

/// <summary>所有 MCP 工具的统一返回外壳，固定字段，避免不同工具返回结构不一致。</summary>
public sealed record McpToolResult<T>(
    bool Success,
    T? Data,
    object? Query,
    IReadOnlyList<string> Warnings,
    string? NextCursor,
    bool Truncated,
    string GeneratedAt,
    string DataFreshness,
    long ElapsedMs,
    string TraceId);
