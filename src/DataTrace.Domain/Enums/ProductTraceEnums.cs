namespace DataTrace.Domain.Enums;

/// <summary>返工/复测登记类型：返工改变产品，复测只重新验证。</summary>
public enum ProductReworkKind
{
    Rework = 0,
    Retest = 1
}

/// <summary>返工/复测结论：待复测时最终结果保持待定。</summary>
public enum ProductReworkResult
{
    Pending = 0,
    Ok = 1,
    Ng = 2
}

/// <summary>单件产品工站序列异常类型。</summary>
public enum TraceAnomalyKind
{
    /// <summary>前序工站缺失但后续工站已有记录（跳站）。</summary>
    SkippedStation = 0,

    /// <summary>工站没有任何生产记录（漏站）。</summary>
    MissingStation = 1,

    /// <summary>同一会话内同一工站重复过站。</summary>
    DuplicateStation = 2
}

/// <summary>测试设备校准状态。</summary>
public enum EquipmentCalibrationStatus
{
    /// <summary>未登记校准信息或校准日期缺失。</summary>
    NotCalibrated = 0,

    /// <summary>校准在有效期内。</summary>
    Valid = 1,

    /// <summary>距离下次校准不足预警天数。</summary>
    ExpiringSoon = 2,

    /// <summary>校准已过期。</summary>
    Expired = 3
}
