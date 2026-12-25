namespace DataTrace.Domain.Assets;

/// <summary>设备停机记录：用于计算 MTBF、MTTR、停机次数与设备可用率。</summary>
public sealed class DowntimeRecord
{
    public long Id { get; set; }
    public int AssetId { get; set; }
    public EquipmentAsset Asset { get; set; } = null!;

    public int? StationId { get; set; }
    public DowntimeCategory Category { get; set; } = DowntimeCategory.UnplannedFault;
    public DowntimeSource Source { get; set; } = DowntimeSource.Manual;

    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }

    public long? AlarmIncidentId { get; set; }
    public long? RepairRecordId { get; set; }

    public string Reason { get; set; } = "";
    public string RecordedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public double DurationMinutes(DateTime asOf)
    {
        var end = EndedAt ?? asOf;
        return end <= StartedAt ? 0 : (end - StartedAt).TotalMinutes;
    }
}
