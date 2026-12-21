using DataTrace.Domain.Entities;

namespace DataTrace.Application.Reporting;

/// <summary>新基线在历史合格/异常样本上的观察结果：用于判断误判是否变多。</summary>
public sealed record CurveBaselineObservation(
    int QualifiedChecked,
    int AbnormalChecked,
    int OldFalsePositive,
    int NewFalsePositive,
    int OldFalseNegative,
    int NewFalseNegative,
    int ChangedQualified,
    int ChangedAbnormal)
{
    public int FalsePositiveDelta => NewFalsePositive - OldFalsePositive;
    public int FalseNegativeDelta => NewFalseNegative - OldFalseNegative;
}

/// <summary>历史波形在新基线上的重算对照（只读，不修改历史原判与 MES）。</summary>
public sealed record CurveBaselineRecalculationItem(
    long CurveRecordId,
    DateTime Time,
    string PalletCode,
    string SerialNo,
    string RecipeCode,
    DataTrace.Domain.Enums.Judgement OriginalJudgement,
    DataTrace.Domain.Evaluation.CurveTemplateVerdict? PreviousBaselineVerdict,
    DataTrace.Domain.Evaluation.CurveTemplateVerdict NewBaselineVerdict,
    double NewRmsZ,
    bool Changed);

public sealed record CurveBaselineRecalculationReport(
    int VersionId,
    int? PreviousVersion,
    int CurveDefinitionId,
    string SeriesName,
    string RecipeCode,
    DateTime From,
    DateTime To,
    int Checked,
    int ChangedCount,
    IReadOnlyList<CurveBaselineRecalculationItem> Items);

public interface ICurveBaselineVersionService
{
    Task<IReadOnlyList<CurveBaselineVersion>> ListVersionsAsync(
        int? curveDefinitionId = null,
        string? seriesName = null,
        CancellationToken cancellationToken = default);

    /// <summary>用历史合格样本建立候选版本，并立即观察新/旧基线在历史合格与异常样本上的误判变化。</summary>
    Task<CurveBaselineVersion> CreateCandidateAsync(
        int curveDefinitionId,
        string? seriesName,
        DateTime from,
        DateTime to,
        string createdBy,
        int maxSamples = 2000,
        CancellationToken cancellationToken = default);

    /// <summary>重新观察指定候选版本的历史误判变化。</summary>
    Task<CurveBaselineVersion> ObserveAsync(
        int versionId,
        DateTime from,
        DateTime to,
        int maxSamples = 2000,
        CancellationToken cancellationToken = default);

    /// <summary>批准候选版本；批准后仅对之后新入线的托盘会话生效。</summary>
    Task<CurveBaselineVersion> ApproveAsync(
        int versionId,
        string approvedBy,
        CancellationToken cancellationToken = default);

    Task<CurveBaselineVersion?> RejectAsync(
        int versionId,
        string actor,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>历史波形在新基线上重算，并给出与原判的对照；不修改历史记录。</summary>
    Task<CurveBaselineRecalculationReport?> RecalculateHistoryAsync(
        int versionId,
        DateTime from,
        DateTime to,
        int maxSamples = 500,
        CancellationToken cancellationToken = default);

    /// <summary>按当前型号汇总已批准且生效的基线版本，供刷新服务写入运行时缓存。</summary>
    Task<DataTrace.Application.Evaluation.CurveBaselineSnapshot> BuildActiveSnapshotAsync(
        CancellationToken cancellationToken = default);
}
