using DataTrace.Domain.Enums;

namespace DataTrace.Application.Quality;

/// <summary>
/// 质量异常工作台的判定口径：SLA 到期、即将超时、重复发生与高频异常。
/// 所有页面视图与后端查询共用这一份定义。
/// </summary>
public static class QualityIncidentWorkbenchRules
{
    /// <summary>距到期不足该时长即视为“即将超时”（已超时同样计入）。</summary>
    public static readonly TimeSpan NearTimeoutWindow = TimeSpan.FromHours(2);

    /// <summary>重复发生与高频异常的回看窗口。</summary>
    public static readonly TimeSpan FrequencyWindow = TimeSpan.FromDays(30);

    /// <summary>同一工站/配方在窗口内达到该张数视为高频异常。</summary>
    public const int HighFrequencyThreshold = 3;

    /// <summary>不同严重度的处置时限：紧急 4h、高 8h、中 24h、低 72h。</summary>
    public static TimeSpan SlaWindow(QualityIncidentSeverity severity) => severity switch
    {
        QualityIncidentSeverity.Critical => TimeSpan.FromHours(4),
        QualityIncidentSeverity.High => TimeSpan.FromHours(8),
        QualityIncidentSeverity.Medium => TimeSpan.FromHours(24),
        _ => TimeSpan.FromHours(72)
    };

    public static DateTime DueAt(DateTime createdAt, QualityIncidentSeverity severity)
        => createdAt + SlaWindow(severity);

    public static DateTime DueAt(QualityIncidentListItem item) => DueAt(item.CreatedAt, item.Severity);

    public static bool IsOverdue(DateTime createdAt, QualityIncidentSeverity severity, DateTime now)
        => now > DueAt(createdAt, severity);

    public static bool IsNearTimeout(DateTime createdAt, QualityIncidentSeverity severity, DateTime now)
        => now >= DueAt(createdAt, severity) - NearTimeoutWindow;
}

public enum QualityIncidentWorkbenchView
{
    All = 0,
    Mine = 1,
    Unassigned = 2,
    PendingReview = 3,
    NearTimeout = 4,
    Duplicate = 5,
    HighFrequencyStation = 6,
    HighFrequencyRecipe = 7,
    Escalated = 8
}

public sealed class QualityIncidentWorkbenchQuery
{
    public QualityIncidentWorkbenchView View { get; init; } = QualityIncidentWorkbenchView.All;
    /// <summary>当前登录用户名；“我的待办”按此过滤。</summary>
    public string? Viewer { get; init; }
    public int? StationId { get; init; }
    public string? Keyword { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 25;
    /// <summary>判定基准时间；为空时取本机当前时间，测试可注入固定时间。</summary>
    public DateTime? Now { get; init; }
}

public sealed class QualityIncidentWorkbenchCounts
{
    public int MyTodo { get; init; }
    public int Unassigned { get; init; }
    public int PendingReview { get; init; }
    public int NearTimeout { get; init; }
    public int Overdue { get; init; }
    public int Duplicate { get; init; }
    public int HighFrequencyStation { get; init; }
    public int HighFrequencyRecipe { get; init; }
    public int Escalated { get; init; }
    public int TodayNew { get; init; }
    public int AwaitingVerification { get; init; }
}

public sealed class QualityIncidentFrequencyGroup
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public int Total { get; init; }
    public int OpenCount { get; init; }
    public DateTime LatestAt { get; init; }
}

public sealed class QualityIncidentWorkbenchResult
{
    public required QualityIncidentWorkbenchCounts Counts { get; init; }
    public required IReadOnlyList<QualityIncidentFrequencyGroup> Stations { get; init; }
    public required IReadOnlyList<QualityIncidentFrequencyGroup> Recipes { get; init; }
    public required QualityIncidentListResult Items { get; init; }
}
