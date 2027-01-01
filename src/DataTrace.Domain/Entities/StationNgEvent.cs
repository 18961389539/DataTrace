namespace DataTrace.Domain.Entities;

/// <summary>一次夹爪/压装 NG 或拍照 NG 时间记录，由数采在采集后汇总。</summary>
public class StationNgEvent
{
    public long Id { get; set; }
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public string Category { get; set; } = "";
    public DateTime OccurredAt { get; set; }
    public string Detail { get; set; } = "";
    public string? PalletCode { get; set; }
    public string? SerialNo { get; set; }
}
