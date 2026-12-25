namespace DataTrace.Domain.Assets;

/// <summary>
/// 设备关联 PLC 的更换、地址或配置变更历史。
/// 设备更换 PLC 后，所有历史变更、维保、维修与停机记录仍完整挂接在 AssetId 下。
/// </summary>
public sealed class PlcAssetChangeHistory
{
    public long Id { get; set; }
    public int AssetId { get; set; }
    public EquipmentAsset Asset { get; set; } = null!;

    public PlcChangeType ChangeType { get; set; }

    public int? PreviousPlcConnectionId { get; set; }
    public string PreviousPlcName { get; set; } = "";

    public int? NewPlcConnectionId { get; set; }
    public string NewPlcName { get; set; } = "";

    /// <summary>变更前地址/端口/点位配置快照 JSON。</summary>
    public string PreviousSnapshotJson { get; set; } = "{}";

    /// <summary>变更后地址/端口/点位配置快照 JSON。</summary>
    public string NewSnapshotJson { get; set; } = "{}";

    public string Reason { get; set; } = "";
    public string ChangedBy { get; set; } = "";
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
    public string? CorrelationId { get; set; }
}
