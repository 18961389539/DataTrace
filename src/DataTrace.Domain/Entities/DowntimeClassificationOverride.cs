namespace DataTrace.Domain.Entities;

/// <summary>
/// 停机事件分类人工修正记录。通过确定性 <see cref="EventKey"/> 关联系统识别出的停机事件，
/// 允许操作员/工程师修正停机归因（如将误判的设备故障修正为计划停机或待料），并保留审计。
/// </summary>
public class DowntimeClassificationOverride
{
    public long Id { get; set; }

    /// <summary>停机事件唯一键（例如 line:{lineId}:station:{stationId}:{startTicks}:{endTicks}）。</summary>
    public string EventKey { get; set; } = "";

    public int? LineId { get; set; }
    public int? StationId { get; set; }

    public DateTime StartTimeUtc { get; set; }
    public DateTime EndTimeUtc { get; set; }

    /// <summary>修正后的停机类别：Planned / EquipmentFault / Changeover / MaterialWait / OtherUnplanned。</summary>
    public string Classification { get; set; } = "EquipmentFault";

    public string Reason { get; set; } = "";

    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
