using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>
/// 一个班次的智能交接班报告。草稿由班次结束后的后台任务自动生成，也可人工刷新；
/// 人工补充、交接事项处理与下一班确认接收都记录在这里，不修改原始采集与报警数据。
/// </summary>
public class ShiftHandoverReport
{
    public long Id { get; set; }

    /// <summary>班次唯一编码（班次起点 yyyyMMdd-HHmm），一个班次只保留一份报告。</summary>
    public string ShiftCode { get; set; } = "";

    /// <summary>展示用班次名，如 2026-12-22 白班。</summary>
    public string ShiftLabel { get; set; } = "";

    /// <summary>白班 / 夜班 / 全天班。</summary>
    public string ShiftName { get; set; } = "";

    public DateTime ShiftStart { get; set; }
    public DateTime ShiftEnd { get; set; }

    public ShiftHandoverStatus Status { get; set; } = ShiftHandoverStatus.Draft;

    public DateTime GeneratedAt { get; set; }
    public string GeneratedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }

    /// <summary>系统根据指标与重点异常生成的摘要。</summary>
    public string AutoSummary { get; set; } = "";

    /// <summary>本班人工补充说明。</summary>
    public string ManualSupplement { get; set; } = "";

    public int PlannedQuantity { get; set; }
    public int ActualQuantity { get; set; }
    public int GoodQuantity { get; set; }
    public int DefectQuantity { get; set; }
    public int UnresolvedAlarmCount { get; set; }
    public int PendingMesCount { get; set; }

    public string? AcknowledgedBy { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgeNote { get; set; }

    public ICollection<ShiftHandoverAnomaly> Anomalies { get; set; } = new List<ShiftHandoverAnomaly>();
    public ICollection<ShiftHandoverItem> Items { get; set; } = new List<ShiftHandoverItem>();
}

/// <summary>报告自动归集的重点异常，带可追溯的页面或原始记录链接。</summary>
public class ShiftHandoverAnomaly
{
    public long Id { get; set; }
    public long ReportId { get; set; }
    public ShiftHandoverReport? Report { get; set; }

    public ShiftHandoverAnomalyKind Kind { get; set; }
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? LinkUrl { get; set; }
    public string? LinkLabel { get; set; }
    public int SortOrder { get; set; }
}

/// <summary>下班交接事项：自动建议、人工补充或上一班延续；未完成事项在生成下一班草稿时自动延续。</summary>
public class ShiftHandoverItem
{
    public long Id { get; set; }
    public long ReportId { get; set; }
    public ShiftHandoverReport? Report { get; set; }

    public ShiftHandoverItemOrigin Origin { get; set; }
    public ShiftHandoverItemStatus Status { get; set; } = ShiftHandoverItemStatus.Open;

    public string Text { get; set; } = "";
    public string? LinkUrl { get; set; }
    public string? LinkLabel { get; set; }

    /// <summary>自动事项的去重键，刷新草稿时按它保留人工标记的完成状态。</summary>
    public string? SourceKey { get; set; }

    public long? CarriedOverFromReportId { get; set; }
    public string? CarriedOverFromShiftLabel { get; set; }

    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? CompletedAt { get; set; }
    public string? CompletedBy { get; set; }
}
