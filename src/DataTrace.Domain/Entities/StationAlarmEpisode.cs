namespace DataTrace.Domain.Entities;

/// <summary>
/// 数采根据设备状态汇总的一次设备报警：报警时间、原因、复机时间、异常持续时间。
/// 点位表这四项没有 PLC 地址。
/// </summary>
public class StationAlarmEpisode
{
    public long Id { get; set; }
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public DateTime AlarmAt { get; set; }
    public string Reason { get; set; } = "";
    public DateTime? RecoveredAt { get; set; }
    public int? DurationMs { get; set; }
}
