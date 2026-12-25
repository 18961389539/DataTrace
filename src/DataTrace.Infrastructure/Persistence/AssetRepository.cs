using System.Security.Cryptography;
using DataTrace.Application.Assets;
using DataTrace.Application.Storage;
using DataTrace.Domain.Assets;
using DataTrace.Domain.Entities;
using DataTrace.Infrastructure.Backup;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class AssetRepository : IAssetRepository
{
    private readonly IDbContextFactory<ConfigDbContext> _dbFactory;
    private readonly DataRootPaths? _dataRootPaths;

    public AssetRepository(
        IDbContextFactory<ConfigDbContext> dbFactory,
        DataRootPaths? dataRootPaths = null)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _dataRootPaths = dataRootPaths;
    }

    public async Task<IReadOnlyList<EquipmentAsset>> ListAssetsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.EquipmentAssets
            .AsNoTracking()
            .OrderBy(a => a.NodeType)
            .ThenBy(a => a.AssetCode)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<EquipmentAsset?> GetAssetAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.EquipmentAssets
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<EquipmentAsset?> GetAssetByCodeAsync(string assetCode, CancellationToken cancellationToken = default)
    {
        var normalized = (assetCode ?? "").Trim().ToUpperInvariant();
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.EquipmentAssets
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.AssetCode == normalized, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<int> SaveAssetAsync(EquipmentAsset asset, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (asset.Id == 0)
        {
            db.EquipmentAssets.Add(asset);
        }
        else
        {
            var existing = await db.EquipmentAssets
                .FirstOrDefaultAsync(a => a.Id == asset.Id, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                db.EquipmentAssets.Add(asset);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(asset);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return asset.Id;
    }

    public async Task DeleteAssetAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var hasChildren = await db.EquipmentAssets
            .AnyAsync(a => a.ParentAssetId == id, cancellationToken)
            .ConfigureAwait(false);
        if (hasChildren)
        {
            throw new InvalidOperationException("请先删除或迁移该节点下的子级资产。");
        }

        var existing = await db.EquipmentAssets
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            db.EquipmentAssets.Remove(existing);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<MaintenancePlan>> ListPlansAsync(int? assetId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.MaintenancePlans.AsNoTracking();
        if (assetId.HasValue)
        {
            query = query.Where(p => p.AssetId == assetId.Value);
        }

        return await query.OrderBy(p => p.NextDueAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MaintenancePlan?> GetPlanAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.MaintenancePlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> SavePlanAsync(MaintenancePlan plan, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (plan.Id == 0)
        {
            db.MaintenancePlans.Add(plan);
        }
        else
        {
            var existing = await db.MaintenancePlans.FirstOrDefaultAsync(p => p.Id == plan.Id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                db.MaintenancePlans.Add(plan);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(plan);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return plan.Id;
    }

    public async Task<IReadOnlyList<MaintenanceTask>> ListTasksAsync(int? assetId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.MaintenanceTasks.AsNoTracking();
        if (assetId.HasValue)
        {
            query = query.Where(t => t.AssetId == assetId.Value);
        }

        return await query.OrderBy(t => t.DueAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MaintenanceTask?> GetTaskAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.MaintenanceTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> SaveTaskAsync(MaintenanceTask task, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (task.Id == 0)
        {
            db.MaintenanceTasks.Add(task);
        }
        else
        {
            var existing = await db.MaintenanceTasks.FirstOrDefaultAsync(t => t.Id == task.Id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                db.MaintenanceTasks.Add(task);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(task);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return task.Id;
    }

    public async Task<IReadOnlyList<RepairRecord>> ListRepairsAsync(int? assetId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.RepairRecords
            .AsNoTracking()
            .Include(r => r.Attachments)
            .Include(r => r.SparePartUsages)
            .AsQueryable();

        if (assetId.HasValue)
        {
            query = query.Where(r => r.AssetId == assetId.Value);
        }

        return await query.OrderByDescending(r => r.ReportedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<RepairRecord?> GetRepairAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.RepairRecords
            .AsNoTracking()
            .Include(r => r.Attachments)
            .Include(r => r.SparePartUsages)
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<long> SaveRepairAsync(RepairRecord repair, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (repair.Id == 0)
        {
            db.RepairRecords.Add(repair);
        }
        else
        {
            var existing = await db.RepairRecords.FirstOrDefaultAsync(r => r.Id == repair.Id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                db.RepairRecords.Add(repair);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(repair);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return repair.Id;
    }

    public async Task<RepairAttachment> SaveRepairAttachmentAsync(
        long repairRecordId,
        string fileName,
        string contentType,
        byte[] content,
        string sourceType,
        string uploadedBy,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var repairExists = await db.RepairRecords.AnyAsync(r => r.Id == repairRecordId, cancellationToken).ConfigureAwait(false);
        if (!repairExists)
        {
            throw new InvalidOperationException($"未找到维修单 #{repairRecordId}。");
        }

        var safeFileName = FileNameSanitizer.Clean(fileName, "evidence.bin", 120);
        var hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var root = _dataRootPaths?.Root ?? Path.Combine(AppContext.BaseDirectory, "data");
        var relativePath = Path.Combine("asset-evidence", repairRecordId.ToString(), $"{Guid.NewGuid():N}_{safeFileName}");
        var fullPath = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, content, cancellationToken).ConfigureAwait(false);

        var attachment = new RepairAttachment
        {
            RepairRecordId = repairRecordId,
            FileName = safeFileName,
            ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            SizeBytes = content.LongLength,
            Sha256Hash = hash,
            SourceType = string.IsNullOrWhiteSpace(sourceType) ? "ManualUpload" : sourceType,
            StoragePath = relativePath,
            UploadedBy = uploadedBy,
            UploadedAt = DateTime.UtcNow
        };

        db.RepairAttachments.Add(attachment);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return attachment;
    }

    public async Task<(RepairAttachment Meta, byte[] Content)?> ReadRepairAttachmentAsync(
        long attachmentId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var meta = await db.RepairAttachments.AsNoTracking().FirstOrDefaultAsync(a => a.Id == attachmentId, cancellationToken).ConfigureAwait(false);
        if (meta is null)
        {
            return null;
        }

        var root = _dataRootPaths?.Root ?? Path.Combine(AppContext.BaseDirectory, "data");
        var fullPath = Path.Combine(root, meta.StoragePath);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        return (meta, bytes);
    }

    public async Task<IReadOnlyList<DowntimeRecord>> ListDowntimesAsync(
        int? assetId = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.DowntimeRecords.AsNoTracking();
        if (assetId.HasValue)
        {
            query = query.Where(d => d.AssetId == assetId.Value);
        }

        if (from.HasValue)
        {
            query = query.Where(d => (d.EndedAt ?? DateTime.UtcNow) >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(d => d.StartedAt <= to.Value);
        }

        return await query.OrderByDescending(d => d.StartedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DowntimeRecord?> GetDowntimeAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.DowntimeRecords.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> SaveDowntimeAsync(DowntimeRecord downtime, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (downtime.Id == 0)
        {
            db.DowntimeRecords.Add(downtime);
        }
        else
        {
            var existing = await db.DowntimeRecords.FirstOrDefaultAsync(d => d.Id == downtime.Id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                db.DowntimeRecords.Add(downtime);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(downtime);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return downtime.Id;
    }

    public async Task<IReadOnlyList<SparePart>> ListSparePartsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.SpareParts.AsNoTracking().OrderBy(p => p.PartCode).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<SparePart?> GetSparePartAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.SpareParts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> SaveSparePartAsync(SparePart part, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (part.Id == 0)
        {
            db.SpareParts.Add(part);
        }
        else
        {
            var existing = await db.SpareParts.FirstOrDefaultAsync(p => p.Id == part.Id, cancellationToken).ConfigureAwait(false);
            if (existing is null)
            {
                db.SpareParts.Add(part);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(part);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return part.Id;
    }

    public async Task<IReadOnlyList<SparePartUsage>> ListSparePartUsagesAsync(int? assetId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.SparePartUsages.AsNoTracking().Include(u => u.SparePart).AsQueryable();
        if (assetId.HasValue)
        {
            query = query.Where(u => u.AssetId == assetId.Value);
        }

        return await query.OrderByDescending(u => u.UsedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> RecordSparePartUsageAsync(SparePartUsage usage, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var part = await db.SpareParts.FirstOrDefaultAsync(p => p.Id == usage.SparePartId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到备件 #{usage.SparePartId}。");

        if (part.StockQuantity < usage.Quantity)
        {
            throw new InvalidOperationException($"备件「{part.Name}」库存不足（当前 {part.StockQuantity}，领用 {usage.Quantity}）。");
        }

        part.StockQuantity -= usage.Quantity;
        part.UpdatedAt = DateTime.UtcNow;
        part.UpdatedBy = usage.UsedBy;

        db.SparePartUsages.Add(usage);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return usage.Id;
    }

    public async Task<IReadOnlyList<CalibrationRecord>> ListCalibrationsAsync(int? assetId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.CalibrationRecords.AsNoTracking();
        if (assetId.HasValue)
        {
            query = query.Where(c => c.AssetId == assetId.Value);
        }

        return await query.OrderByDescending(c => c.CalibratedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> SaveCalibrationAsync(CalibrationRecord calibration, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.CalibrationRecords.Add(calibration);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return calibration.Id;
    }

    public async Task<IReadOnlyList<PlcAssetChangeHistory>> ListPlcHistoryAsync(int? assetId = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.PlcAssetChangeHistories.AsNoTracking();
        if (assetId.HasValue)
        {
            query = query.Where(h => h.AssetId == assetId.Value);
        }

        return await query.OrderByDescending(h => h.ChangedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AddPlcHistoryAsync(PlcAssetChangeHistory entry, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.PlcAssetChangeHistories.Add(entry);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entry.Id;
    }

    public async Task SyncLegacyTestEquipmentAsync(
        EquipmentAsset asset,
        CalibrationRecord? latestCalibration = null,
        CancellationToken cancellationToken = default)
    {
        if (asset.NodeType != AssetNodeType.Equipment && !asset.LegacyTestEquipmentId.HasValue)
        {
            return;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        string stationCode = "";
        if (asset.StationId.HasValue)
        {
            stationCode = await db.Stations
                .Where(s => s.Id == asset.StationId.Value)
                .Select(s => s.Code)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false) ?? "";
        }

        TestEquipment? legacy = null;
        if (asset.LegacyTestEquipmentId.HasValue)
        {
            legacy = await db.TestEquipments
                .FirstOrDefaultAsync(e => e.Id == asset.LegacyTestEquipmentId.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        legacy ??= await db.TestEquipments
            .FirstOrDefaultAsync(e => e.Code == asset.AssetCode, cancellationToken)
            .ConfigureAwait(false);

        if (legacy is null)
        {
            if (!asset.NextCalibrationDueAt.HasValue && latestCalibration is null)
            {
                return;
            }

            legacy = new TestEquipment
            {
                Code = asset.AssetCode,
                Name = asset.Name,
                StationCode = stationCode,
                Model = asset.Model,
                SerialNumber = asset.SerialNumber,
                CalibrationDate = latestCalibration?.CalibratedAt ?? asset.LastCalibrationAt,
                NextCalibrationDueAt = latestCalibration?.NextDueAt ?? asset.NextCalibrationDueAt,
                CalibrationCertificateNo = latestCalibration?.CertificateNo,
                CalibrationAgency = latestCalibration?.Agency,
                Enabled = asset.Status != AssetStatus.Decommissioned,
                Remark = asset.Remark,
                UpdatedAt = DateTime.UtcNow,
                UpdatedBy = asset.UpdatedBy
            };
            db.TestEquipments.Add(legacy);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            var trackedAsset = await db.EquipmentAssets.FirstOrDefaultAsync(a => a.Id == asset.Id, cancellationToken).ConfigureAwait(false);
            if (trackedAsset is not null)
            {
                trackedAsset.LegacyTestEquipmentId = legacy.Id;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            legacy.Code = asset.AssetCode;
            legacy.Name = asset.Name;
            legacy.StationCode = stationCode;
            legacy.Model = asset.Model;
            legacy.SerialNumber = asset.SerialNumber;
            legacy.CalibrationDate = latestCalibration?.CalibratedAt ?? asset.LastCalibrationAt ?? legacy.CalibrationDate;
            legacy.NextCalibrationDueAt = latestCalibration?.NextDueAt ?? asset.NextCalibrationDueAt ?? legacy.NextCalibrationDueAt;
            if (latestCalibration is not null)
            {
                legacy.CalibrationCertificateNo = latestCalibration.CertificateNo;
                legacy.CalibrationAgency = latestCalibration.Agency;
            }
            legacy.Enabled = asset.Status != AssetStatus.Decommissioned;
            legacy.UpdatedAt = DateTime.UtcNow;
            legacy.UpdatedBy = asset.UpdatedBy;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<EquipmentAsset>> ListAssetsByPlcAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.EquipmentAssets
            .AsNoTracking()
            .Where(a => a.PlcConnectionId == plcConnectionId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<EquipmentAsset>> ListAssetsByStationAsync(int stationId, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.EquipmentAssets
            .AsNoTracking()
            .Where(a => a.StationId == stationId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}
