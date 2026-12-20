namespace DataTrace.Mcp;

public sealed class McpOptions
{
    public const string SectionName = "Mcp";

    public bool Enabled { get; set; }
    public bool RequireHttps { get; set; } = true;
    public bool AllowInsecureHttp { get; set; }
    public bool AllowWrites { get; set; }
    public int MaxRangeDays { get; set; } = 31;
    public int MaxAuditRangeDays { get; set; } = 7;
    public int MaxPageSize { get; set; } = 100;
    public int MaxAggregationBuckets { get; set; } = 200;
    public int MaxTrendPoints { get; set; } = 500;
    public int MaxSpcSamples { get; set; } = 2000;
    public int RequestTimeoutSeconds { get; set; } = 30;
    public int WriteIdempotencyMinutes { get; set; } = 10;
    public int RateLimitPerMinute { get; set; } = 60;
    public int HeavyQueryConcurrency { get; set; } = 4;
    public int MaxConcurrentRequestsPerToken { get; set; } = 2;
    public long MaxQueryCost { get; set; } = 500_000;
    public bool MaskSensitiveFields { get; set; } = true;

    /// <summary>只读查询短缓存秒数；0 表示关闭缓存。默认 15 秒。</summary>
    public int CacheSeconds { get; set; } = 15;

    /// <summary>查询缓存最大条目数，超出后淘汰最旧条目。默认 256。</summary>
    public int CacheMaxEntries { get; set; } = 256;
}

public static class McpAuthentication
{
    public const string Scheme = "McpToken";
    public const string ScopeClaim = "scope";
    public const string TokenIdClaim = "token_id";
    public const string Path = "/mcp";
}

public static class McpPolicies
{
    public const string Read = "McpRead";
    public const string Engineer = "McpEngineer";
    public const string Admin = "McpAdmin";
    public const string Write = "McpWrite";
}
