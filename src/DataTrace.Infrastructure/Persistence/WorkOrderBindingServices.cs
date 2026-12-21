using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>采集侧读取当前精确绑定工单；台账工单不返回快照。</summary>
public sealed class CurrentWorkOrderReader : ICurrentWorkOrderReader
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;

    public CurrentWorkOrderReader(IDbContextFactory<ConfigDbContext> factory)
    {
        _factory = factory;
    }

    public async Task<WorkOrderBindingSnapshot?> GetCurrentExactAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var order = await db.WorkOrders.AsNoTracking()
            .Include(item => item.Recipe)
            .FirstOrDefaultAsync(item => item.IsCurrent, cancellationToken)
            .ConfigureAwait(false);
        if (order is null || order.BindingMode != WorkOrderBindingMode.Exact)
        {
            return null;
        }

        var model = !string.IsNullOrWhiteSpace(order.Model) ? order.Model : order.Recipe?.Model;
        return new WorkOrderBindingSnapshot(
            order.Id,
            order.Code,
            model,
            order.Recipe?.Code,
            DateTime.Now,
            WorkOrderBindingMode.Exact);
    }
}

/// <summary>工单进度：精确绑定按工单标识统计；台账模式沿用型号与时间窗估算。</summary>
public sealed class WorkOrderProgressService : IWorkOrderProgressService
{
    private readonly IConfigRepository _config;
    private readonly IRuntimeAnalytics _analytics;

    public WorkOrderProgressService(IConfigRepository config, IRuntimeAnalytics analytics)
    {
        _config = config;
        _analytics = analytics;
    }

    public async Task<WorkOrderProgress> GetProgressAsync(
        DataTrace.Domain.Entities.WorkOrder order,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var lastStationId = snapshot.Stations
            .Where(station => station.Enabled && station.IsLastStation)
            .OrderByDescending(station => station.Sequence)
            .Select(station => (int?)station.Id)
            .FirstOrDefault();

        if (order.BindingMode == WorkOrderBindingMode.Exact)
        {
            return await _analytics.GetWorkOrderProgressAsync(new WorkOrderProgressQuery(
                order.Id,
                order.Code,
                null,
                null,
                null,
                lastStationId,
                order.PlannedQuantity), cancellationToken).ConfigureAwait(false);
        }

        var recipeCode = order.Recipe?.Code;
        if (string.IsNullOrWhiteSpace(recipeCode) && !string.IsNullOrWhiteSpace(order.Model))
        {
            recipeCode = snapshot.Recipes.FirstOrDefault(recipe =>
                string.Equals(recipe.Model, order.Model, StringComparison.OrdinalIgnoreCase))?.Code;
        }

        var from = order.CurrentSince ?? order.StartDate?.Date;
        var to = order.EndDate?.Date.AddDays(1).AddTicks(-1);
        if (from is null && to is null && order.CurrentSince is null)
        {
            to = DateTime.Now;
        }

        return await _analytics.GetWorkOrderProgressAsync(new WorkOrderProgressQuery(
            null,
            order.Code,
            recipeCode,
            from,
            to,
            lastStationId,
            order.PlannedQuantity,
            UseInferredLedger: true), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>有权限人员补认历史记录工单归属，并写入审计日志。</summary>
public sealed class WorkOrderAssociationService : IWorkOrderAssociationService
{
    private readonly IConfigRepository _config;
    private readonly IRuntimeStore _runtime;
    private readonly IAuditLogger _audit;
    private readonly IConfigurationAuthorizer? _authorizer;

    public WorkOrderAssociationService(
        IConfigRepository config,
        IRuntimeStore runtime,
        IAuditLogger audit,
        IConfigurationAuthorizer? authorizer = null)
    {
        _config = config;
        _runtime = runtime;
        _audit = audit;
        _authorizer = authorizer;
    }

    public async Task<WorkOrderAssociationResult> ReassignAsync(
        int workOrderId,
        string monthKey,
        IReadOnlyList<long> recordIds,
        string operatorName,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (recordIds.Count == 0)
        {
            throw new InvalidOperationException("请选择要补认工单归属的记录");
        }

        if (string.IsNullOrWhiteSpace(operatorName))
        {
            throw new InvalidOperationException("补认操作必须记录操作人");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidOperationException("补认操作必须填写原因");
        }

        if (_authorizer is not null)
        {
            await _authorizer.AuthorizePermissionAsync(operatorName, AppPermission.ConfigModify, cancellationToken)
                .ConfigureAwait(false);
        }

        var order = await _config.GetWorkOrderAsync(workOrderId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("工单不存在，可能已被删除");
        var model = !string.IsNullOrWhiteSpace(order.Model) ? order.Model : order.Recipe?.Model;
        var binding = new WorkOrderBindingSnapshot(
            order.Id,
            order.Code,
            model,
            order.Recipe?.Code,
            DateTime.Now,
            order.BindingMode);

        var updated = await _runtime.AssignWorkOrderAsync(monthKey, recordIds, binding, cancellationToken)
            .ConfigureAwait(false);
        await _audit.WriteAsync(
            operatorName,
            "ReassignWorkOrder",
            "CollectRecord",
            $"{monthKey}:{string.Join(",", recordIds)}",
            "workOrder=(inferred/unbound)",
            $"workOrder={order.Code}; workOrderId={order.Id}; model={model ?? "-"}; reason={reason.Trim()}",
            cancellationToken).ConfigureAwait(false);
        return new WorkOrderAssociationResult(updated, updated == 0 ? 0 : recordIds.Count);
    }
}
