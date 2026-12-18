namespace DataTrace.Export;

/// <summary>
/// 导出元数据字段名。所有 CSV 导出共用同一套字段，字段缺失时统一写「不适用」。
/// </summary>
public static class CsvMetadataLabels
{
    public const string Header = "元数据项";
    public const string Value = "值";
    public const string QueryRange = "查询时间范围";
    public const string TimeZone = "时区";
    public const string Filters = "筛选条件";
    public const string Sort = "排序条件";
    public const string Recipe = "配方";
    public const string ConfigVersion = "配置版本";
    public const string ExportedAt = "导出时间";
    public const string MatchedCount = "命中条数";
    public const string ExportedCount = "导出条数";
    public const string Truncated = "是否截断";
    public const string SoftwareVersion = "软件版本";
    public const string NotApplicable = "不适用";
}

/// <summary>
/// 一次 CSV 导出的完整上下文：数据范围、筛选/排序、配置版本、条数、截断与软件版本。
/// 由导出页面填充，<see cref="CsvExporter.BuildWithMetadata"/> 统一写到文件开头。
/// </summary>
public sealed record CsvExportMetadata
{
    public string? QueryRange { get; init; }
    public string? TimeZone { get; init; }
    public string? Filters { get; init; }
    public string? Sort { get; init; }
    public string? Recipe { get; init; }
    public string? ConfigVersion { get; init; }
    public DateTime? ExportedAt { get; init; }
    public int? MatchedCount { get; init; }
    public int? ExportedCount { get; init; }
    public bool? Truncated { get; init; }
    public string? SoftwareVersion { get; init; }

    /// <summary>按固定顺序输出 11 项元数据；空值写「不适用」。</summary>
    public IReadOnlyList<(string Label, string Value)> ToRows() =>
    [
        (CsvMetadataLabels.QueryRange, Text(QueryRange)),
        (CsvMetadataLabels.TimeZone, Text(TimeZone)),
        (CsvMetadataLabels.Filters, Text(Filters)),
        (CsvMetadataLabels.Sort, Text(Sort)),
        (CsvMetadataLabels.Recipe, Text(Recipe)),
        (CsvMetadataLabels.ConfigVersion, Text(ConfigVersion)),
        (CsvMetadataLabels.ExportedAt, ExportedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? CsvMetadataLabels.NotApplicable),
        (CsvMetadataLabels.MatchedCount, Count(MatchedCount)),
        (CsvMetadataLabels.ExportedCount, Count(ExportedCount)),
        (CsvMetadataLabels.Truncated, Truncated is { } truncated ? (truncated ? "是" : "否") : CsvMetadataLabels.NotApplicable),
        (CsvMetadataLabels.SoftwareVersion, Text(SoftwareVersion))
    ];

    private static string Text(string? value)
        => string.IsNullOrWhiteSpace(value) ? CsvMetadataLabels.NotApplicable : value;

    private static string Count(int? value)
        => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? CsvMetadataLabels.NotApplicable;
}
