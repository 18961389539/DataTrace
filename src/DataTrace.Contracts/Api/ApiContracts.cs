namespace DataTrace.Contracts.Api;

public static class ApiVersions
{
    public const string V1 = "1.0";
    public static readonly IReadOnlyList<string> Supported = [V1];
    public const string VersionHeader = "Api-Version";
    public const string SupportedVersionsHeader = "X-Api-Supported-Versions";
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string ApiKeyHeader = "X-Api-Key";
}

/// <summary>标准化 REST API 游标分页响应信封（V1）。</summary>
[ContractVersion(ContractVersions.V1)]
public sealed record CursorPageResponse<T>(
    string ContractVersion,
    IReadOnlyList<T> Items,
    int Total,
    int Take,
    string? NextCursor,
    bool HasMore) : IVersionedContract
{
    public static CursorPageResponse<T> Create(
        IReadOnlyList<T> items,
        int total,
        int take,
        string? nextCursor)
        => new(
            ContractVersions.V1,
            items,
            total,
            take,
            nextCursor,
            nextCursor is not null);
}

/// <summary>标准化 REST API 单体/操作响应信封（V1）。</summary>
[ContractVersion(ContractVersions.V1)]
public sealed record ApiResponse<T>(
    string ContractVersion,
    T Data,
    string TraceId,
    IReadOnlyList<string> Warnings) : IVersionedContract
{
    public static ApiResponse<T> Ok(T data, string traceId, IEnumerable<string>? warnings = null)
        => new(
            ContractVersions.V1,
            data,
            traceId,
            warnings is null ? [] : warnings.ToList());
}
