namespace DataTrace.Domain.Entities;

public class ProductPositionDefinition
{
    public int Id { get; set; }
    public int StationId { get; set; }
    public Station? Station { get; set; }

    /// <summary>穴位序号，从 1 起。8 穴位线：1=L1 … 4=L4，5=R1 … 8=R4。</summary>
    public int Index { get; set; } = 1;
    public string Name { get; set; } = "产品";

    /// <summary>可选有料地址。空则结合结果/测量判断是否在位。</summary>
    public string? OccupiedAddress { get; set; }
}
