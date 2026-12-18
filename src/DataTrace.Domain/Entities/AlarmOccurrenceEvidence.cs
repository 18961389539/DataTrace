namespace DataTrace.Domain.Entities;

/// <summary>
/// 每次报警发生的原始证据。去重合并只合并主记录，不丢每次原始证据；
/// 一条报警事件可以保留多条发生证据供追溯。
/// </summary>
public class AlarmOccurrenceEvidence
{
    public long Id { get; set; }

    public long IncidentId { get; set; }

    public AlarmIncident? Incident { get; set; }

    /// <summary>同一条报警事件内的第几次发生，从 1 开始。</summary>
    public int OccurrenceIndex { get; set; }

    public DateTime OccurredAt { get; set; }

    public int Kind { get; set; }

    public string Message { get; set; } = "";

    public string? DedupKey { get; set; }

    public DateTime? WindowStart { get; set; }

    public DateTime? WindowEnd { get; set; }

    public int? StationId { get; set; }

    public int? TagDefinitionId { get; set; }

    public string? RecipeCode { get; set; }

    public string? DeviceId { get; set; }

    public string? DeviceState { get; set; }

    public string? RawValue { get; set; }

    public string? CollectRecordMonthKey { get; set; }

    public long? CollectRecordId { get; set; }
}
