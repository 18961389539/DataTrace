using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Validation;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 工单档案。刻意不参与 <see cref="GetSnapshotAsync"/> 与配置修订：它不影响采集判定，
/// 修改工单不应该让采集器重载，也不应该出现在"回滚整份配置"的范围里。
/// </summary>
partial class ConfigRepository
{
    public Task<IReadOnlyList<WorkOrder>> GetWorkOrdersAsync(CancellationToken cancellationToken = default)
        => ReadListAsync(
            db => db.WorkOrders.AsNoTracking()
                .Include(x => x.Recipe)
                .OrderBy(x => x.Status)
                .ThenByDescending(x => x.CreatedAt)
                .ThenBy(x => x.Code)
                .ToListAsync(cancellationToken),
            cancellationToken);

    public Task<WorkOrder?> GetWorkOrderAsync(int id, CancellationToken cancellationToken = default)
        => ReadAsync(
            db => db.WorkOrders.AsNoTracking()
                .Include(x => x.Recipe)
                .FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
            cancellationToken);

    public async Task SaveWorkOrderAsync(WorkOrder workOrder, CancellationToken cancellationToken = default)
    {
        workOrder.Code = (workOrder.Code ?? "").Trim();
        workOrder.Model = string.IsNullOrWhiteSpace(workOrder.Model) ? null : workOrder.Model.Trim();
        workOrder.Remark = string.IsNullOrWhiteSpace(workOrder.Remark) ? null : workOrder.Remark.Trim();
        workOrder.StartDate = workOrder.StartDate?.Date;
        workOrder.EndDate = workOrder.EndDate?.Date;

        if (WorkOrderRules.CodeError(workOrder.Code) is { } codeError)
        {
            throw new InvalidOperationException(codeError);
        }

        if (WorkOrderRules.PlannedQuantityError(workOrder.PlannedQuantity) is { } quantityError)
        {
            throw new InvalidOperationException(quantityError);
        }

        if (WorkOrderRules.DateRangeError(workOrder.StartDate, workOrder.EndDate) is { } dateError)
        {
            throw new InvalidOperationException(dateError);
        }

        if (WorkOrderRules.StatusError(workOrder.Status) is { } statusError)
        {
            throw new InvalidOperationException(statusError);
        }

        if (WorkOrderRules.RemarkError(workOrder.Remark) is { } remarkError)
        {
            throw new InvalidOperationException(remarkError);
        }

        if (ProductModelRules.Error(workOrder.Model) is { } modelError)
        {
            throw new InvalidOperationException(modelError);
        }

        if (workOrder.RecipeId is int recipeId
            && !await _db.Recipes.AsNoTracking().AnyAsync(x => x.Id == recipeId, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("所选产品型号不存在，可能已被删除");
        }

        var conflict = await _db.WorkOrders.AsNoTracking()
            .AnyAsync(x => x.Id != workOrder.Id && x.Code.ToLower() == workOrder.Code.ToLower(), cancellationToken)
            .ConfigureAwait(false);
        if (conflict)
        {
            throw new InvalidOperationException($"工单号「{workOrder.Code}」已存在");
        }

        // 导航属性可能指着列表里那份未跟踪的型号；只按外键落库，避免 EF 试图把型号一起插入。
        workOrder.Recipe = null;

        if (workOrder.Id == 0)
        {
            workOrder.CreatedAt = DateTime.Now;
            workOrder.IsCurrent = false;
            _db.WorkOrders.Add(workOrder);
        }
        else
        {
            var existing = await _db.WorkOrders
                .FirstOrDefaultAsync(x => x.Id == workOrder.Id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("工单不存在，可能已被删除");
            if (!WorkOrderRules.CanModify(existing.Status))
            {
                throw new InvalidOperationException($"工单「{existing.Code}」已完成，不能被直接修改");
            }
            existing.Code = workOrder.Code;
            existing.RecipeId = workOrder.RecipeId;
            existing.Model = workOrder.Model;
            existing.BindingMode = workOrder.BindingMode;
            existing.PlannedQuantity = workOrder.PlannedQuantity;
            existing.Status = workOrder.Status;
            existing.StartDate = workOrder.StartDate;
            existing.EndDate = workOrder.EndDate;
            existing.Remark = workOrder.Remark;

            // 当前工单必须处于生产中；改完成/取消/待生产即自动摘掉当前标记。
            if (existing.Status != WorkOrderStatus.InProgress)
            {
                existing.IsCurrent = false;
                existing.CurrentSince = null;
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 设置当前工单：传 null 表示取消。设为当前时状态一并改为生产中，
    /// 保证全系统最多一张当前工单。
    /// </summary>
    public async Task SetCurrentWorkOrderAsync(int? id, CancellationToken cancellationToken = default)
    {
        var current = await _db.WorkOrders
            .Where(x => x.IsCurrent)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var order in current)
        {
            order.IsCurrent = false;
            order.CurrentSince = null;
        }

        if (id is int workOrderId)
        {
            var target = await _db.WorkOrders
                .FirstOrDefaultAsync(x => x.Id == workOrderId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("工单不存在，可能已被删除");
            if (!WorkOrderRules.CanBeCurrent(target.Status))
            {
                throw new InvalidOperationException($"状态为「{StatusLabel(target.Status)}」的工单不能设为当前");
            }
            target.IsCurrent = true;
            target.CurrentSince = DateTime.Now;
            target.Status = WorkOrderStatus.InProgress;
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 单一事务：设置当前工单并可同时切换当前型号。先完成全部校验再修改跟踪实体，
    /// 最后只调用一次 SaveChanges，任何一步失败都不会留下“工单切了、型号没切”的半状态。
    /// </summary>
    public async Task SetCurrentWorkOrderWithRecipeAsync(int? id, int? recipeId, CancellationToken cancellationToken = default)
    {
        Recipe? recipe = null;
        if (recipeId is int rid)
        {
            recipe = await _db.Recipes.FirstOrDefaultAsync(x => x.Id == rid, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"型号 {rid} 不存在");
            if (!recipe.Enabled)
            {
                throw new InvalidOperationException($"型号 {recipe.Code} 已停用，不能设为当前型号");
            }
        }

        WorkOrder? target = null;
        if (id is int workOrderId)
        {
            target = await _db.WorkOrders.FirstOrDefaultAsync(x => x.Id == workOrderId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("工单不存在，可能已被删除");
            if (!WorkOrderRules.CanBeCurrent(target.Status))
            {
                throw new InvalidOperationException($"状态为「{StatusLabel(target.Status)}」的工单不能设为当前");
            }
        }

        SystemSettings? settings = null;
        if (recipeId is not null)
        {
            settings = await _db.SystemSettings.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        var current = await _db.WorkOrders.Where(x => x.IsCurrent).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var order in current)
        {
            order.IsCurrent = false;
            order.CurrentSince = null;
        }

        if (target is not null)
        {
            target.IsCurrent = true;
            target.CurrentSince = DateTime.Now;
            target.Status = WorkOrderStatus.InProgress;
        }

        if (recipeId is not null)
        {
            if (settings is not null)
            {
                settings.ActiveRecipeId = recipeId;
            }

            var versionRow = await _db.ConfigVersions.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (versionRow is null)
            {
                _db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
            }
            else
            {
                versionRow.Version++;
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DataTrace.Application.Runtime.WorkOrderProgress> GetWorkOrderProgressAsync(
        WorkOrder order,
        CancellationToken cancellationToken = default)
    {
        if (_analytics is null)
        {
            return new DataTrace.Application.Runtime.WorkOrderProgress(
                order.PlannedQuantity, 0, 0, 0, 0, 0, 0);
        }

        var service = new WorkOrderProgressService(this, _analytics);
        return await service.GetProgressAsync(order, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteWorkOrderAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _db.WorkOrders
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        if (!WorkOrderRules.CanModify(existing.Status))
        {
            throw new InvalidOperationException($"工单「{existing.Code}」已完成，不能被删除");
        }

        _db.WorkOrders.Remove(existing);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task PauseWorkOrderAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _db.WorkOrders
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("工单不存在，可能已被删除");
        if (!WorkOrderRules.CanPause(existing.Status))
        {
            throw new InvalidOperationException($"只有生产中的工单才能暂停（当前为「{StatusLabel(existing.Status)}」）");
        }

        existing.Status = WorkOrderStatus.Paused;
        existing.IsCurrent = false;
        existing.CurrentSince = null;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CompleteWorkOrderAsync(int id, CancellationToken cancellationToken = default)
    {
        var existing = await _db.WorkOrders
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("工单不存在，可能已被删除");
        if (!WorkOrderRules.CanComplete(existing.Status))
        {
            throw new InvalidOperationException($"只有生产中或已暂停的工单才能标记完成（当前为「{StatusLabel(existing.Status)}」）");
        }

        existing.Status = WorkOrderStatus.Completed;
        existing.IsCurrent = false;
        existing.CurrentSince = null;
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DataTrace.Application.Runtime.WorkOrderImportResult> ImportWorkOrdersAsync(
        IReadOnlyList<WorkOrder> orders,
        bool updateExisting = false,
        CancellationToken cancellationToken = default)
    {
        if (orders.Count == 0)
        {
            return new DataTrace.Application.Runtime.WorkOrderImportResult(0, 0, 0);
        }

        var recipeIds = await _db.Recipes.AsNoTracking()
            .Select(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var recipeSet = recipeIds.ToHashSet();

        var existingByCode = (await _db.WorkOrders
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false))
            .ToDictionary(x => x.Code, StringComparer.OrdinalIgnoreCase);

        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var created = 0;
        var updated = 0;
        var skipped = 0;

        foreach (var raw in orders)
        {
            var code = (raw.Code ?? "").Trim();
            var model = string.IsNullOrWhiteSpace(raw.Model) ? null : raw.Model.Trim();
            var remark = string.IsNullOrWhiteSpace(raw.Remark) ? null : raw.Remark.Trim();
            var startDate = raw.StartDate?.Date;
            var endDate = raw.EndDate?.Date;

            if (WorkOrderRules.CodeError(code) is { } codeError)
            {
                throw new InvalidOperationException(codeError);
            }

            if (!seenCodes.Add(code))
            {
                throw new InvalidOperationException($"导入列表中存在重复工单号「{code}」");
            }

            if (WorkOrderRules.PlannedQuantityError(raw.PlannedQuantity) is { } quantityError)
            {
                throw new InvalidOperationException($"工单「{code}」：{quantityError}");
            }

            if (WorkOrderRules.DateRangeError(startDate, endDate) is { } dateError)
            {
                throw new InvalidOperationException($"工单「{code}」：{dateError}");
            }

            if (WorkOrderRules.StatusError(raw.Status) is { } statusError)
            {
                throw new InvalidOperationException($"工单「{code}」：{statusError}");
            }

            if (WorkOrderRules.RemarkError(remark) is { } remarkError)
            {
                throw new InvalidOperationException($"工单「{code}」：{remarkError}");
            }

            if (ProductModelRules.Error(model) is { } modelError)
            {
                throw new InvalidOperationException($"工单「{code}」：{modelError}");
            }

            if (raw.RecipeId is int recipeId && !recipeSet.Contains(recipeId))
            {
                throw new InvalidOperationException($"工单「{code}」所选产品型号不存在");
            }

            if (existingByCode.TryGetValue(code, out var existing))
            {
                if (!updateExisting)
                {
                    skipped++;
                    continue;
                }

                if (!WorkOrderRules.CanModify(existing.Status))
                {
                    throw new InvalidOperationException($"工单「{code}」已完成，不能被导入覆盖");
                }

                existing.RecipeId = raw.RecipeId;
                existing.Model = model;
                existing.BindingMode = raw.BindingMode;
                existing.PlannedQuantity = raw.PlannedQuantity;
                existing.Status = raw.Status;
                existing.StartDate = startDate;
                existing.EndDate = endDate;
                existing.Remark = remark;
                if (existing.Status != WorkOrderStatus.InProgress)
                {
                    existing.IsCurrent = false;
                    existing.CurrentSince = null;
                }

                updated++;
            }
            else
            {
                var entity = new WorkOrder
                {
                    Code = code,
                    RecipeId = raw.RecipeId,
                    Model = model,
                    BindingMode = raw.BindingMode,
                    PlannedQuantity = raw.PlannedQuantity,
                    Status = raw.Status,
                    IsCurrent = false,
                    CurrentSince = null,
                    StartDate = startDate,
                    EndDate = endDate,
                    Remark = remark,
                    CreatedAt = DateTime.Now
                };
                _db.WorkOrders.Add(entity);
                created++;
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new DataTrace.Application.Runtime.WorkOrderImportResult(created, updated, skipped);
    }

    private static string StatusLabel(WorkOrderStatus status) => status switch
    {
        WorkOrderStatus.Pending => "待生产",
        WorkOrderStatus.InProgress => "生产中",
        WorkOrderStatus.Completed => "已完成",
        WorkOrderStatus.Cancelled => "已取消",
        WorkOrderStatus.Paused => "已暂停",
        _ => status.ToString()
    };
}
