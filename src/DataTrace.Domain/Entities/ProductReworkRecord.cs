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

    /// <summary>
    /// 实际发生时间（产线上真正发生返工/复测的时刻）。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="RegisteredAt"/> 分开：补录一条早上的返工时，
    /// 发生时间是 08:00，登记时间是下午 15:00。两者混用会把补录排到所有真实记录之后，
    /// 从而改写产品的最终判定。
    /// </remarks>
    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;

    /// <summary>登记时间（这条记录被录入系统的时间）。历史数据可能为空。</summary>
    public DateTime? RegisteredAt { get; set; }

    /// <summary>关联的生产会话 Id（可空）：返工/复测发生在哪一次生产过程中。</summary>
    public long? SessionId { get; set; }

    /// <summary>返工/复测结论：待复测、合格或不合格。</summary>
    public ProductReworkResult Result { get; set; } = ProductReworkResult.Pending;

    /// <summary>关联的复测采集记录月库键（可空）。</summary>
    public string? CollectMonthKey { get; set; }

    /// <summary>关联的复测采集记录 Id（可空）。</summary>
    public long? CollectRecordId { get; set; }

    public string? Remark { get; set; }
}
