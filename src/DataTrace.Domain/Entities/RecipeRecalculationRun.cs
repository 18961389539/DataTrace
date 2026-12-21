namespace DataTrace.Domain.Entities;

/// <summary>
/// 配方/限值发布前的历史样本重算结果。独立保存，不回写历史采集记录、原判定或 MES 原文。
/// </summary>
public sealed class RecipeRecalculationRun
{
    public long Id { get; set; }
    public long? DraftId { get; set; }
    public int BaseVersion { get; set; }
    public string RecipeCode { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public int SampleCount { get; set; }
    public int OkToNg { get; set; }
    public int NgToOk { get; set; }
    public int Undetermined { get; set; }
    public int UnchangedOk { get; set; }
    public int UnchangedNg { get; set; }
    public string AffectedPointsJson { get; set; } = "[]";
    public string ResultsJson { get; set; } = "[]";
}
