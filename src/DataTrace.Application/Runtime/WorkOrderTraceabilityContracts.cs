using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Runtime;

/// <summary>首站锁定到托盘会话的工单快照。</summary>
public sealed record WorkOrderBindingSnapshot(
    int WorkOrderId,
    string WorkOrderCode,
    string? Model,
    string? RecipeCode,
    DateTime BoundAt,
    WorkOrderBindingMode BindingMode = WorkOrderBindingMode.Exact);

/// <summary>采集侧只读当前工单：仅当当前工单开启精确绑定时返回快照。</summary>
public interface ICurrentWorkOrderReader
{
    Task<WorkOrderBindingSnapshot?> GetCurrentExactAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 工单进度：以“件（托盘会话/产品）”为统计单位，不累加各工站采集行数。
/// </summary>
public sealed record WorkOrderProgress(
    int? PlannedQuantity,
    int Completed,
    int FirstPassQualified,
    int Reworked,
    int FinalQualified,
    int Scrapped,
    int InProgress,
    string UnitBasis = "件（按托盘会话/产品计数，不按工站采集行数累加）")
{
    public int ProducedQuantity => Completed;

    public int? RemainingQuantity => PlannedQuantity is { } planned ? Math.Max(0, planned - Completed) : null;

    public int? Variance => PlannedQuantity is { } planned ? Completed - planned : null;
}

public sealed record WorkOrderImportResult(int Created, int Updated, int Skipped);

/// <summary>工单进度查询条件：精确绑定按工单标识/快照，台账模式按型号与时间窗推断。</summary>
public sealed record WorkOrderProgressQuery(
    int? WorkOrderId,
    string? WorkOrderCodeSnapshot,
    string? RecipeCode,
    DateTime? From,
    DateTime? To,
    int? LastStationId,
    int? PlannedQuantity,
    bool UseInferredLedger = false);

public interface IWorkOrderProgressService
{
    Task<WorkOrderProgress> GetProgressAsync(WorkOrder order, CancellationToken cancellationToken = default);
}

public sealed record WorkOrderAssociationResult(int UpdatedRecords, int UpdatedSessions);

/// <summary>有权限人员对历史记录补认工单归属，并写入审计。</summary>
public interface IWorkOrderAssociationService
{
    Task<WorkOrderAssociationResult> ReassignAsync(
        int workOrderId,
        string monthKey,
        IReadOnlyList<long> recordIds,
        string operatorName,
        string reason,
        CancellationToken cancellationToken = default);
}
