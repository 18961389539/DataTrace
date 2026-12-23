using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>单件产品的返工/复测登记；返工次数与返工原因由这些不可变记录累计得出。</summary>
public class ProductReworkRecord
{
    public long Id { get; set; }

    /// <summary>产品流水号。</summary>
    public string ProductSerialNo { get; set; } = "";

    /// <summary>返工或复测。</summary>
    public ProductReworkKind Kind { get; set; } = ProductReworkKind.Rework;

    /// <summary>发生工站编码；可空表示整机返工。</summary>
    public string StationCode { get; set; } = "";

    /// <summary>返工原因/复测说明。</summary>
    public string Reason { get; set; } = "";

    /// <summary>登记人。</summary>
    public string Operator { get; set; } = "";

    public DateTime OccurredAt { get; set; } = DateTime.Now;

    /// <summary>返工/复测结论：待复测、合格或不合格。</summary>
    public ProductReworkResult Result { get; set; } = ProductReworkResult.Pending;

    /// <summary>关联的复测采集记录月库键（可空）。</summary>
    public string? CollectMonthKey { get; set; }

    /// <summary>关联的复测采集记录 Id（可空）。</summary>
    public long? CollectRecordId { get; set; }

    public string? Remark { get; set; }
}
