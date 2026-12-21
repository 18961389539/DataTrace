namespace DataTrace.Domain.Enums;

/// <summary>曲线基线版本状态：候选需先观察历史样本，批准后才对新入线件生效。</summary>
public enum CurveBaselineStatus
{
    Draft = 0,
    Observing = 1,
    Approved = 2,
    Rejected = 3,
    Superseded = 4
}
