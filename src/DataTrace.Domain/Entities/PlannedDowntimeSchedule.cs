namespace DataTrace.Domain.Entities;

/// <summary>
/// 计划停机维护窗口（如例行保养、班前会、计划换型、休息等）。
/// 落在该窗口内的停线时间计入计划停机，从负荷时间中扣除，不计入设备故障或非计划停机。
/// </summary>
public class PlannedDowntimeSchedule
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>产线（PlcConnectionId）；为空表示作用于全部产线。</summary>
    public int? LineId { get; set; }

    /// <summary>工站；为空表示作用于所选产线或全线全部工站。</summary>
    public int? StationId { get; set; }

    /// <summary>计划停机开始时间（UTC）。</summary>
    public DateTime StartTimeUtc { get; set; }

    /// <summary>计划停机结束时间（UTC）。</summary>
    public DateTime EndTimeUtc { get; set; }

    /// <summary>计划停机类别：PlannedMaintenance / ScheduledBreak / Meeting / PlannedChangeover / Other。</summary>
    public string Category { get; set; } = "PlannedMaintenance";

    public string Reason { get; set; } = "";

    public bool IsActive { get; set; } = true;

    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
}
