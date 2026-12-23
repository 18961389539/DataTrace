namespace DataTrace.Domain.Enums;

/// <summary>交接班报告生命周期：草稿可补充，下一班确认接收后锁定。</summary>
public enum ShiftHandoverStatus
{
    Draft = 0,
    Acknowledged = 1
}

/// <summary>重点异常来源分类。</summary>
public enum ShiftHandoverAnomalyKind
{
    Alarm = 0,
    Trend = 1,
    DefectCause = 2,
    QualityIncident = 3,
    Mes = 4,
    Other = 5
}

/// <summary>交接事项来源：系统自动生成、本班人工补充、上一班未完成延续。</summary>
public enum ShiftHandoverItemOrigin
{
    Auto = 0,
    Manual = 1,
    CarriedOver = 2
}

public enum ShiftHandoverItemStatus
{
    Open = 0,
    Completed = 1
}
