using System.Globalization;
using DataTrace.Application.Configuration;
using DataTrace.Export;

namespace DataTrace.Web.Services;

/// <summary>
/// 把页面上的查询范围、筛选、版本等上下文整理成 <see cref="CsvExportMetadata"/> 的统一格式，
/// 避免每个导出入口各拼一套时间、时区、版本文案。
/// </summary>
public static class CsvExportMetadataFactory
{
    public static string TimeZoneText(DateTime localTime)
    {
        var zone = TimeZoneInfo.Local;
        var offset = zone.GetUtcOffset(localTime);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var absolute = offset.Duration();
        return $"{zone.Id} (UTC{sign}{absolute:hh\\:mm})";
    }

    public static string RangeText(DateTime? from, DateTime? to)
        => from is { } start && to is { } end
            ? $"{start:yyyy-MM-dd HH:mm:ss} ~ {end:yyyy-MM-dd HH:mm:ss}"
            : CsvMetadataLabels.NotApplicable;

    public static string CountText(int count)
        => count.ToString(CultureInfo.InvariantCulture);

    public static string TruncatedText(bool truncated) => truncated ? "是" : "否";

    public static string SoftwareVersion
    {
        get
        {
            var version = BuildInfo.Version;
            return string.IsNullOrWhiteSpace(BuildInfo.Commit) || BuildInfo.Commit == "nogit"
                ? version
                : $"{version}+{BuildInfo.Commit}";
        }
    }

    /// <summary>导出时读取当前配置版本；读取失败不影响导出，元数据如实写「未知」。</summary>
    public static async Task<string> GetConfigVersionAsync(IConfigRepository? config, CancellationToken cancellationToken = default)
    {
        if (config is null)
        {
            return CsvMetadataLabels.NotApplicable;
        }

        try
        {
            return $"v{await config.GetVersionAsync(cancellationToken)}";
        }
        catch
        {
            return "未知";
        }
    }

    /// <summary>构造通用元数据：时区、导出时间、软件版本与配置版本集中填充。</summary>
    public static async Task<CsvExportMetadata> CreateAsync(
        IConfigRepository? config,
        DateTime exportedAt,
        string? queryRange,
        string? filters,
        string? sort,
        string? recipe,
        int? matchedCount,
        int? exportedCount,
        bool? truncated,
        CancellationToken cancellationToken = default)
        => new()
        {
            QueryRange = queryRange,
            TimeZone = TimeZoneText(exportedAt),
            Filters = filters,
            Sort = sort,
            Recipe = recipe,
            ConfigVersion = await GetConfigVersionAsync(config, cancellationToken),
            ExportedAt = exportedAt,
            MatchedCount = matchedCount,
            ExportedCount = exportedCount,
            Truncated = truncated,
            SoftwareVersion = SoftwareVersion
        };
}
