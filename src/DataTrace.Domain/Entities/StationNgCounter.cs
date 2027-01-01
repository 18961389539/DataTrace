namespace DataTrace.Domain.Entities;

/// <summary>工站 NG 累计次数，例如夹爪1NG统计、压装2NG统计。</summary>
public class StationNgCounter
{
    public int Id { get; set; }
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public string Category { get; set; } = "";
    public int Count { get; set; }
    public DateTime? LastOccurredAt { get; set; }
}
