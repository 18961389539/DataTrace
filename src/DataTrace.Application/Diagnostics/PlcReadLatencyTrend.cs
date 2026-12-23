namespace DataTrace.Application.Diagnostics;

/// <summary>
/// PLC 读取耗时的近窗口 / 基线对比，用于判断"最近是不是变慢了"。
/// </summary>
/// <remarks>
/// 只做趋势对照，不替代分位统计：分位回答"现在多慢"，趋势回答"比之前慢了多少"。
/// 两者一起才能分清"本来就慢"和"最近才变慢"。
/// <para>
/// 基线取紧邻的前一个等长窗口，而不是开机以来的平均 —— 后者会把一次历史故障
/// 永久地摊在今天的基线里，让人看不出"刚刚变慢"。
/// </para>
/// </remarks>
public sealed record PlcReadLatencyTrend
{
    /// <summary>无样本时的空趋势。</summary>
    public static PlcReadLatencyTrend Empty { get; } = new();

    /// <summary>近窗口长度（分钟）。</summary>
    public int WindowMinutes { get; init; }

    /// <summary>近窗口样本数。</summary>
    public int RecentSampleCount { get; init; }

    /// <summary>基线窗口样本数。</summary>
    public int BaselineSampleCount { get; init; }

    /// <summary>近窗口 P95（毫秒）。</summary>
    public double? RecentP95Ms { get; init; }

    /// <summary>基线 P95（毫秒）。</summary>
    public double? BaselineP95Ms { get; init; }

    /// <summary>是否已有可比较的基线（至少两个样本才算得出 P95）。</summary>
    public bool HasBaseline => BaselineP95Ms is { } b && b > 0 && BaselineSampleCount >= 2;

    /// <summary>近窗口 / 基线 的 P95 比值；基线缺失或为 0 时 null。</summary>
    public double? P95Ratio
        => BaselineP95Ms is { } baseline && baseline > 0 && RecentP95Ms is { } recent
            ? recent / baseline
            : null;

    /// <summary>是否"最近变慢"（比值超过阈值，阈值由 <see cref="FaultDiagnosisOptions"/> 决定）。</summary>
    public bool IsRecentlySlower(double ratioThreshold)
        => P95Ratio is { } ratio && ratio >= ratioThreshold;
}
