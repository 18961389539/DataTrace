using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>
/// 报警生命周期审计：每一次状态变化都记录前后状态、操作人、时间、原因、设备状态、
/// 关联采集记录与关联质量异常，和状态更新在同一事务提交。
/// </summary>
public class AlarmIncidentTransition
{
    public long Id { get; set; }

    public long IncidentId { get; set; }

    public AlarmIncident? Incident { get; set; }

    public AlarmIncidentState FromStatus { get; set; }

    public AlarmIncidentState ToStatus { get; set; }

    public string Trigger { get; set; } = "";

    public string Actor { get; set; } = "";

    public DateTime OccurredAt { get; set; }

    public string? Reason { get; set; }

    /// <summary>操作发生时设备状态摘要。</summary>
    public string? DeviceState { get; set; }

    public string? CollectRecordMonthKey { get; set; }

    public long? CollectRecordId { get; set; }

    public long? QualityIncidentId { get; set; }

    public string Source { get; set; } = "";
}
