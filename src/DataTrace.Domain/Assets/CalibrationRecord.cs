namespace DataTrace.Domain.Assets;

/// <summary>设备/仪器校准记录。</summary>
public sealed class CalibrationRecord
{
    public long Id { get; set; }
    public int AssetId { get; set; }
    public EquipmentAsset Asset { get; set; } = null!;

    public DateTime CalibratedAt { get; set; }
    public DateTime? NextDueAt { get; set; }
    public string CertificateNo { get; set; } = "";
    public string Agency { get; set; } = "";
    public bool Passed { get; set; } = true;
    public string CalibratedBy { get; set; } = "";
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
