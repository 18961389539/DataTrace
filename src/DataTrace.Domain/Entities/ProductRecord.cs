using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

public class ProductRecord
{
    public long Id { get; set; }
    public long CollectRecordId { get; set; }
    public CollectRecord? CollectRecord { get; set; }

    public int PositionIndex { get; set; }
    public bool Occupied { get; set; } = true;
    public Judgement Judgement { get; set; }
    public string? NgReason { get; set; }

    /// <summary>单件流水号。多穴位线为年月日时分+托盘号+穴位标签。</summary>
    public string SerialNo { get; set; } = "";
}
