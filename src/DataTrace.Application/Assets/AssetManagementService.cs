using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Domain.Assets;

namespace DataTrace.Application.Assets;

public sealed class AssetManagementService : IAssetManagementService
{
    private const int DefaultCalibrationLeadDays = 7;

    private readonly IAssetRepository _repository;
    private readonly IConfigRepository? _configRepository;
    private readonly IAuditLogger? _audit;
    private readonly IConfigurationAuthorizer? _authorizer;

    public AssetManagementService(
        IAssetRepository repository,
        IConfigRepository? configRepository = null,
        IAuditLogger? audit = null,
        IConfigurationAuthorizer? authorizer = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _configRepository = configRepository;
        _audit = audit;
        _authorizer = authorizer;
    }

    public async Task<IReadOnlyList<AssetTreeNode>> GetAssetTreeAsync(CancellationToken cancellationToken = default)
    {
        var all = await _repository.ListAssetsAsync(cancellationToken).ConfigureAwait(false);
        var byParent = all
            .GroupBy(a => a.ParentAssetId ?? 0)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.NodeType).ThenBy(x => x.AssetCode).ToList());

        List<AssetTreeNode> BuildChildren(int parentKey)
        {
            if (!byParent.TryGetValue(parentKey, out var items))
            {
                return [];
            }

            return items
                .Select(item => new AssetTreeNode(item, BuildChildren(item.Id)))
                .ToList();
        }

        return BuildChildren(0);
    }

    public Task<IReadOnlyList<EquipmentAsset>> ListAssetsAsync(CancellationToken cancellationToken = default)
        => _repository.ListAssetsAsync(cancellationToken);

    public async Task<AssetDetailView?> GetAssetDetailAsync(
        int assetId,
        DateTime? metricsFrom = null,
        DateTime? metricsTo = null,
        CancellationToken cancellationToken = default)
    {
        var asset = await _repository.GetAssetAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (asset is null)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var to = metricsTo ?? now;
        var from = metricsFrom ?? to.AddDays(-30);

        var plans = await _repository.ListPlansAsync(assetId, cancellationToken).ConfigureAwait(false);
        var tasks = await _repository.ListTasksAsync(assetId, cancellationToken).ConfigureAwait(false);
        var repairs = await _repository.ListRepairsAsync(assetId, cancellationToken).ConfigureAwait(false);
        var downtimes = await _repository.ListDowntimesAsync(assetId, null, null, cancellationToken).ConfigureAwait(false);
        var calibrations = await _repository.ListCalibrationsAsync(assetId, cancellationToken).ConfigureAwait(false);
        var usages = await _repository.ListSparePartUsagesAsync(assetId, cancellationToken).ConfigureAwait(false);
        var plcHistory = await _repository.ListPlcHistoryAsync(assetId, cancellationToken).ConfigureAwait(false);

        var reliability = AssetReliabilityCalculator.Calculate(assetId, from, to, downtimes, repairs);

        return new AssetDetailView(
            asset,
            plans,
            tasks,
            repairs,
            downtimes,
            calibrations,
            usages,
            plcHistory,
            reliability);
    }

    public async Task<AssetOverviewSummary> GetOverviewSummaryAsync(
        DateTime? now = null,
        CancellationToken cancellationToken = default)
    {
        var current = now ?? DateTime.UtcNow;
        var assets = await _repository.ListAssetsAsync(cancellationToken).ConfigureAwait(false);
        var tasks = await _repository.ListTasksAsync(null, cancellationToken).ConfigureAwait(false);
        var repairs = await _repository.ListRepairsAsync(null, cancellationToken).ConfigureAwait(false);

        var dueSoonTasks = tasks.Count(t => t.Status == MaintenanceTaskStatus.DueSoon);
        var overdueTasks = tasks.Count(t => t.Status == MaintenanceTaskStatus.Overdue);

        var calibrationWarningHorizon = current.AddDays(DefaultCalibrationLeadDays);
        var overdueCal = assets.Count(a =>
            a.Status != AssetStatus.Decommissioned
            && a.NextCalibrationDueAt.HasValue
            && a.NextCalibrationDueAt.Value < current);
        var dueSoonCal = assets.Count(a =>
            a.Status != AssetStatus.Decommissioned
            && a.NextCalibrationDueAt.HasValue
            && a.NextCalibrationDueAt.Value >= current
            && a.NextCalibrationDueAt.Value <= calibrationWarningHorizon);

        return new AssetOverviewSummary(
            TotalAssets: assets.Count,
            InServiceCount: assets.Count(a => a.Status == AssetStatus.InService),
            FaultedCount: assets.Count(a => a.Status == AssetStatus.Faulted),
            MaintenanceCount: assets.Count(a => a.Status == AssetStatus.Maintenance),
            DueSoonTaskCount: dueSoonTasks,
            OverdueTaskCount: overdueTasks,
            DueSoonCalibrationCount: dueSoonCal,
            OverdueCalibrationCount: overdueCal,
            OpenRepairCount: repairs.Count(r => r.Status != RepairOrderStatus.Closed));
    }

    public async Task<IReadOnlyList<AssetReminderItem>> ListDueRemindersAsync(
        DateTime? now = null,
        CancellationToken cancellationToken = default)
    {
        var current = now ?? DateTime.UtcNow;
        var assets = (await _repository.ListAssetsAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(a => a.Id);
        var tasks = await _repository.ListTasksAsync(null, cancellationToken).ConfigureAwait(false);

        var reminders = new List<AssetReminderItem>();

        foreach (var task in tasks)
        {
            if (task.Status is not (MaintenanceTaskStatus.DueSoon or MaintenanceTaskStatus.Overdue))
            {
                continue;
            }

            if (!assets.TryGetValue(task.AssetId, out var asset))
            {
                continue;
            }

            reminders.Add(new AssetReminderItem(
                Kind: task.TaskType == MaintenancePlanType.Inspection ? "点检任务" : "保养任务",
                AssetId: asset.Id,
                AssetCode: asset.AssetCode,
                AssetName: asset.Name,
                Title: task.Title,
                DueAt: task.DueAt,
                IsOverdue: task.Status == MaintenanceTaskStatus.Overdue || task.DueAt < current,
                TaskId: task.Id,
                PlanId: task.PlanId));
        }

        var horizon = current.AddDays(DefaultCalibrationLeadDays);
        foreach (var asset in assets.Values)
        {
            if (asset.Status == AssetStatus.Decommissioned || !asset.NextCalibrationDueAt.HasValue)
            {
                continue;
            }

            var dueAt = asset.NextCalibrationDueAt.Value;
            if (dueAt <= horizon)
            {
                reminders.Add(new AssetReminderItem(
                    Kind: "设备校准",
                    AssetId: asset.Id,
                    AssetCode: asset.AssetCode,
                    AssetName: asset.Name,
                    Title: "校准即将到期或已超期",
                    DueAt: dueAt,
                    IsOverdue: dueAt < current));
            }
        }

        return reminders
            .OrderByDescending(r => r.IsOverdue)
            .ThenBy(r => r.DueAt)
            .ToList();
    }

    public async Task<int> RefreshDueRemindersAsync(DateTime? now = null, CancellationToken cancellationToken = default)
    {
        var current = now ?? DateTime.UtcNow;
        var plans = await _repository.ListPlansAsync(null, cancellationToken).ConfigureAwait(false);
        var tasks = await _repository.ListTasksAsync(null, cancellationToken).ConfigureAwait(false);
        var updatedCount = 0;

        // 1. 为临期维保计划生成任务实例
        foreach (var plan in plans.Where(p => p.Enabled && p.NextDueAt.HasValue))
        {
            var dueAt = plan.NextDueAt!.Value;
            var leadWindowStart = dueAt.AddDays(-Math.Max(0, plan.LeadReminderDays));
            if (current < leadWindowStart)
            {
                continue;
            }

            var hasOpenTask = tasks.Any(t =>
                t.PlanId == plan.Id
                && t.Status is not (MaintenanceTaskStatus.Completed or MaintenanceTaskStatus.Skipped));
            if (hasOpenTask)
            {
                continue;
            }

            var initialStatus = dueAt < current
                ? MaintenanceTaskStatus.Overdue
                : MaintenanceTaskStatus.DueSoon;

            var newTask = new MaintenanceTask
            {
                PlanId = plan.Id,
                AssetId = plan.AssetId,
                TaskNumber = $"MT-{current:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
                TaskType = plan.PlanType,
                Title = plan.Title,
                DueAt = dueAt,
                Status = initialStatus,
                AssignedTo = string.IsNullOrWhiteSpace(plan.DefaultAssignee) ? null : plan.DefaultAssignee,
                ChecklistResultsJson = plan.ChecklistJson,
                RemindedAt = current,
                CreatedAt = current
            };

            await _repository.SaveTaskAsync(newTask, cancellationToken).ConfigureAwait(false);
            plan.LastReminderAt = current;
            await _repository.SavePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            updatedCount++;
        }

        // 2. 更新存量未完成任务的临期/超期状态
        var plansById = plans.ToDictionary(p => p.Id);
        foreach (var task in tasks)
        {
            if (task.Status is MaintenanceTaskStatus.Completed or MaintenanceTaskStatus.Skipped or MaintenanceTaskStatus.InProgress)
            {
                continue;
            }

            var leadDays = task.PlanId.HasValue && plansById.TryGetValue(task.PlanId.Value, out var plan)
                ? Math.Max(0, plan.LeadReminderDays)
                : 7;

            var targetStatus = task.DueAt < current
                ? MaintenanceTaskStatus.Overdue
                : task.DueAt <= current.AddDays(leadDays)
                    ? MaintenanceTaskStatus.DueSoon
                    : MaintenanceTaskStatus.Scheduled;

            if (targetStatus != task.Status)
            {
                task.Status = targetStatus;
                if (targetStatus is MaintenanceTaskStatus.DueSoon or MaintenanceTaskStatus.Overdue)
                {
                    task.RemindedAt ??= current;
                }

                await _repository.SaveTaskAsync(task, cancellationToken).ConfigureAwait(false);
                updatedCount++;
            }
        }

        return updatedCount;
    }

    public async Task<int> SaveAssetAsync(SaveAssetCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.Actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);

        var code = (command.AssetCode ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidOperationException("资产编号不能为空。");
        }

        var name = (command.Name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("设备名称不能为空。");
        }

        if (command.ParentAssetId.HasValue && command.ParentAssetId.Value == command.Id && command.Id != 0)
        {
            throw new InvalidOperationException("父级资产不能指向设备自身。");
        }

        var duplicate = await _repository.GetAssetByCodeAsync(code, cancellationToken).ConfigureAwait(false);
        if (duplicate is not null && duplicate.Id != command.Id)
        {
            throw new InvalidOperationException($"资产编号「{code}」已存在，每台设备必须具有唯一资产编号。");
        }

        EquipmentAsset asset;
        var isNew = command.Id == 0;
        int? previousPlcId = null;
        string previousSnapshot = "{}";

        if (isNew)
        {
            asset = new EquipmentAsset
            {
                CreatedAt = DateTime.UtcNow
            };
        }
        else
        {
            asset = await _repository.GetAssetAsync(command.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"未找到设备资产 #{command.Id}。");
            previousPlcId = asset.PlcConnectionId;
            previousSnapshot = BuildAssetPlcSnapshotJson(asset);
        }

        asset.AssetCode = code;
        asset.Name = name;
        asset.NodeType = command.NodeType;
        asset.ParentAssetId = command.ParentAssetId;
        asset.StationId = command.StationId;
        asset.PlcConnectionId = command.PlcConnectionId;
        asset.TagDefinitionId = command.TagDefinitionId;
        asset.Manufacturer = (command.Manufacturer ?? "").Trim();
        asset.Model = (command.Model ?? "").Trim();
        asset.SerialNumber = (command.SerialNumber ?? "").Trim();
        asset.FirmwareVersion = (command.FirmwareVersion ?? "").Trim();
        asset.InstallDate = command.InstallDate;
        asset.CommissionDate = command.CommissionDate;
        asset.WarrantyUntil = command.WarrantyUntil;
        asset.Status = command.Status;
        asset.Location = (command.Location ?? "").Trim();
        asset.Owner = (command.Owner ?? "").Trim();
        asset.Remark = command.Remark?.Trim();
        asset.UpdatedAt = DateTime.UtcNow;
        asset.UpdatedBy = command.Actor;

        var id = await _repository.SaveAssetAsync(asset, cancellationToken).ConfigureAwait(false);
        asset.Id = id;

        await _repository.SyncLegacyTestEquipmentAsync(asset, null, cancellationToken).ConfigureAwait(false);

        if (isNew && asset.PlcConnectionId.HasValue)
        {
            var plcName = await ResolvePlcNameAsync(asset.PlcConnectionId, cancellationToken).ConfigureAwait(false);
            await _repository.AddPlcHistoryAsync(new PlcAssetChangeHistory
            {
                AssetId = id,
                ChangeType = PlcChangeType.InitialBind,
                NewPlcConnectionId = asset.PlcConnectionId,
                NewPlcName = plcName,
                NewSnapshotJson = BuildAssetPlcSnapshotJson(asset),
                Reason = "设备建档初始绑定 PLC",
                ChangedBy = command.Actor,
                ChangedAt = DateTime.UtcNow
            }, cancellationToken).ConfigureAwait(false);
        }
        else if (!isNew && previousPlcId != asset.PlcConnectionId)
        {
            var prevName = await ResolvePlcNameAsync(previousPlcId, cancellationToken).ConfigureAwait(false);
            var newName = await ResolvePlcNameAsync(asset.PlcConnectionId, cancellationToken).ConfigureAwait(false);
            await _repository.AddPlcHistoryAsync(new PlcAssetChangeHistory
            {
                AssetId = id,
                ChangeType = PlcChangeType.PlcReplaced,
                PreviousPlcConnectionId = previousPlcId,
                PreviousPlcName = prevName,
                NewPlcConnectionId = asset.PlcConnectionId,
                NewPlcName = newName,
                PreviousSnapshotJson = previousSnapshot,
                NewSnapshotJson = BuildAssetPlcSnapshotJson(asset),
                Reason = "编辑档案变更关联 PLC",
                ChangedBy = command.Actor,
                ChangedAt = DateTime.UtcNow
            }, cancellationToken).ConfigureAwait(false);
        }

        await WriteAuditAsync(
            command.Actor,
            isNew ? "AssetCreate" : "AssetUpdate",
            "EquipmentAsset",
            code,
            null,
            $"{asset.Name} ({asset.NodeType})",
            cancellationToken).ConfigureAwait(false);

        return id;
    }

    public async Task DeleteAssetAsync(int assetId, string actor, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);
        var asset = await _repository.GetAssetAsync(assetId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到设备资产 #{assetId}。");

        await _repository.DeleteAssetAsync(assetId, cancellationToken).ConfigureAwait(false);
        await WriteAuditAsync(actor, "AssetDelete", "EquipmentAsset", asset.AssetCode, asset.Name, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task ReplaceAssetPlcAsync(ReplaceAssetPlcCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.Actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);

        var asset = await _repository.GetAssetAsync(command.AssetId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到设备资产 #{command.AssetId}。");

        var prevPlcId = asset.PlcConnectionId;
        var prevPlcName = await ResolvePlcNameAsync(prevPlcId, cancellationToken).ConfigureAwait(false);
        var newPlcName = await ResolvePlcNameAsync(command.NewPlcConnectionId, cancellationToken).ConfigureAwait(false);
        var prevSnapshot = BuildAssetPlcSnapshotJson(asset);

        asset.PlcConnectionId = command.NewPlcConnectionId;
        if (!string.IsNullOrWhiteSpace(command.NewFirmwareVersion))
        {
            asset.FirmwareVersion = command.NewFirmwareVersion.Trim();
        }
        asset.UpdatedAt = DateTime.UtcNow;
        asset.UpdatedBy = command.Actor;

        await _repository.SaveAssetAsync(asset, cancellationToken).ConfigureAwait(false);

        await _repository.AddPlcHistoryAsync(new PlcAssetChangeHistory
        {
            AssetId = asset.Id,
            ChangeType = PlcChangeType.PlcReplaced,
            PreviousPlcConnectionId = prevPlcId,
            PreviousPlcName = prevPlcName,
            NewPlcConnectionId = command.NewPlcConnectionId,
            NewPlcName = newPlcName,
            PreviousSnapshotJson = prevSnapshot,
            NewSnapshotJson = BuildAssetPlcSnapshotJson(asset),
            Reason = string.IsNullOrWhiteSpace(command.Reason) ? "现场更换 PLC" : command.Reason.Trim(),
            ChangedBy = command.Actor,
            ChangedAt = DateTime.UtcNow
        }, cancellationToken).ConfigureAwait(false);

        await WriteAuditAsync(
            command.Actor,
            "AssetReplacePlc",
            "EquipmentAsset",
            asset.AssetCode,
            prevPlcName,
            newPlcName,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordPlcOrStationConfigChangeAsync(
        int? plcConnectionId,
        int? stationId,
        PlcChangeType changeType,
        string previousSnapshotJson,
        string newSnapshotJson,
        string reason,
        string actor,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        var targets = new Dictionary<int, EquipmentAsset>();

        if (plcConnectionId.HasValue)
        {
            var byPlc = await _repository.ListAssetsByPlcAsync(plcConnectionId.Value, cancellationToken).ConfigureAwait(false);
            foreach (var asset in byPlc)
            {
                targets[asset.Id] = asset;
            }
        }

        if (stationId.HasValue)
        {
            var byStation = await _repository.ListAssetsByStationAsync(stationId.Value, cancellationToken).ConfigureAwait(false);
            foreach (var asset in byStation)
            {
                targets[asset.Id] = asset;
            }
        }

        var plcName = await ResolvePlcNameAsync(plcConnectionId, cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;

        foreach (var asset in targets.Values)
        {
            await _repository.AddPlcHistoryAsync(new PlcAssetChangeHistory
            {
                AssetId = asset.Id,
                ChangeType = changeType,
                PreviousPlcConnectionId = asset.PlcConnectionId,
                PreviousPlcName = plcName,
                NewPlcConnectionId = asset.PlcConnectionId,
                NewPlcName = plcName,
                PreviousSnapshotJson = string.IsNullOrWhiteSpace(previousSnapshotJson) ? "{}" : previousSnapshotJson,
                NewSnapshotJson = string.IsNullOrWhiteSpace(newSnapshotJson) ? "{}" : newSnapshotJson,
                Reason = reason,
                ChangedBy = actor,
                ChangedAt = now,
                CorrelationId = correlationId
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> SaveMaintenancePlanAsync(SaveMaintenancePlanCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.Actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(command.Title))
        {
            throw new InvalidOperationException("维保计划名称不能为空。");
        }

        var plan = command.Id == 0
            ? new MaintenancePlan { CreatedAt = DateTime.UtcNow }
            : await _repository.GetPlanAsync(command.Id, cancellationToken).ConfigureAwait(false)
              ?? throw new InvalidOperationException($"未找到维保计划 #{command.Id}。");

        plan.AssetId = command.AssetId;
        plan.PlanCode = string.IsNullOrWhiteSpace(command.PlanCode)
            ? $"MP-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}"
            : command.PlanCode.Trim().ToUpperInvariant();
        plan.Title = command.Title.Trim();
        plan.PlanType = command.PlanType;
        plan.TriggerMode = command.TriggerMode;
        plan.IntervalValue = Math.Max(1, command.IntervalValue);
        plan.LeadReminderDays = Math.Max(0, command.LeadReminderDays);
        plan.ChecklistJson = string.IsNullOrWhiteSpace(command.ChecklistJson) ? "[]" : command.ChecklistJson;
        plan.DefaultAssignee = (command.DefaultAssignee ?? "").Trim();
        plan.Enabled = command.Enabled;
        plan.NextDueAt = command.NextDueAt ?? DateTime.UtcNow.AddDays(plan.IntervalValue);
        plan.UpdatedAt = DateTime.UtcNow;
        plan.UpdatedBy = command.Actor;

        var id = await _repository.SavePlanAsync(plan, cancellationToken).ConfigureAwait(false);
        await WriteAuditAsync(command.Actor, "AssetMaintenancePlan", "MaintenancePlan", plan.PlanCode, null, plan.Title, cancellationToken)
            .ConfigureAwait(false);
        return id;
    }

    public async Task<long> GenerateTaskFromPlanAsync(int planId, string actor, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        var plan = await _repository.GetPlanAsync(planId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到维保计划 #{planId}。");

        var now = DateTime.UtcNow;
        var dueAt = plan.NextDueAt ?? now;
        var status = dueAt < now
            ? MaintenanceTaskStatus.Overdue
            : dueAt <= now.AddDays(plan.LeadReminderDays)
                ? MaintenanceTaskStatus.DueSoon
                : MaintenanceTaskStatus.Scheduled;

        var task = new MaintenanceTask
        {
            PlanId = plan.Id,
            AssetId = plan.AssetId,
            TaskNumber = $"MT-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
            TaskType = plan.PlanType,
            Title = plan.Title,
            DueAt = dueAt,
            Status = status,
            AssignedTo = string.IsNullOrWhiteSpace(plan.DefaultAssignee) ? actor : plan.DefaultAssignee,
            ChecklistResultsJson = plan.ChecklistJson,
            CreatedAt = now
        };

        return await _repository.SaveTaskAsync(task, cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteMaintenanceTaskAsync(CompleteMaintenanceTaskCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.CompletedBy, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        var task = await _repository.GetTaskAsync(command.TaskId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到维保任务 #{command.TaskId}。");

        var now = DateTime.UtcNow;
        task.Status = MaintenanceTaskStatus.Completed;
        task.StartedAt ??= now;
        task.CompletedAt = now;
        task.CompletedBy = command.CompletedBy;
        task.ChecklistResultsJson = string.IsNullOrWhiteSpace(command.ChecklistResultsJson)
            ? task.ChecklistResultsJson
            : command.ChecklistResultsJson;
        task.Summary = command.Summary?.Trim();

        await _repository.SaveTaskAsync(task, cancellationToken).ConfigureAwait(false);

        if (task.PlanId.HasValue)
        {
            var plan = await _repository.GetPlanAsync(task.PlanId.Value, cancellationToken).ConfigureAwait(false);
            if (plan is not null)
            {
                plan.LastExecutedAt = now;
                if (plan.TriggerMode == MaintenanceTriggerMode.CalendarDays)
                {
                    plan.NextDueAt = now.AddDays(Math.Max(1, plan.IntervalValue));
                }
                plan.UpdatedAt = now;
                plan.UpdatedBy = command.CompletedBy;
                await _repository.SavePlanAsync(plan, cancellationToken).ConfigureAwait(false);
            }
        }

        await WriteAuditAsync(command.CompletedBy, "AssetCompleteMaintenance", "MaintenanceTask", task.TaskNumber, null, task.Title, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<long> CreateRepairAsync(CreateRepairRecordCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.ReportedBy, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        var asset = await _repository.GetAssetAsync(command.AssetId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到设备资产 #{command.AssetId}。");

        if (string.IsNullOrWhiteSpace(command.Title))
        {
            throw new InvalidOperationException("维修单标题不能为空。");
        }

        var now = DateTime.UtcNow;
        var repair = new RepairRecord
        {
            RepairNumber = $"REP-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}",
            AssetId = asset.Id,
            Title = command.Title.Trim(),
            FaultDescription = (command.FaultDescription ?? "").Trim(),
            Status = string.IsNullOrWhiteSpace(command.AssignedTo) ? RepairOrderStatus.Open : RepairOrderStatus.InProgress,
            AlarmIncidentId = command.AlarmIncidentId,
            ReportedBy = command.ReportedBy,
            ReportedAt = now,
            AssignedTo = command.AssignedTo?.Trim(),
            StartedAt = string.IsNullOrWhiteSpace(command.AssignedTo) ? null : now
        };

        var repairId = await _repository.SaveRepairAsync(repair, cancellationToken).ConfigureAwait(false);

        if (command.CreateDowntime)
        {
            var dt = new DowntimeRecord
            {
                AssetId = asset.Id,
                StationId = asset.StationId,
                Category = command.DowntimeCategory,
                Source = command.AlarmIncidentId.HasValue ? DowntimeSource.AlarmAuto : DowntimeSource.Manual,
                StartedAt = command.DowntimeStartedAt ?? now,
                AlarmIncidentId = command.AlarmIncidentId,
                RepairRecordId = repairId,
                Reason = command.Title.Trim(),
                RecordedBy = command.ReportedBy,
                CreatedAt = now
            };
            var dtId = await _repository.SaveDowntimeAsync(dt, cancellationToken).ConfigureAwait(false);
            repair.Id = repairId;
            repair.DowntimeRecordId = dtId;
            await _repository.SaveRepairAsync(repair, cancellationToken).ConfigureAwait(false);
        }

        if (asset.Status == AssetStatus.InService)
        {
            asset.Status = AssetStatus.Faulted;
            asset.UpdatedAt = now;
            asset.UpdatedBy = command.ReportedBy;
            await _repository.SaveAssetAsync(asset, cancellationToken).ConfigureAwait(false);
        }

        await WriteAuditAsync(command.ReportedBy, "AssetCreateRepair", "RepairRecord", repair.RepairNumber, null, repair.Title, cancellationToken)
            .ConfigureAwait(false);

        return repairId;
    }

    public async Task UpdateRepairAsync(UpdateRepairRecordCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.Actor, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        var repair = await _repository.GetRepairAsync(command.RepairId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到维修单 #{command.RepairId}。");

        var now = DateTime.UtcNow;
        repair.Status = command.Status;
        repair.RootCause = command.RootCause?.Trim();
        repair.RepairActions = command.RepairActions?.Trim();
        repair.EvidenceNotes = command.EvidenceNotes?.Trim();
        if (!string.IsNullOrWhiteSpace(command.AssignedTo))
        {
            repair.AssignedTo = command.AssignedTo.Trim();
        }

        if (command.Status == RepairOrderStatus.InProgress)
        {
            repair.StartedAt ??= now;
        }
        else if (command.Status == RepairOrderStatus.PendingVerification)
        {
            repair.StartedAt ??= now;
            repair.CompletedAt ??= now;
            repair.CompletedBy ??= command.Actor;
        }
        else if (command.Status == RepairOrderStatus.Closed)
        {
            repair.StartedAt ??= now;
            repair.CompletedAt ??= now;
            repair.CompletedBy ??= command.Actor;
            repair.VerifiedAt = now;
            repair.VerifiedBy = command.Actor;
        }

        await _repository.SaveRepairAsync(repair, cancellationToken).ConfigureAwait(false);

        if (command.CloseLinkedDowntime && repair.DowntimeRecordId.HasValue)
        {
            var dt = await _repository.GetDowntimeAsync(repair.DowntimeRecordId.Value, cancellationToken).ConfigureAwait(false);
            if (dt is not null && !dt.EndedAt.HasValue)
            {
                dt.EndedAt = command.DowntimeEndedAt ?? now;
                await _repository.SaveDowntimeAsync(dt, cancellationToken).ConfigureAwait(false);
            }
        }

        if (command.Status == RepairOrderStatus.Closed)
        {
            var asset = await _repository.GetAssetAsync(repair.AssetId, cancellationToken).ConfigureAwait(false);
            if (asset is not null && asset.Status == AssetStatus.Faulted)
            {
                asset.Status = AssetStatus.InService;
                asset.UpdatedAt = now;
                asset.UpdatedBy = command.Actor;
                await _repository.SaveAssetAsync(asset, cancellationToken).ConfigureAwait(false);
            }
        }

        await WriteAuditAsync(command.Actor, "AssetUpdateRepair", "RepairRecord", repair.RepairNumber, null, command.Status.ToString(), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<RepairAttachment> AddRepairAttachmentAsync(AddRepairAttachmentCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.UploadedBy, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        if (command.Content.Length == 0)
        {
            throw new InvalidOperationException("操作证据文件内容不能为空。");
        }

        var attachment = await _repository.SaveRepairAttachmentAsync(
            command.RepairRecordId,
            command.FileName,
            command.ContentType,
            command.Content,
            command.SourceType,
            command.UploadedBy,
            cancellationToken).ConfigureAwait(false);

        await WriteAuditAsync(
            command.UploadedBy,
            "AssetUploadRepairEvidence",
            "RepairAttachment",
            attachment.RepairRecordId.ToString(),
            null,
            attachment.FileName,
            cancellationToken).ConfigureAwait(false);

        return attachment;
    }

    public Task<(RepairAttachment Meta, byte[] Content)?> ReadRepairAttachmentAsync(
        long attachmentId,
        CancellationToken cancellationToken = default)
        => _repository.ReadRepairAttachmentAsync(attachmentId, cancellationToken);

    public async Task<long> RecordDowntimeAsync(RecordDowntimeCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.RecordedBy, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);

        var dt = new DowntimeRecord
        {
            AssetId = command.AssetId,
            StationId = command.StationId,
            Category = command.Category,
            Source = command.Source,
            StartedAt = command.StartedAt,
            EndedAt = command.EndedAt,
            AlarmIncidentId = command.AlarmIncidentId,
            RepairRecordId = command.RepairRecordId,
            Reason = (command.Reason ?? "").Trim(),
            RecordedBy = command.RecordedBy,
            CreatedAt = DateTime.UtcNow
        };

        return await _repository.SaveDowntimeAsync(dt, cancellationToken).ConfigureAwait(false);
    }

    public async Task CloseDowntimeAsync(long downtimeId, DateTime endedAt, string actor, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        var dt = await _repository.GetDowntimeAsync(downtimeId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到停机记录 #{downtimeId}。");

        dt.EndedAt = endedAt;
        await _repository.SaveDowntimeAsync(dt, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SparePart>> ListSparePartsAsync(CancellationToken cancellationToken = default)
        => _repository.ListSparePartsAsync(cancellationToken);

    public async Task<int> SaveSparePartAsync(SaveSparePartCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.Actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);
        var code = (command.PartCode ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(command.Name))
        {
            throw new InvalidOperationException("备件编码和名称不能为空。");
        }

        var part = command.Id == 0
            ? new SparePart()
            : await _repository.GetSparePartAsync(command.Id, cancellationToken).ConfigureAwait(false)
              ?? throw new InvalidOperationException($"未找到备件 #{command.Id}。");

        part.PartCode = code;
        part.Name = command.Name.Trim();
        part.Specification = (command.Specification ?? "").Trim();
        part.Unit = string.IsNullOrWhiteSpace(command.Unit) ? "件" : command.Unit.Trim();
        part.StockQuantity = Math.Max(0, command.StockQuantity);
        part.MinStockThreshold = Math.Max(0, command.MinStockThreshold);
        part.Location = (command.Location ?? "").Trim();
        part.Remark = command.Remark?.Trim();
        part.UpdatedAt = DateTime.UtcNow;
        part.UpdatedBy = command.Actor;

        return await _repository.SaveSparePartAsync(part, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> ConsumeSparePartAsync(ConsumeSparePartCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.UsedBy, AppPermission.AlarmTakeover, cancellationToken).ConfigureAwait(false);
        if (command.Quantity <= 0)
        {
            throw new InvalidOperationException("备件领用数量必须大于 0。");
        }

        var usage = new SparePartUsage
        {
            SparePartId = command.SparePartId,
            AssetId = command.AssetId,
            RepairRecordId = command.RepairRecordId,
            MaintenanceTaskId = command.MaintenanceTaskId,
            Quantity = command.Quantity,
            UsedBy = command.UsedBy,
            UsedAt = DateTime.UtcNow,
            Remark = command.Remark?.Trim()
        };

        return await _repository.RecordSparePartUsageAsync(usage, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AddCalibrationAsync(AddCalibrationRecordCommand command, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(command.CalibratedBy, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);
        var asset = await _repository.GetAssetAsync(command.AssetId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"未找到设备资产 #{command.AssetId}。");

        var cal = new CalibrationRecord
        {
            AssetId = asset.Id,
            CalibratedAt = command.CalibratedAt,
            NextDueAt = command.NextDueAt,
            CertificateNo = (command.CertificateNo ?? "").Trim(),
            Agency = (command.Agency ?? "").Trim(),
            Passed = command.Passed,
            CalibratedBy = command.CalibratedBy,
            Notes = command.Notes?.Trim(),
            CreatedAt = DateTime.UtcNow
        };

        var calId = await _repository.SaveCalibrationAsync(cal, cancellationToken).ConfigureAwait(false);

        asset.LastCalibrationAt = cal.CalibratedAt;
        asset.NextCalibrationDueAt = cal.NextDueAt;
        asset.UpdatedAt = DateTime.UtcNow;
        asset.UpdatedBy = command.CalibratedBy;
        await _repository.SaveAssetAsync(asset, cancellationToken).ConfigureAwait(false);
        await _repository.SyncLegacyTestEquipmentAsync(asset, cal, cancellationToken).ConfigureAwait(false);

        await WriteAuditAsync(
            command.CalibratedBy,
            "AssetCalibration",
            "CalibrationRecord",
            asset.AssetCode,
            null,
            $"证书:{cal.CertificateNo} 结论:{(cal.Passed ? "合格" : "不合格")}",
            cancellationToken).ConfigureAwait(false);

        return calId;
    }

    private async Task<string> ResolvePlcNameAsync(int? plcId, CancellationToken cancellationToken)
    {
        if (!plcId.HasValue)
        {
            return "未绑定";
        }

        if (_configRepository is null)
        {
            return $"PLC#{plcId.Value}";
        }

        var plc = await _configRepository.GetPlcConnectionAsync(plcId.Value, cancellationToken).ConfigureAwait(false);
        return plc is null ? $"PLC#{plcId.Value}" : $"{plc.Name} ({plc.Host}:{plc.Port})";
    }

    private static string BuildAssetPlcSnapshotJson(EquipmentAsset asset)
        => JsonSerializer.Serialize(new
        {
            asset.AssetCode,
            asset.StationId,
            asset.PlcConnectionId,
            asset.TagDefinitionId,
            asset.FirmwareVersion
        });

    private async Task AuthorizeAsync(string actor, AppPermission permission, CancellationToken cancellationToken)
    {
        if (_authorizer is not null)
        {
            await _authorizer.AuthorizePermissionAsync(actor, permission, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task WriteAuditAsync(
        string actor,
        string action,
        string entityType,
        string entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken)
    {
        if (_audit is not null)
        {
            await _audit.WriteAsync(actor, action, entityType, entityKey, oldValue, newValue, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
