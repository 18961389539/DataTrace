using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

public sealed class QualityIncidentEvidence
{
    public long Id { get; set; }
    public long IncidentId { get; set; }
    public QualityIncident Incident { get; set; } = null!;
    public string MonthKey { get; set; } = "";
    public long RecordId { get; set; }
    public QualityEvidencePurpose Purpose { get; set; }
    public string SerialNo { get; set; } = "";
    public string PalletCode { get; set; } = "";
    public string StationCode { get; set; } = "";
    public string RecipeCode { get; set; } = "";
    public DateTime TriggerTime { get; set; }
    public Judgement Judgement { get; set; }
    public short ResultCode { get; set; }
    public string TagSnapshotJson { get; set; } = "[]";
    /// <summary>证据来源类型（如 CollectRecord / SourceAlarm / ManualLink）。</summary>
    public string SourceType { get; set; } = "CollectRecord";
    /// <summary>证据来源标识（如 monthKey:recordId）。</summary>
    public string SourceReference { get; set; } = "";
    /// <summary>证据快照 SHA-256 哈希，确保结构化证据不可篡改。</summary>
    public string ContentHash { get; set; } = "";
}
