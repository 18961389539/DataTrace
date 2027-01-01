namespace DataTrace.Domain.Entities;

/// <summary>限值/工艺参数最近一次观测值，用来判断是否发生 A→B 变更。</summary>
public class PlcParameterCurrent
{
    public int TagId { get; set; }
    public int StationId { get; set; }
    public string Value { get; set; } = "";
    public DateTime ObservedAt { get; set; }
}
