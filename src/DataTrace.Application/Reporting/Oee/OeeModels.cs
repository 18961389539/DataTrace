using DataTrace.Domain.Enums;

namespace DataTrace.Application.Reporting.Oee;

public enum DowntimeCategory
{
    Planned = 0,
    EquipmentFault = 1,
    Changeover = 2,
    MaterialWait = 3,
    MicroStop = 4,
    OtherUnplanned = 5
}

public static class DowntimeCategoryRules
{
    public static string TokenOf(DowntimeCategory category) => category switch
    {
        DowntimeCategory.Planned => "Planned",
        DowntimeCategory.EquipmentFault => "EquipmentFault",
        DowntimeCategory.Changeover => "Changeover",
        DowntimeCategory.MaterialWait => "MaterialWait",
        DowntimeCategory.MicroStop => "MicroStop",
        DowntimeCategory.OtherUnplanned => "OtherUnplanned",
        _ => "EquipmentFault"
    };

    public static DowntimeCategory Parse(string? value) => value?.Trim() switch
    {
        "Planned" or "计划停机" => DowntimeCategory.Planned,
        "EquipmentFault" or "设备故障" => DowntimeCategory.EquipmentFault,
        "Changeover" or "换型调试" => DowntimeCategory.Changeover,
        "MaterialWait" or "待料堵料" => DowntimeCategory.MaterialWait,
        "MicroStop" or "微停" => DowntimeCategory.MicroStop,
        "OtherUnplanned" or "其他非计划" => DowntimeCategory.OtherUnplanned,
        _ => DowntimeCategory.EquipmentFault
    };

    public static string DisplayText(DowntimeCategory category) => category switch
    {
        DowntimeCategory.Planned => "计划停机",
        DowntimeCategory.EquipmentFault => "设备故障",
        DowntimeCategory.Changeover => "换型调试",
        DowntimeCategory.MaterialWait => "待料/堵料",
        DowntimeCategory.MicroStop => "微停",
        DowntimeCategory.OtherUnplanned => "其他非计划",
        _ => "设备故障"
    };

    public static bool IsFault(DowntimeCategory category) => category == DowntimeCategory.EquipmentFault;
}

public sealed class OeeQuery
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }

    /// <summary>可选：指定班次起点（本地业务时间）。</summary>
    public DateTime? ShiftStart { get; init; }

    /// <summary>可选：按产线（PlcConnectionId）筛选。</summary>
    public int? LineId { get; init; }

    /// <summary>可选：按工站筛选。</summary>
    public int? StationId { get; init; }

    /// <summary>可选：按工单 ID 筛选。</summary>
    public int? WorkOrderId { get; init; }

    /// <summary>可选：按工单号筛选。</summary>
    public string? WorkOrderCode { get; init; }

    /// <summary>可选：按产品型号编码筛选；null 表示不限。</summary>
    public string? RecipeCode { get; init; }
}

public sealed class OeeMetricsSummary
{
    /// <summary>开动率 = 实际运行时间 / 负荷时间。</summary>
    public double Availability { get; init; }

    /// <summary>性能效率 = (理论节拍 × 实际产量) / 实际运行时间。</summary>
    public double Performance { get; init; }

    /// <summary>良品率 = OK / (OK + NG)，与直通率报表同口径。</summary>
    public double Quality { get; init; }

    /// <summary>OEE = 开动率 × 性能效率 × 良品率。</summary>
    public double Oee { get; init; }

    public double ScheduledMinutes { get; init; }
    public double PlannedProductionMinutes { get; init; }
    public double OperatingMinutes { get; init; }

    public double PlannedDowntimeMinutes { get; init; }
    public double UnplannedDowntimeMinutes { get; init; }
    public double EquipmentFaultMinutes { get; init; }

    public int MicroStopCount { get; init; }
    public double MicroStopMinutes { get; init; }

    public double TheoreticalCycleTimeSeconds { get; init; }
    public double ActualCycleTimeSeconds { get; init; }

    public int TotalCount { get; init; }
    public int GoodCount { get; init; }
    public int NgCount { get; init; }
    public int PendingCount { get; init; }

