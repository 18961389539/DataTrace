namespace DataTrace.Domain.Assets;

/// <summary>
/// 设备资产主表：支持产线 -> 工站 -> 设备 -> PLC / 传感器层级结构，
/// 并通过全局唯一资产编号（AssetCode）承载全生命周期档案。
/// </summary>
public sealed class EquipmentAsset
{
    public int Id { get; set; }

    /// <summary>全局唯一资产编号（如 LINE-01、ST01-EQ-001）。</summary>
    public string AssetCode { get; set; } = "";

    public string Name { get; set; } = "";
    public AssetNodeType NodeType { get; set; } = AssetNodeType.Equipment;

    /// <summary>父级资产 ID（形成 产线 -> 工站 -> 设备 -> PLC/传感器 树形层级）。</summary>
    public int? ParentAssetId { get; set; }
    public EquipmentAsset? ParentAsset { get; set; }
    public ICollection<EquipmentAsset> Children { get; set; } = new List<EquipmentAsset>();

    /// <summary>可选关联的采集工站 ID。</summary>
    public int? StationId { get; set; }

    /// <summary>当前绑定的 PLC 连接 ID；更换或删除 PLC 后置空或更新，历史记录保留在 PlcAssetChangeHistory 中。</summary>
    public int? PlcConnectionId { get; set; }

    /// <summary>可选关联的点位 ID（传感器节点常用）。</summary>
    public int? TagDefinitionId { get; set; }

    /// <summary>兼容既有 TestEquipment 台账的主键映射。</summary>
    public int? LegacyTestEquipmentId { get; set; }

    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public string FirmwareVersion { get; set; } = "";
    public DateTime? InstallDate { get; set; }
    public DateTime? CommissionDate { get; set; }
    public DateTime? WarrantyUntil { get; set; }

    public AssetStatus Status { get; set; } = AssetStatus.InService;
    public string Location { get; set; } = "";
    public string Owner { get; set; } = "";
    public string? Remark { get; set; }

    /// <summary>最近一次校准日期与下次校准到期日（与 CalibrationRecord 同步）。</summary>
    public DateTime? LastCalibrationAt { get; set; }
    public DateTime? NextCalibrationDueAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";

    public ICollection<MaintenancePlan> MaintenancePlans { get; set; } = new List<MaintenancePlan>();
    public ICollection<MaintenanceTask> MaintenanceTasks { get; set; } = new List<MaintenanceTask>();
    public ICollection<RepairRecord> RepairRecords { get; set; } = new List<RepairRecord>();
    public ICollection<DowntimeRecord> DowntimeRecords { get; set; } = new List<DowntimeRecord>();
    public ICollection<CalibrationRecord> CalibrationRecords { get; set; } = new List<CalibrationRecord>();
    public ICollection<PlcAssetChangeHistory> PlcChangeHistory { get; set; } = new List<PlcAssetChangeHistory>();
}
