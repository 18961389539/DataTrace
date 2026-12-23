using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Evaluation;

/// <summary>曲线分析重新判定结论。</summary>
public enum CurveAnalysisVerdict
{
    /// <summary>缺少标准曲线或样本不足，无法判定。</summary>
    InsufficientData = 0,
    /// <summary>与标准曲线一致。</summary>
    Pass = 1,
    /// <summary>轻度偏离，需要关注。</summary>
    Warning = 2,
    /// <summary>显著偏离，判定为异常。</summary>
    Fail = 3
}

/// <summary>曲线分析选项：判定窗口、容差、窗口检测、对齐与聚类参数。</summary>
public sealed class CurveAnalysisOptions
{
    /// <summary>判定窗口起点（0..1 归一化，可拖动）。</summary>
    public double DecisionStartRatio { get; set; }

    /// <summary>判定窗口终点（0..1 归一化，可拖动）。</summary>
    public double DecisionEndRatio { get; set; } = 1;

    /// <summary>标准曲线相对容差（百分比，按参考曲线量程折算）。</summary>
    public double TolerancePercent { get; set; } = 15;

    /// <summary>绝对容差（工程单位）；与相对容差取较大值。</summary>
    public double AbsoluteTolerance { get; set; }

    public int SlidingWindowSize { get; set; } = 9;
    public double SlidingWindowSigma { get; set; } = 3;

    /// <summary>包络线窗口宽度（采样点数）。</summary>
    public int EnvelopeWindow { get; set; } = 5;

    public int MaxDtwPoints { get; set; } = 96;
    public int MaxChartPoints { get; set; } = 400;
    public int MaxStandardPoints { get; set; } = 256;
    public int ClusterCount { get; set; } = 3;

    /// <summary>标准曲线生成与对比前是否自动对齐起始位置偏差。</summary>
    public bool AutoAlign { get; set; } = true;

    /// <summary>一阶导数突变阈值（均值 + N×标准差）。</summary>
    public int DerivativeSigma { get; set; } = 4;

    public int PeakRadius { get; set; } = 2;
    public double PeakProminenceRatio { get; set; } = 0.03;

    /// <summary>采样间隔（毫秒）；为空时按采集耗时/点数估算。</summary>
    public double? SampleIntervalMs { get; set; }

    public CurveAnalysisOptions Normalize()
    {
        var start = Math.Clamp(double.IsFinite(DecisionStartRatio) ? DecisionStartRatio : 0, 0, 1);
        var end = Math.Clamp(double.IsFinite(DecisionEndRatio) ? DecisionEndRatio : 1, 0, 1);
        if (end < start)
        {
            (start, end) = (end, start);
        }

        return new CurveAnalysisOptions
        {
            DecisionStartRatio = start,
            DecisionEndRatio = end,
            TolerancePercent = Math.Max(0, double.IsFinite(TolerancePercent) ? TolerancePercent : 15),
            AbsoluteTolerance = Math.Max(0, double.IsFinite(AbsoluteTolerance) ? AbsoluteTolerance : 0),
            SlidingWindowSize = Math.Max(3, SlidingWindowSize),
            SlidingWindowSigma = Math.Max(0.5, double.IsFinite(SlidingWindowSigma) ? SlidingWindowSigma : 3),
            EnvelopeWindow = Math.Max(1, EnvelopeWindow),
            MaxDtwPoints = Math.Clamp(MaxDtwPoints, 8, 512),
            MaxChartPoints = Math.Clamp(MaxChartPoints, 20, 5000),
            MaxStandardPoints = Math.Clamp(MaxStandardPoints, 8, 2048),
            ClusterCount = Math.Clamp(ClusterCount, 1, 8),
            AutoAlign = AutoAlign,
            DerivativeSigma = Math.Clamp(DerivativeSigma, 1, 12),
            PeakRadius = Math.Clamp(PeakRadius, 1, 20),
            PeakProminenceRatio = Math.Max(0, double.IsFinite(PeakProminenceRatio) ? PeakProminenceRatio : 0.03),
            SampleIntervalMs = SampleIntervalMs is > 0 && double.IsFinite(SampleIntervalMs.Value)
                ? SampleIntervalMs
                : null
        };
    }
}

