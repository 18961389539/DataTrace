using DataTrace.Domain.Assets;

namespace DataTrace.Application.Assets;

public interface IAssetManagementService
{
    Task<IReadOnlyList<AssetTreeNode>> GetAssetTreeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<EquipmentAsset>> ListAssetsAsync(CancellationToken cancellationToken = default);
    Task<AssetDetailView?> GetAssetDetailAsync(
        int assetId,
        DateTime? metricsFrom = null,
        DateTime? metricsTo = null,
        CancellationToken cancellationToken = default);

    Task<AssetOverviewSummary> GetOverviewSummaryAsync(DateTime? now = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AssetReminderItem>> ListDueRemindersAsync(DateTime? now = null, CancellationToken cancellationToken = default);
    Task<int> RefreshDueRemindersAsync(DateTime? now = null, CancellationToken cancellationToken = default);

    Task<int> SaveAssetAsync(SaveAssetCommand command, CancellationToken cancellationToken = default);
    Task DeleteAssetAsync(int assetId, string actor, CancellationToken cancellationToken = default);
    Task ReplaceAssetPlcAsync(ReplaceAssetPlcCommand command, CancellationToken cancellationToken = default);

    Task RecordPlcOrStationConfigChangeAsync(
        int? plcConnectionId,
        int? stationId,
        PlcChangeType changeType,
        string previousSnapshotJson,
        string newSnapshotJson,
        string reason,
        string actor,
        string? correlationId = null,
        CancellationToken cancellationToken = default);

    Task<int> SaveMaintenancePlanAsync(SaveMaintenancePlanCommand command, CancellationToken cancellationToken = default);
    Task<long> GenerateTaskFromPlanAsync(int planId, string actor, CancellationToken cancellationToken = default);
    Task CompleteMaintenanceTaskAsync(CompleteMaintenanceTaskCommand command, CancellationToken cancellationToken = default);

    Task<long> CreateRepairAsync(CreateRepairRecordCommand command, CancellationToken cancellationToken = default);
    Task UpdateRepairAsync(UpdateRepairRecordCommand command, CancellationToken cancellationToken = default);
    Task<RepairAttachment> AddRepairAttachmentAsync(AddRepairAttachmentCommand command, CancellationToken cancellationToken = default);
    Task<(RepairAttachment Meta, byte[] Content)?> ReadRepairAttachmentAsync(long attachmentId, CancellationToken cancellationToken = default);

    Task<long> RecordDowntimeAsync(RecordDowntimeCommand command, CancellationToken cancellationToken = default);
    Task CloseDowntimeAsync(long downtimeId, DateTime endedAt, string actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SparePart>> ListSparePartsAsync(CancellationToken cancellationToken = default);
    Task<int> SaveSparePartAsync(SaveSparePartCommand command, CancellationToken cancellationToken = default);
    Task<long> ConsumeSparePartAsync(ConsumeSparePartCommand command, CancellationToken cancellationToken = default);

    Task<long> AddCalibrationAsync(AddCalibrationRecordCommand command, CancellationToken cancellationToken = default);
}
