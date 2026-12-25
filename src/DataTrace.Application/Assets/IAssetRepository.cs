using DataTrace.Domain.Assets;

namespace DataTrace.Application.Assets;

public interface IAssetRepository
{
    Task<IReadOnlyList<EquipmentAsset>> ListAssetsAsync(CancellationToken cancellationToken = default);
    Task<EquipmentAsset?> GetAssetAsync(int id, CancellationToken cancellationToken = default);
    Task<EquipmentAsset?> GetAssetByCodeAsync(string assetCode, CancellationToken cancellationToken = default);
    Task<int> SaveAssetAsync(EquipmentAsset asset, CancellationToken cancellationToken = default);
    Task DeleteAssetAsync(int id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaintenancePlan>> ListPlansAsync(int? assetId = null, CancellationToken cancellationToken = default);
    Task<MaintenancePlan?> GetPlanAsync(int id, CancellationToken cancellationToken = default);
    Task<int> SavePlanAsync(MaintenancePlan plan, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaintenanceTask>> ListTasksAsync(int? assetId = null, CancellationToken cancellationToken = default);
    Task<MaintenanceTask?> GetTaskAsync(long id, CancellationToken cancellationToken = default);
    Task<long> SaveTaskAsync(MaintenanceTask task, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RepairRecord>> ListRepairsAsync(int? assetId = null, CancellationToken cancellationToken = default);
    Task<RepairRecord?> GetRepairAsync(long id, CancellationToken cancellationToken = default);
    Task<long> SaveRepairAsync(RepairRecord repair, CancellationToken cancellationToken = default);
    Task<RepairAttachment> SaveRepairAttachmentAsync(
        long repairRecordId,
        string fileName,
        string contentType,
        byte[] content,
        string sourceType,
        string uploadedBy,
        CancellationToken cancellationToken = default);
    Task<(RepairAttachment Meta, byte[] Content)?> ReadRepairAttachmentAsync(
        long attachmentId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DowntimeRecord>> ListDowntimesAsync(
        int? assetId = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default);
    Task<DowntimeRecord?> GetDowntimeAsync(long id, CancellationToken cancellationToken = default);
    Task<long> SaveDowntimeAsync(DowntimeRecord downtime, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SparePart>> ListSparePartsAsync(CancellationToken cancellationToken = default);
    Task<SparePart?> GetSparePartAsync(int id, CancellationToken cancellationToken = default);
    Task<int> SaveSparePartAsync(SparePart part, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SparePartUsage>> ListSparePartUsagesAsync(int? assetId = null, CancellationToken cancellationToken = default);
    Task<long> RecordSparePartUsageAsync(SparePartUsage usage, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CalibrationRecord>> ListCalibrationsAsync(int? assetId = null, CancellationToken cancellationToken = default);
    Task<long> SaveCalibrationAsync(CalibrationRecord calibration, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlcAssetChangeHistory>> ListPlcHistoryAsync(int? assetId = null, CancellationToken cancellationToken = default);
    Task<long> AddPlcHistoryAsync(PlcAssetChangeHistory entry, CancellationToken cancellationToken = default);

    /// <summary>同步或创建对应的 TestEquipment 兼容记录。</summary>
    Task SyncLegacyTestEquipmentAsync(EquipmentAsset asset, CalibrationRecord? latestCalibration = null, CancellationToken cancellationToken = default);

    /// <summary>按 PLC ID 查询绑定的资产与配置摘要，用于配置变更自动留痕。</summary>
    Task<IReadOnlyList<EquipmentAsset>> ListAssetsByPlcAsync(int plcConnectionId, CancellationToken cancellationToken = default);

    /// <summary>按工站 ID 查询绑定的资产。</summary>
    Task<IReadOnlyList<EquipmentAsset>> ListAssetsByStationAsync(int stationId, CancellationToken cancellationToken = default);
}
