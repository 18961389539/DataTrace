namespace DataTrace.Domain.Entities;

/// <summary>
/// 零部件与成品的一物一码绑定关系。拆解不删除行，只置 IsActive=false 并记录拆解人与原因，
/// 重新绑定产生新行，从而保留完整的产品拆解/重绑历史。
/// </summary>
public class ProductGenealogyBinding
{
    public long Id { get; set; }

    /// <summary>成品/产品流水号（一物一码主键）。</summary>
    public string ProductSerialNo { get; set; } = "";

    /// <summary>零部件条码/序列号；按批次绑定时可为空。</summary>
    public string ComponentSerialNo { get; set; } = "";

    /// <summary>零部件批次号；按批次绑定时必填。</summary>
    public string ComponentBatchNo { get; set; } = "";

    /// <summary>物料号/零件号。</summary>
    public string ComponentPartNo { get; set; } = "";

    /// <summary>零部件名称。</summary>
    public string ComponentName { get; set; } = "";

    /// <summary>供应商/制造商。</summary>
    public string Supplier { get; set; } = "";

    /// <summary>装配/绑定工站编码。</summary>
    public string StationCode { get; set; } = "";

    public DateTime BoundAt { get; set; } = DateTime.UtcNow;
    public string BoundBy { get; set; } = "";
    public string? Remark { get; set; }

    /// <summary>当前是否仍在成品上。拆解或替换后为 false。</summary>
    public bool IsActive { get; set; } = true;

    public DateTime? UnboundAt { get; set; }
    public string? UnboundBy { get; set; }
    public string? UnbindReason { get; set; }

    /// <summary>绑定发生时关联的采集月库键（如 202612），用于定位具体采集事件。</summary>
    public string? MonthKey { get; set; }

    /// <summary>绑定发生时关联的采集记录主键。</summary>
    public long? CollectRecordId { get; set; }

    /// <summary>绑定来源事件唯一标识（用于断链与重复绑定精确追溯）。</summary>
    public string? EventIdentity { get; set; }
}
