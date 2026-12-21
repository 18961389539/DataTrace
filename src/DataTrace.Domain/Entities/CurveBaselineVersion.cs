using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>
/// 曲线基线版本：记录来源样本、型号、工站、系列、版本与批准时间。
/// 新版本先作为候选观察历史合格/异常样本的误判变化，批准后才进入运行基线缓存，
/// 且仅对批准后新入线的托盘会话生效；已冻结基线的在制件继续沿用旧版本。
/// </summary>
public class CurveBaselineVersion
{
    public int Id { get; set; }

    /// <summary>同型号、同工站、同曲线、同系列的递增版本号。</summary>
    public int Version { get; set; }

    public int CurveDefinitionId { get; set; }
    public string CurveCode { get; set; } = "";
    public string CurveName { get; set; } = "";
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public string SeriesName { get; set; } = "";
    public string RecipeCode { get; set; } = "";

    /// <summary>模板 JSON（CurveTemplate 序列化）。</summary>
    public string TemplateJson { get; set; } = "";

    public int SourceSampleCount { get; set; }
    public string SourceSampleIdsJson { get; set; } = "[]";
    public DateTime? SourceFrom { get; set; }
    public DateTime? SourceTo { get; set; }

    public CurveBaselineStatus Status { get; set; } = CurveBaselineStatus.Observing;
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public string? RejectReason { get; set; }
    public DateTime? EffectiveFrom { get; set; }
    public bool IsActive { get; set; }

    // 观察结果：历史合格/异常样本在旧基线与新基线上的误判变化
    public int ObservationQualifiedChecked { get; set; }
    public int ObservationAbnormalChecked { get; set; }
    public int ObservationOldFalsePositive { get; set; }
    public int ObservationNewFalsePositive { get; set; }
    public int ObservationOldFalseNegative { get; set; }
    public int ObservationNewFalseNegative { get; set; }
    public int ObservationChangedQualified { get; set; }
    public int ObservationChangedAbnormal { get; set; }
    public string ObservationJson { get; set; } = "{}";
}
