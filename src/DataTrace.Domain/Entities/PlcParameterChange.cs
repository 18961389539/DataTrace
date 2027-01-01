namespace DataTrace.Domain.Entities;

/// <summary>PLC 侧限值或工艺参数从 A 变到 B 的履历。与软件配置修订历史分开保存。</summary>
public class PlcParameterChange
{
    public long Id { get; set; }
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public int TagId { get; set; }
    public string TagName { get; set; } = "";
    public string Address { get; set; } = "";
    public DateTime ChangedAt { get; set; }
    public string OldValue { get; set; } = "";
    public string NewValue { get; set; } = "";
    public string Summary { get; set; } = "";
}