    public int? WorkOrderPlannedQuantity { get; init; }

    /// <summary>工单达成率 = 合格数 / 计划数（无计划数时为空）。</summary>
    public double? WorkOrderAchievementRate { get; init; }
}

public sealed class OeeShiftBreakdown
{
    public DateTime ShiftStart { get; init; }
    public DateTime ShiftEnd { get; init; }
    public string ShiftLabel { get; init; } = "";
    public OeeMetricsSummary Metrics { get; init; } = new();
}

public sealed class OeeStationBreakdown
{
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public int LineId { get; init; }
    public string LineName { get; init; } = "";
    public OeeMetricsSummary Metrics { get; init; } = new();
}

public sealed class OeeWorkOrderBreakdown
{
    public int? WorkOrderId { get; init; }
    public string WorkOrderCode { get; init; } = "";
    public string? Model { get; init; }
    public string? RecipeCode { get; init; }
    public int? PlannedQuantity { get; init; }
    public int TotalCount { get; init; }
    public int GoodCount { get; init; }
    public int NgCount { get; init; }
    public double? AchievementRate { get; init; }
    public double QualityRate { get; init; }
    public double ActualCycleTimeSeconds { get; init; }
}

public sealed class DowntimeEventItem
{
    public string EventKey { get; init; } = "";
    public int? LineId { get; init; }
    public string LineName { get; init; } = "";
    public int? StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public DateTime StartTime { get; init; }
    public DateTime EndTime { get; init; }
    public DateTime StartTimeUtc { get; init; }
    public DateTime EndTimeUtc { get; init; }
    public double DurationMinutes { get; init; }
    public int LostPieces { get; init; }
    public bool WholeLine { get; init; }
    public DowntimeCategory Category { get; init; }
    public bool IsPlanned => Category == DowntimeCategory.Planned;
    public bool IsEquipmentFault => Category == DowntimeCategory.EquipmentFault;
    public bool IsManuallyAdjusted { get; init; }
    public string Reason { get; init; } = "";
    public string? AdjustedBy { get; init; }
    public DateTime? AdjustedAt { get; init; }
}

public sealed class PlannedDowntimeScheduleDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? LineId { get; set; }
    public string LineName { get; set; } = "";
    public int? StationId { get; set; }
    public string StationCode { get; set; } = "";
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public string Category { get; set; } = "PlannedMaintenance";
    public string Reason { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public string CreatedBy { get; set; } = "";
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class AdjustDowntimeReasonRequest
{
    public string EventKey { get; init; } = "";
    public int? LineId { get; init; }
    public int? StationId { get; init; }
    public DateTime StartTimeUtc { get; init; }
    public DateTime EndTimeUtc { get; init; }
    public DowntimeCategory Category { get; init; }
    public string Reason { get; init; } = "";
}

public sealed class OeeReport : IReportResultMetadata
{
    public ReportFreshness? Freshness { get; set; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public OeeMetricsSummary Summary { get; init; } = new();
    public IReadOnlyList<OeeShiftBreakdown> ByShift { get; init; } = [];
    public IReadOnlyList<OeeStationBreakdown> ByStation { get; init; } = [];
    public IReadOnlyList<OeeWorkOrderBreakdown> ByWorkOrder { get; init; } = [];
    public IReadOnlyList<DowntimeEventItem> DowntimeEvents { get; init; } = [];
    public IReadOnlyList<PlannedDowntimeScheduleDto> PlannedSchedules { get; init; } = [];
}

/// <summary>用于 OEE 计算的窄投影采集事件。</summary>
public sealed class OeePassObservation
{
    public long SessionId { get; init; }
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public int LineId { get; init; }
    public int Sequence { get; init; }
    public bool IsLastStation { get; init; }
    public DateTime CompleteTime { get; init; }
    public DateTime CompleteTimeUtc { get; init; }
    public Judgement Judgement { get; init; }
    public string RecipeCode { get; init; } = "";
    public int? WorkOrderId { get; init; }
    public string? WorkOrderCode { get; init; }
}
