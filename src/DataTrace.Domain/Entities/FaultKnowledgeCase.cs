namespace DataTrace.Domain.Entities;

/// <summary>
/// 设备故障知识库案例：工程师处理完故障后沉淀的可复用经验。
/// 可从已关闭质量异常单预填，保存故障现象、设备/工站、PLC 品牌、报警代码、现场数据、
/// 根本原因、解决方法、处理耗时、效果验证、配置修改记录、案例登记时配置快照与证据链接。
/// </summary>
public class FaultKnowledgeCase
{
    public long Id { get; set; }

    /// <summary>案例编号（全局唯一，按登记日期 + 随机短码生成）。</summary>
    public string CaseNumber { get; set; } = "";

    /// <summary>故障现象。</summary>
    public string Symptom { get; set; } = "";

    /// <summary>设备名称或编号。</summary>
    public string EquipmentName { get; set; } = "";

    public int? StationId { get; set; }
    public string StationCode { get; set; } = "";

    /// <summary>PLC 品牌（保存中文展示名快照，便于跨交付设备复用）。</summary>
    public string PlcBrand { get; set; } = "";

    /// <summary>报警代码 / 报警规则键。</summary>
    public string AlarmCode { get; set; } = "";

    /// <summary>故障发生时的数据摘要（描述、报警、证据记录、关闭信息等）。</summary>
    public string FaultData { get; set; } = "";

    public string RootCause { get; set; } = "";
    public string Solution { get; set; } = "";

    /// <summary>处理耗时（分钟）。</summary>
    public int HandlingDurationMinutes { get; set; }

    public string VerificationResult { get; set; } = "";
    public string ConfigChangeRecord { get; set; } = "";

    public DateTime OccurredAt { get; set; }

    /// <summary>来源质量异常单 Id（可空）；同一异常单只沉淀一个案例。</summary>
    public long? SourceIncidentId { get; set; }
    public string? SourceIncidentNumber { get; set; }
    public string? SourceIncidentTitle { get; set; }

    /// <summary>证据链接 JSON：[{"label":"原始记录 ...","url":"/query/...","kind":"record"}]。</summary>
    public string EvidenceLinksJson { get; set; } = "[]";

    /// <summary>案例登记时的配置快照 JSON，用于“对比当前配置”。</summary>
    public string? ConfigSnapshotJson { get; set; }

    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}
