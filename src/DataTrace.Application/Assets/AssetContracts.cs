using DataTrace.Domain.Assets;

namespace DataTrace.Application.Assets;

/// <summary>资产层级树节点。</summary>
public sealed record AssetTreeNode(
    EquipmentAsset Asset,
    IReadOnlyList<AssetTreeNode> Children);

/// <summary>资产概览与提醒汇总。</summary>
public sealed record AssetOverviewSummary(
    int TotalAssets,
    int InServiceCount,
    int FaultedCount,
    int MaintenanceCount,
    int DueSoonTaskCount,
    int OverdueTaskCount,
    int DueSoonCalibrationCount,
    int OverdueCalibrationCount,
    int OpenRepairCount)
{
    public int TotalAttentionCount =>
        DueSoonTaskCount + OverdueTaskCount + DueSoonCalibrationCount + OverdueCalibrationCount;
}

/// <summary>到期提醒明细项。</summary>
public sealed record AssetReminderItem(
    string Kind,
    int AssetId,
    string AssetCode,
    string AssetName,
    string Title,
    DateTime DueAt,
    bool IsOverdue,
    long? TaskId = null,
    int? PlanId = null);

/// <summary>保存设备资产命令。</summary>
public sealed record SaveAssetCommand(
    int Id,
    string AssetCode,
    string Name,
    AssetNodeType NodeType,
    int? ParentAssetId,
    int? StationId,
    int? PlcConnectionId,
    int? TagDefinitionId,
    string Manufacturer,
    string Model,
    string SerialNumber,
    string FirmwareVersion,
    DateTime? InstallDate,
    DateTime? CommissionDate,
    DateTime? WarrantyUntil,
    AssetStatus Status,
    string Location,
    string Owner,
    string? Remark,
    string Actor);

/// <summary>更换设备关联 PLC 命令。</summary>
public sealed record ReplaceAssetPlcCommand(
    int AssetId,
    int? NewPlcConnectionId,
    string? NewFirmwareVersion,
    string Reason,
    string Actor);

/// <summary>保存保养/点检计划命令。</summary>
public sealed record SaveMaintenancePlanCommand(
    int Id,
    int AssetId,
    string PlanCode,
    string Title,
    MaintenancePlanType PlanType,
    MaintenanceTriggerMode TriggerMode,
    int IntervalValue,
    int LeadReminderDays,
    string ChecklistJson,
    string DefaultAssignee,
    bool Enabled,
    DateTime? NextDueAt,
    string Actor);

/// <summary>完成保养/点检任务命令。</summary>
public sealed record CompleteMaintenanceTaskCommand(
    long TaskId,
    string CompletedBy,
    string ChecklistResultsJson,
    string? Summary);

/// <summary>创建故障维修单命令。</summary>
public sealed record CreateRepairRecordCommand(
    int AssetId,
    string Title,
    string FaultDescription,
    long? AlarmIncidentId,
    bool CreateDowntime,
    DowntimeCategory DowntimeCategory,
    DateTime? DowntimeStartedAt,
    string? AssignedTo,
    string ReportedBy);

/// <summary>推进或关闭维修单命令。</summary>
public sealed record UpdateRepairRecordCommand(
    long RepairId,
    RepairOrderStatus Status,
    string? RootCause,
    string? RepairActions,
    string? AssignedTo,
    string? EvidenceNotes,
    bool CloseLinkedDowntime,
    DateTime? DowntimeEndedAt,
    string Actor);

/// <summary>上传维修操作证据附件命令。</summary>
public sealed record AddRepairAttachmentCommand(
    long RepairRecordId,
    string FileName,
    string ContentType,
    byte[] Content,
    string SourceType,
    string UploadedBy);

/// <summary>记录设备停机命令。</summary>
public sealed record RecordDowntimeCommand(
    int AssetId,
    int? StationId,
    DowntimeCategory Category,
    DowntimeSource Source,
    DateTime StartedAt,
    DateTime? EndedAt,
    long? AlarmIncidentId,
    long? RepairRecordId,
    string Reason,
    string RecordedBy);

/// <summary>保存备件命令。</summary>
public sealed record SaveSparePartCommand(
    int Id,
    string PartCode,
    string Name,
    string Specification,
    string Unit,
    int StockQuantity,
    int MinStockThreshold,
    string Location,
    string? Remark,
    string Actor);

/// <summary>领用/消耗备件命令。</summary>
public sealed record ConsumeSparePartCommand(
    int SparePartId,
    int AssetId,
    long? RepairRecordId,
    long? MaintenanceTaskId,
    int Quantity,
    string UsedBy,
    string? Remark);

/// <summary>登记校准记录命令。</summary>
public sealed record AddCalibrationRecordCommand(
    int AssetId,
    DateTime CalibratedAt,
    DateTime? NextDueAt,
    string CertificateNo,
    string Agency,
    bool Passed,
    string CalibratedBy,
    string? Notes);

/// <summary>资产完整详情视图。</summary>
public sealed record AssetDetailView(
    EquipmentAsset Asset,
    IReadOnlyList<MaintenancePlan> Plans,
    IReadOnlyList<MaintenanceTask> Tasks,
    IReadOnlyList<RepairRecord> Repairs,
    IReadOnlyList<DowntimeRecord> Downtimes,
    IReadOnlyList<CalibrationRecord> Calibrations,
    IReadOnlyList<SparePartUsage> SparePartUsages,
    IReadOnlyList<PlcAssetChangeHistory> PlcHistory,
    AssetReliabilityMetrics Reliability);
