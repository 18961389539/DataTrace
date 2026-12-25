using DataTrace.Domain.Enums;

namespace DataTrace.Application.Diagnostics;

/// <summary>故障案例中的可点击证据/追溯链接。</summary>
public sealed record FaultCaseLink(string Label, string Url, string? Kind = null);

/// <summary>故障知识案例完整内容。</summary>
public sealed record FaultKnowledgeCaseDetail(
    long Id,
    string CaseNumber,
    string Symptom,
    string EquipmentName,
    int? StationId,
    string StationCode,
    string PlcBrand,
    string AlarmCode,
    string FaultData,
    string RootCause,
    string Solution,
    int HandlingDurationMinutes,
    string VerificationResult,
    string ConfigChangeRecord,
    DateTime OccurredAt,
    long? SourceIncidentId,
    string? SourceIncidentNumber,
    string? SourceIncidentTitle,
    IReadOnlyList<FaultCaseLink> EvidenceLinks,
    bool HasConfigSnapshot,
    string CreatedBy,
    DateTime CreatedAt,
    string UpdatedBy,
    DateTime UpdatedAt);

/// <summary>案例列表摘要。</summary>
public sealed record FaultKnowledgeCaseSummary(
    long Id,
    string CaseNumber,
    string Symptom,
    string EquipmentName,
    string StationCode,
    string PlcBrand,
    string AlarmCode,
    string RootCause,
    int HandlingDurationMinutes,
    long? SourceIncidentId,
    string? SourceIncidentNumber,
    DateTime OccurredAt,
    DateTime UpdatedAt);

/// <summary>列表筛选条件。</summary>
public sealed record FaultKnowledgeSearchRequest
{
    public string? Keyword { get; init; }
    public string? StationCode { get; init; }
    public string? PlcBrand { get; init; }
    public int Take { get; init; } = 100;
}

/// <summary>新增/编辑故障案例的输入。</summary>
public sealed record FaultKnowledgeCaseRequest
{
    /// <summary>为空表示新建；非空表示编辑已有案例。</summary>
    public long? Id { get; init; }
    public string Symptom { get; init; } = "";
    public string EquipmentName { get; init; } = "";
    public int? StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string PlcBrand { get; init; } = "";
    public string AlarmCode { get; init; } = "";
    public string FaultData { get; init; } = "";
    public string RootCause { get; init; } = "";
    public string Solution { get; init; } = "";
    public int HandlingDurationMinutes { get; init; }
    public string VerificationResult { get; init; } = "";
    public string ConfigChangeRecord { get; init; } = "";
    public DateTime? OccurredAt { get; init; }
    public long? SourceIncidentId { get; init; }
    public string? SourceIncidentNumber { get; init; }
    public string? SourceIncidentTitle { get; init; }
    public IReadOnlyList<FaultCaseLink>? EvidenceLinks { get; init; }
}

/// <summary>从已关闭质量异常单生成的预填草稿。</summary>
public sealed record FaultKnowledgeDraft
{
    public string Symptom { get; init; } = "";
    public string EquipmentName { get; init; } = "";
    public int? StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string PlcBrand { get; init; } = "";
    public string AlarmCode { get; init; } = "";
    public string FaultData { get; init; } = "";
    public string RootCause { get; init; } = "";
    public string Solution { get; init; } = "";
    public int HandlingDurationMinutes { get; init; }
    public string VerificationResult { get; init; } = "";
    public string ConfigChangeRecord { get; init; } = "";
    public DateTime OccurredAt { get; init; }
    public long? SourceIncidentId { get; init; }
    public string? SourceIncidentNumber { get; init; }
    public string? SourceIncidentTitle { get; init; }
    public IReadOnlyList<FaultCaseLink> EvidenceLinks { get; init; } = [];
    public long? ExistingCaseId { get; init; }
}

/// <summary>可沉淀为知识案例的已关闭质量异常单选项。</summary>
public sealed record ClosedIncidentOption(
    long Id,
    string IncidentNumber,
    string Title,
    string StationCode,
    string? Owner,
    DateTime? ClosedAt,
    bool HasKnowledgeCase);

/// <summary>相似故障匹配输入：可来自当前报警、人工输入的故障现象或从异常单生成的草稿。</summary>
public sealed record FaultKnowledgeMatchRequest
{
    public string? Symptom { get; init; }
    public string? EquipmentName { get; init; }
    public string? StationCode { get; init; }
    public string? PlcBrand { get; init; }
    public string? AlarmCode { get; init; }
    public string? FaultData { get; init; }
    public string? RootCause { get; init; }
    public long? ExcludeCaseId { get; init; }
    public int Take { get; init; } = 3;
}

