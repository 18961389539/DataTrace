using System.Globalization;

namespace DataTrace.Application.Reporting;

/// <summary>报表查询缓存的配置（配置节 Reporting）。</summary>
public sealed class ReportCacheOptions
{
    public const string SectionName = "Reporting";

    /// <summary>是否启用报表结果缓存。</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>缓存有效期（秒）。到期后不再命中，必须重新计算。</summary>
    public int TtlSeconds { get; init; } = 60;

    /// <summary>最多保留的缓存项数，防止不同筛选条件把进程内存撑大。</summary>
    public int MaxEntries { get; init; } = 256;

    public ReportCacheOptions Normalize() => new()
    {
        Enabled = Enabled,
        TtlSeconds = Math.Clamp(TtlSeconds, 1, 3600),
        MaxEntries = Math.Clamp(MaxEntries, 8, 4096)
    };
}

/// <summary>报表结果的新鲜度信息：页面据此标记旧数据是否已过期。</summary>
public sealed record ReportFreshness(
    DateTime CachedAt,
    DateTime ExpiresAt,
    int ConfigVersion,
    bool IsFromCache)
{
    public bool IsExpired(DateTime now) => now < CachedAt || now >= ExpiresAt;

    /// <summary>配置版本变化后，即使未到 TTL 也必须视为过期，不能拿旧口径继续看。</summary>
    public bool IsStale(DateTime now, int currentConfigVersion)
        => IsExpired(now) || ConfigVersion != currentConfigVersion;
}

/// <summary>带新鲜度元数据的报表结果。</summary>
public interface IReportResultMetadata
{
    ReportFreshness? Freshness { get; set; }
}

/// <summary>单条缓存的报表结果。允许调用方查看过期项，以明确标记旧数据。</summary>
public sealed class ReportCacheEntry<T>
{
    public required string Key { get; init; }
    public required T Value { get; init; }
    public DateTime CachedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    public int ConfigVersion { get; init; }

    public bool IsExpired(DateTime now) => now < CachedAt || now >= ExpiresAt;

    public bool IsStale(DateTime now, int currentConfigVersion)
        => IsExpired(now) || ConfigVersion != currentConfigVersion;
}

public interface IReportResultCache
{
    /// <summary>只返回未过期的缓存；过期项不会作为查询结果返回。</summary>
    bool TryGet<T>(string key, DateTime now, out ReportCacheEntry<T>? entry);

    /// <summary>查看缓存项（含过期项），用于诊断与过期标记。</summary>
    bool TryPeek<T>(string key, out ReportCacheEntry<T>? entry);

    void Set<T>(string key, T value, DateTime cachedAt, TimeSpan ttl, int configVersion);

    void Invalidate(string? keyPrefix = null);

    int RemoveExpired(DateTime now);

    int Count { get; }
}

/// <summary>
/// 报表缓存键的统一构造：查询条件 + 配置版本。
/// 同一批条件在配置版本变化后必须落到不同键上，避免沿用旧口径结果。
/// </summary>
public static class ReportQueryKeys
{
    public static string Build(
        string report,
        DateTime from,
        DateTime to,
        int? stationId = null,
        string? recipeCode = null,
        int? tagId = null,
        int? take = null,
        int configVersion = 0,
        string? statisticsVersion = null)
    {
        var recipe = recipeCode switch
        {
            null => "*",
            "" => "none",
            _ => "r:" + Uri.EscapeDataString(recipeCode)
        };
        var versionTag = string.IsNullOrWhiteSpace(statisticsVersion) ? "" : $"|sv={statisticsVersion}";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{report}|from={from:O}|to={to:O}|station={(stationId.HasValue ? stationId.Value.ToString(CultureInfo.InvariantCulture) : "*")}|recipe={recipe}|tag={(tagId.HasValue ? tagId.Value.ToString(CultureInfo.InvariantCulture) : "*")}|take={(take.HasValue ? take.Value.ToString(CultureInfo.InvariantCulture) : "*")}|cfg={configVersion}{versionTag}");
    }
}
