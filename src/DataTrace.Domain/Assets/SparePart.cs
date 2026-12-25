namespace DataTrace.Domain.Assets;

/// <summary>备品备件台账。</summary>
public sealed class SparePart
{
    public int Id { get; set; }
    public string PartCode { get; set; } = "";
    public string Name { get; set; } = "";
    public string Specification { get; set; } = "";
    public string Unit { get; set; } = "件";
    public int StockQuantity { get; set; }
    public int MinStockThreshold { get; set; }
    public string Location { get; set; } = "";
    public string? Remark { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
}

/// <summary>备件领用与更换记录。</summary>
public sealed class SparePartUsage
{
    public long Id { get; set; }
    public int SparePartId { get; set; }
    public SparePart SparePart { get; set; } = null!;

    public int AssetId { get; set; }
    public long? RepairRecordId { get; set; }
    public RepairRecord? RepairRecord { get; set; }
    public long? MaintenanceTaskId { get; set; }

    public int Quantity { get; set; } = 1;
    public string UsedBy { get; set; } = "";
    public DateTime UsedAt { get; set; } = DateTime.UtcNow;
    public string? Remark { get; set; }
}
