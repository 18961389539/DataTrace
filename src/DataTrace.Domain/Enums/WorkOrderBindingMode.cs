namespace DataTrace.Domain.Enums;

/// <summary>工单绑定方式：台账模式只做型号/时间窗估算，精确绑定在首站锁定工单快照。</summary>
public enum WorkOrderBindingMode
{
    Ledger = 0,
    Exact = 1
}

/// <summary>查询时对记录工单归属的筛选口径。</summary>
public enum WorkOrderMatchMode
{
    All = 0,
    Bound = 1,
    Inferred = 2,
    Unbound = 3
}