/// <summary>曲线分析查询：指定曲线/序列、时间范围、OK/NG 样本数与分析选项。</summary>
public sealed class CurveAnalysisQuery
{
    public int CurveDefinitionId { get; set; }

    /// <summary>序列名；为空时落到主序列（优先 Y 角色）。</summary>
    public string? SeriesName { get; set; }

    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public int OkSampleCount { get; set; } = 20;
    public int NgSampleCount { get; set; } = 10;

    /// <summary>型号编码；为空时按当前型号及其历史编码范围取数。</summary>
    public string? RecipeCode { get; set; }

    public CurveAnalysisOptions Options { get; set; } = new();
}

/// <summary>分析上下文：曲线、工站、序列元数据。</summary>
public sealed class CurveAnalysisContext
{
    public int CurveDefinitionId { get; init; }
    public string CurveCode { get; init; } = "";
    public string CurveName { get; init; } = "";
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public string SeriesName { get; init; } = "";
    public SeriesRole SeriesRole { get; init; } = SeriesRole.Y;
    public string? Unit { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string RecipeCode { get; init; } = "";
    public DateTime GeneratedAt { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>送入分析引擎的原始曲线样本（完整采样）。</summary>
public sealed class CurveAnalysisSampleInput
{
    public long CurveRecordId { get; init; }
    public DateTime Time { get; init; }
    public string PalletCode { get; init; } = "";
    public string RecipeCode { get; init; } = "";
    public Judgement ActualJudgement { get; init; }
    public double DurationMs { get; init; }
    public double[] X { get; init; } = [];
    public double[] Y { get; init; } = [];
}

/// <summary>单条曲线的自动特征值。</summary>
public sealed class CurveFeatureSummary
{
    public double Min { get; init; }
    public int MinIndex { get; init; }
    public double Max { get; init; }
    public int MaxIndex { get; init; }
    public double Mean { get; init; }
    public double StdDev { get; init; }
    public double Integral { get; init; }
    public double Slope { get; init; }
    public double MaxFirstDerivative { get; init; }
    public int MaxFirstDerivativeIndex { get; init; }
    public double MaxSecondDerivative { get; init; }
    public int MaxSecondDerivativeIndex { get; init; }
    public int InflectionCount { get; init; }
    public int PeakCount { get; init; }
    public int ValleyCount { get; init; }
    public double EnvelopeUpperMean { get; init; }
    public double EnvelopeLowerMean { get; init; }
    public double EnvelopeMaxWidth { get; init; }
    public double? DominantFrequencyHz { get; init; }
    public double DominantAmplitude { get; init; }
    public double SpectralEnergy { get; init; }
}

/// <summary>相对标准曲线的形状对比结果与阈值判定。</summary>
public sealed record CurveShapeAssessment(
    double Rms,
    double MeanAbsoluteError,
    double MaxDeviation,
    int MaxDeviationIndex,
    double NormalizedRms,
    double Correlation,
    double Threshold,
    CurveAnalysisVerdict Verdict,
    string Message);

/// <summary>自动标记的异常区段（坐标已映射回原始采样）。</summary>
public sealed record CurveAnalysisAnomalySegment(
    string Kind,
    int StartIndex,
    int EndIndex,
    double StartX,
    double EndX,
    string Severity,
    double Score,
    string Description);

/// <summary>单个工艺阶段（加载/保压/卸载或时间前/中/后段）的独立指标与判定。</summary>
public sealed record CurveSegmentAnalysis(
    string Label,
    int StartIndex,
    int EndIndex,
    double StartX,
    double EndX,
    double Mean,
    double Peak,
    double Integral,
    double Slope,
    CurveAnalysisVerdict Verdict,
    string Reason);

/// <summary>单条历史曲线的综合分析结果。</summary>
public sealed class CurveAnalysisSample
{
    public long CurveRecordId { get; init; }
    public DateTime Time { get; init; }
    public string PalletCode { get; init; } = "";
    public string RecipeCode { get; init; } = "";
    public Judgement ActualJudgement { get; init; }
    public double DurationMs { get; init; }
    public int PointCount { get; init; }
    public int WindowStartIndex { get; init; }
    public int WindowEndIndex { get; init; }
    public double[] ChartX { get; init; } = [];
    public double[] ChartY { get; init; } = [];
    public CurveFeatureSummary Features { get; init; } = new();
    public CurveShapeAssessment? Shape { get; init; }
    public CurveAnalysisVerdict RejudgeVerdict { get; init; }
    public string RejudgeReason { get; init; } = "";
    public double? DtwDistance { get; init; }
    public int? AlignmentLag { get; init; }
    public double? AlignmentCorrelation { get; init; }
    public int ClusterId { get; init; } = -1;
    public string ClusterLabel { get; init; } = "";
    public IReadOnlyList<CurveAnalysisPeakValley> PeaksValleys { get; init; } = [];
    public IReadOnlyList<CurveAnalysisAnomalySegment> Anomalies { get; init; } = [];
    public IReadOnlyList<CurveSegmentAnalysis> Segments { get; init; } = [];
    public IReadOnlyList<CurveFourierPeak> SpectrumPeaks { get; init; } = [];
}

/// <summary>由 OK 样本自动生成的标准曲线（含包络带）。</summary>
public sealed class CurveStandardResult
{
    public double[] X { get; init; } = [];
    public double[] Values { get; init; } = [];
    public double[] Lower { get; init; } = [];
    public double[] Upper { get; init; } = [];
    public int SampleCount { get; init; }
    public DateTime GeneratedAt { get; init; }
    public string Note { get; init; } = "";
}

/// <summary>历史曲线聚类摘要，用于识别不同故障模式。</summary>
public sealed record CurveClusterSummary(
    int ClusterId,
    string Label,
    int Count,
    int NgCount,
    double MeanPeak,
    double MeanIntegral,
    double? MeanDtwDistance,
    string Description);

/// <summary>单条曲线的重新判定结果。</summary>
public sealed record CurveRejudgeItem(
    long CurveRecordId,
    string Label,
    DateTime Time,
    Judgement OriginalJudgement,
    CurveAnalysisVerdict NewVerdict,
    double? MaxDeviation,
    double? DtwDistance,
    bool WouldChange,
    string Reason);

/// <summary>曲线批量重新判定结果。</summary>
public sealed class CurveBatchRejudgeResult
{
    public DateTime ExecutedAt { get; init; }
    public double TolerancePercent { get; init; }
    public int Total { get; init; }
    public int PassCount { get; init; }
    public int WarningCount { get; init; }
    public int FailCount { get; init; }
    public int InsufficientCount { get; init; }
    public int OriginalOkCount { get; init; }
    public int OriginalNgCount { get; init; }
    public int WouldChangeCount { get; init; }
    public IReadOnlyList<CurveRejudgeItem> Items { get; init; } = [];
}

/// <summary>曲线分析报告：叠加曲线、自动标准曲线、特征/分段/异常/聚类与批量重新判定。</summary>
public sealed class CurveAnalysisReport
{
    public int CurveDefinitionId { get; init; }
    public string CurveCode { get; init; } = "";
    public string CurveName { get; init; } = "";
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public string SeriesName { get; init; } = "";
    public SeriesRole SeriesRole { get; init; }
    public string? Unit { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string RecipeCode { get; init; } = "";
    public DateTime GeneratedAt { get; init; }
    public CurveAnalysisOptions Options { get; init; } = new();
    public IReadOnlyList<CurveAnalysisSample> Samples { get; init; } = [];
    public CurveStandardResult? Standard { get; init; }
    public IReadOnlyList<CurveClusterSummary> Clusters { get; init; } = [];
    public CurveBatchRejudgeResult BatchRejudge { get; init; } = new();
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public string? EmptyReason { get; init; }
    public bool HasData => Samples.Count > 0;
}

public interface ICurveAnalysisService
{
    /// <summary>加载历史曲线样本，生成标准曲线并执行全套曲线分析。</summary>
    Task<CurveAnalysisReport> AnalyzeAsync(CurveAnalysisQuery query, CancellationToken cancellationToken = default);

    /// <summary>按当前判定窗口与容差批量重新判定历史曲线的合格性（不修改原始采集记录）。</summary>
    Task<CurveBatchRejudgeResult> RejudgeAsync(CurveAnalysisQuery query, CancellationToken cancellationToken = default);
}