public sealed record FaultKnowledgeMatch(
    FaultKnowledgeCaseDetail Case,
    double SimilarityScore,
    IReadOnlyList<string> MatchReasons);

/// <summary>匹配结果：TotalSimilarCases 是全部达到相似阈值的案例数，Matches 按相似度取前 Take 条。</summary>
public sealed record FaultKnowledgeMatchResult(
    int TotalSimilarCases,
    IReadOnlyList<FaultKnowledgeMatch> Matches)
{
    public FaultKnowledgeMatch? MostSimilar => Matches.Count > 0 ? Matches[0] : null;
}

/// <summary>当前未解除报警自动匹配到的相似历史案例。</summary>
public sealed record ActiveAlarmFaultMatch(
    long AlarmId,
    string AlarmCode,
    string Message,
    string StationCode,
    string StationLabel,
    DateTime RaisedAt,
    FaultKnowledgeMatchResult Match);

public sealed record FaultConfigComparisonItem(
    string Field,
    string CaseValue,
    string CurrentValue,
    bool Changed);

/// <summary>案例登记时配置快照与当前配置的差异。</summary>
public sealed record FaultConfigComparison(
    long CaseId,
    string CaseNumber,
    int? CaseConfigVersion,
    long? CaseRevisionId,
    int CurrentConfigVersion,
    long? CurrentRevisionId,
    bool SnapshotAvailable,
    IReadOnlyList<FaultConfigComparisonItem> Items,
    string? ConfigChangeRecord);

public interface IFaultKnowledgeService
{
    Task<IReadOnlyList<FaultKnowledgeCaseSummary>> ListAsync(
        FaultKnowledgeSearchRequest? request = null,
        CancellationToken cancellationToken = default);

    Task<FaultKnowledgeCaseDetail?> GetAsync(long id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ClosedIncidentOption>> ListClosedIncidentsAsync(
        string? keyword = null,
        CancellationToken cancellationToken = default);

    /// <summary>把已关闭质量异常单的标题、描述、处置、根因、措施、验证、复核、证据与配置日志预填为案例草稿。</summary>
    Task<FaultKnowledgeDraft> BuildDraftFromIncidentAsync(long incidentId, CancellationToken cancellationToken = default);

    /// <summary>新建或编辑故障案例；新建且来源异常单已有案例时直接返回已有案例，不重复创建。</summary>
    Task<FaultKnowledgeCaseDetail> SaveAsync(
        FaultKnowledgeCaseRequest request,
        string actor,
        CancellationToken cancellationToken = default);

    Task<FaultKnowledgeMatchResult> MatchAsync(
        FaultKnowledgeMatchRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>按当前未解除报警自动匹配相似历史案例（最近最严重的 alarmCount 条报警）。</summary>
    Task<IReadOnlyList<ActiveAlarmFaultMatch>> MatchActiveAlarmsAsync(
        int alarmCount = 3,
        CancellationToken cancellationToken = default);

    /// <summary>把案例登记时的配置快照与当前配置逐项对比，供“对比当前配置”使用。</summary>
    Task<FaultConfigComparison?> CompareConfigAsync(long caseId, CancellationToken cancellationToken = default);
}

public static class FaultKnowledgeLabels
{
    public static readonly IReadOnlyList<string> PlcBrandOptions =
    [
        "三菱 MC 3E", "西门子 S7", "Modbus TCP", "汇川 H5U", "信捷网口", "欧姆龙 FINS", "基恩士 KV", "模拟器"
    ];

    public static string PlcBrandName(PlcBrand brand) => brand switch
    {
        PlcBrand.Simulator => "模拟器",
        PlcBrand.MitsubishiMc3E => "三菱 MC 3E",
        PlcBrand.SiemensS7 => "西门子 S7",
        PlcBrand.ModbusTcp => "Modbus TCP",
        PlcBrand.InovanceH5U => "汇川 H5U",
        PlcBrand.XinjeModbusTcp => "信捷网口",
        PlcBrand.OmronFins => "欧姆龙 FINS",
        PlcBrand.KeyenceKv => "基恩士 KV",
        _ => brand.ToString()
    };

    public static string FormatDuration(int minutes)
    {
        if (minutes <= 0)
        {
            return "0 分钟";
        }

        if (minutes < 60)
        {
            return $"{minutes} 分钟";
        }

        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0 ? $"{hours} 小时" : $"{hours} 小时 {rest} 分钟";
    }
}
