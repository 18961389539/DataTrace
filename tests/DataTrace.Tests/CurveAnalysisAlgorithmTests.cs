using DataTrace.Application.Evaluation;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 曲线分析算法库与编排引擎测试：积分/斜率/导数/峰谷/包络、标准曲线、对比、DTW、
/// 自动对齐、傅里叶、滑动窗口、聚类、分段、判定窗口与批量重新判定。
/// </summary>
public sealed class CurveAnalysisAlgorithmTests
{
    private static readonly double[] Baseline = [0, 2, 4, 6, 8, 10, 8, 6, 4, 2, 0];
    private static readonly double[] Spike = [0, 2, 4, 6, 30, 10, 8, 6, 4, 2, 0];

    private static CurveAnalysisContext Context() => new()
    {
        CurveDefinitionId = 100,
        CurveCode = "CURVE_PRESS",
        CurveName = "压装力曲线",
        StationCode = "ST010",
        StationName = "压装工站",
        SeriesName = "压力",
        SeriesRole = SeriesRole.Y,
        Unit = "N",
        From = new DateTime(2026, 12, 1),
        To = new DateTime(2026, 12, 20),
        RecipeCode = "R1",
        GeneratedAt = new DateTime(2026, 12, 20, 10, 0, 0)
    };

    private static CurveAnalysisSampleInput Input(
        long id,
        string pallet,
        Judgement judgement,
        double[] values,
        DateTime? time = null,
        double[]? x = null)
        => new()
        {
            CurveRecordId = id,
            Time = time ?? new DateTime(2026, 12, 20, 9, 0, 0).AddMinutes(-id),
            PalletCode = pallet,
            RecipeCode = "R1",
            ActualJudgement = judgement,
            DurationMs = 1000,
            X = x ?? CurveAnalysisMath.Range(values.Length),
            Y = values
        };

    // ---------- 基础特征算法 ----------

    [Fact]
    public void Integral_slope_derivatives_and_inflections_follow_standard_definitions()
    {
        double[] values = [0, 1, 2, 3, 4];
        double[] x = [0, 1, 2, 3, 4];
        Assert.Equal(8, CurveAnalysisMath.Integral(values, x), 9);
        Assert.Equal(1, CurveAnalysisMath.Slope(values, x), 9);

        var d1 = CurveAnalysisMath.FirstDerivative(values);
        Assert.Equal(1, d1[2], 9);
        Assert.Equal(1, d1[0], 9);
        Assert.Equal(1, d1[^1], 9);

        double[] quadratic = [0, 1, 4, 9, 16];
        var d2 = CurveAnalysisMath.SecondDerivative(quadratic);
        Assert.Equal(2, d2[1], 9);
        Assert.Equal(2, d2[2], 9);
        Assert.Equal(0, d2[0]);
        Assert.Equal(0, CurveAnalysisMath.CountInflections(d2));
        // 正弦波二阶导数会变号，检测到拐点。
        var sine = Enumerable.Range(0, 25).Select(i => Math.Sin(i * Math.PI / 6)).ToArray();
        Assert.True(CurveAnalysisMath.CountInflections(CurveAnalysisMath.SecondDerivative(sine)) >= 2);
    }

    [Fact]
    public void Peak_valley_and_envelope_detection_find_prominent_points_and_rolling_bounds()
    {
        double[] values = [0, 1, 2, 1, 0, -1, -2, -1, 0];
        var extrema = CurveAnalysisMath.FindPeaksValleys(values, radius: 1, minProminenceRatio: 0.05);
        var peak = Assert.Single(extrema, e => e.IsPeak);
        Assert.Equal(2, peak.Index);
        Assert.Equal(2, peak.Value, 9);
        var valley = Assert.Single(extrema, e => !e.IsPeak);
        Assert.Equal(6, valley.Index);
        Assert.Equal(-2, valley.Value, 9);

        var envelope = CurveAnalysisMath.Envelope([1, 5, 2, 8, 3], windowSize: 3);
        Assert.Equal(5, envelope.Count);
        Assert.Equal(5, envelope[1].Upper, 9);
        Assert.Equal(1, envelope[1].Lower, 9);
        Assert.Equal(8, envelope[2].Upper, 9);
        Assert.Equal(2, envelope[2].Lower, 9);
        Assert.Equal(8, envelope[3].Upper, 9);
    }

    [Fact]
    public void Auto_alignment_and_comparison_and_dtw_quantify_shape_similarity()
    {
        double[] reference = [0, 2, 4, 6, 8, 10, 8, 6, 4, 2, 0];
        double[] shifted = [0, 0, 0, 2, 4, 6, 8, 10, 8, 6, 4];
        var alignment = CurveAnalysisMath.Align(shifted, reference, maxLag: 5);
        Assert.Equal(2, alignment.Lag);
        Assert.True(alignment.Correlation > 0.8);

        var aligned = CurveAnalysisMath.ShiftToReference(shifted, alignment.Lag);
        Assert.Equal(6, aligned[3], 9);
        Assert.Equal(10, aligned[5], 9);

        var identical = CurveAnalysisMath.Compare(reference, reference);
        Assert.Equal(0, identical.Rms, 9);
        Assert.Equal(0, identical.MaxDeviation, 9);
        Assert.Equal(1, identical.Correlation, 9);

        double[] scaled = reference.Select(v => v * 0.5).ToArray();
        var different = CurveAnalysisMath.Compare(reference, scaled);
        Assert.True(different.Rms > 1);
        Assert.True(different.MaxDeviation >= 5);

        var dtwSame = CurveAnalysisMath.Dtw(reference, reference);
        Assert.Equal(0, dtwSame.Distance, 9);
        Assert.Equal(0, dtwSame.NormalizedDistance, 9);
        Assert.True(dtwSame.PathLength >= reference.Length);

        double[] warped = [0, 1, 3, 6, 9, 10, 9, 7, 5, 2, 1, 0];
        var dtwWarped = CurveAnalysisMath.Dtw(CurveAnalysisMath.Resample(reference, 16), CurveAnalysisMath.Resample(warped, 16));
        var dtwDifferent = CurveAnalysisMath.Dtw(CurveAnalysisMath.Resample(reference, 16), CurveAnalysisMath.Resample(scaled, 16), band: 16);
        Assert.True(dtwWarped.NormalizedDistance < dtwDifferent.NormalizedDistance);
        Assert.True(dtwDifferent.NormalizedDistance > 0.01);
    }

    [Fact]
    public void Fourier_analysis_finds_dominant_frequency_of_sampled_sine()
    {
        const double dt = 0.001;
        const int n = 256;
        const int cycles = 15;
        var values = Enumerable.Range(0, n)
            .Select(i => Math.Sin(2 * Math.PI * cycles * i / n))
            .ToArray();

        var result = CurveAnalysisMath.Fourier(values, dt);

        var expectedFrequency = cycles / (n * dt);
        Assert.NotNull(result.DominantFrequencyHz);
        Assert.InRange(result.DominantFrequencyHz!.Value, expectedFrequency - 1, expectedFrequency + 1);
        Assert.True(result.DominantAmplitude > 0.3);
        Assert.NotEmpty(result.Peaks);
        Assert.True(result.SpectralEnergy > 0);
        Assert.Contains(result.Spectrum, p => Math.Abs(p.FrequencyHz - expectedFrequency) < 1);

        var tooShort = CurveAnalysisMath.Fourier([1], dt);
        Assert.Null(tooShort.DominantFrequencyHz);
        Assert.Empty(tooShort.Spectrum);
    }

    [Fact]
    public void Sliding_window_marks_isolated_spike_and_standard_curve_uses_median()
    {
        var values = Enumerable.Repeat(10d, 41).ToArray();
        values[20] = 100;
        var anomalies = CurveAnalysisMath.SlidingWindowAnomalies(values, windowSize: 9, sigmaThreshold: 3);
        Assert.Contains(anomalies, a => a.StartIndex <= 20 && a.EndIndex >= 20);

        var curves = new List<double[]>
        {
            new double[] { 0, 2, 4, 6, 8, 10 },
            new double[] { 0, 2.2, 4, 6, 8, 9.8 },
            new double[] { 0, 2, 4, 6, 8, 10 },
            new double[] { 0, 2, 4, 6, 8, 10 },
            new double[] { 0, 60, 4, 6, 8, 10 }
        };
        var standard = CurveAnalysisMath.BuildStandard(curves, targetPoints: 6, autoAlign: false);
        Assert.Equal(5, standard.SampleCount);
        Assert.Equal(6, standard.Values.Length);
        Assert.Equal(2, standard.Values[1], 9);
        Assert.Equal(10, standard.Values[5], 9);
        Assert.True(standard.Upper[1] >= standard.Values[1]);
        Assert.True(standard.Lower[1] <= standard.Values[1]);
        Assert.False(standard.Upper.All(v => v == standard.Lower[0]));
    }

    [Fact]
    public void Clustering_groups_similar_feature_vectors_and_respects_cluster_count()
    {
        var vectors = new List<double[]>
        {
            new double[] { 0, 0, 0.1 },
            new double[] { 0.1, 0, 0 },
            new double[] { 10, 10, 10.1 },
            new double[] { 10.1, 9.9, 10 }
        };
        var result = CurveAnalysisMath.Cluster(vectors, k: 2);
        Assert.Equal(2, result.ClusterCount);
        Assert.Equal(4, result.Assignments.Count);
        Assert.Equal(result.Assignments[0], result.Assignments[1]);
        Assert.Equal(result.Assignments[2], result.Assignments[3]);
        Assert.NotEqual(result.Assignments[0], result.Assignments[2]);
        Assert.Equal(2, result.Centroids.Count);
        Assert.True(result.Inertia >= 0);

        var empty = CurveAnalysisMath.Cluster([], k: 3);
        Assert.Equal(0, empty.ClusterCount);
        Assert.Empty(empty.Assignments);
    }

    // ---------- 编排引擎 ----------

    [Fact]
    public void Engine_builds_standard_curve_from_ok_samples_and_rejudges_outliers()
    {
        var inputs = new List<CurveAnalysisSampleInput>
        {
            Input(1, "P-OK1", Judgement.Ok, Baseline),
            Input(2, "P-OK2", Judgement.Ok, Baseline.Select(v => v + 0.1).ToArray()),
            Input(3, "P-OK-SPIKE", Judgement.Ok, Spike),
            Input(4, "P-NG-NORMAL", Judgement.Ng, Baseline.Select(v => v * 1.01).ToArray())
        };
        var options = new CurveAnalysisOptions
        {
            TolerancePercent = 10,
            AutoAlign = false,
            SlidingWindowSize = 5,
            SlidingWindowSigma = 2,
            DerivativeSigma = 2,
            PeakRadius = 1,
            PeakProminenceRatio = 0.05,
            ClusterCount = 2
        };

        var report = CurveAnalysisEngine.Analyze(Context(), inputs, options);

        Assert.True(report.HasData);
        Assert.Equal(4, report.Samples.Count);
        Assert.NotNull(report.Standard);
        Assert.Equal(3, report.Standard!.SampleCount);
        Assert.Equal(11, report.Standard.Values.Length);
        Assert.Equal(10, report.Standard.Values[5], 3);
        Assert.NotNull(report.Standard.Lower);
        Assert.NotNull(report.Standard.Upper);

        var spike = report.Samples.Single(s => s.CurveRecordId == 3);
        Assert.Equal(CurveAnalysisVerdict.Fail, spike.RejudgeVerdict);
        Assert.NotNull(spike.Shape);
        Assert.True(spike.Shape!.MaxDeviation > spike.Shape.Threshold);
        Assert.NotEmpty(spike.Anomalies);
        Assert.NotEmpty(spike.Segments);
        Assert.Equal(CurveAnalysisVerdict.Pass, report.Samples.Single(s => s.CurveRecordId == 1).RejudgeVerdict);
        Assert.Equal(CurveAnalysisVerdict.Pass, report.Samples.Single(s => s.CurveRecordId == 4).RejudgeVerdict);

        var baselineSample = report.Samples.Single(s => s.CurveRecordId == 1);
        Assert.Equal(10, baselineSample.Features.Max, 6);
        Assert.Equal(0, baselineSample.Features.Min, 6);
        Assert.True(baselineSample.Features.Integral > 0);
        Assert.True(baselineSample.Features.PeakCount >= 1);
        Assert.NotEmpty(baselineSample.PeaksValleys);
        Assert.True(baselineSample.Features.EnvelopeUpperMean >= baselineSample.Features.EnvelopeLowerMean);
        Assert.True(baselineSample.Features.DominantFrequencyHz is > 0);

        var batch = report.BatchRejudge;
        Assert.Equal(4, batch.Total);
        Assert.Equal(3, batch.OriginalOkCount);
        Assert.Equal(1, batch.OriginalNgCount);
        Assert.Equal(3, batch.PassCount);
        Assert.Equal(1, batch.FailCount);
        Assert.Equal(2, batch.WouldChangeCount);
        Assert.Contains(batch.Items, i => i.CurveRecordId == 4 && i.WouldChange);
        Assert.Contains(batch.Items, i => i.CurveRecordId == 3 && i.WouldChange);

        Assert.Equal(2, report.Clusters.Count);
        Assert.All(report.Samples, s => Assert.True(s.ClusterId >= 0));
        Assert.All(report.Samples, s => Assert.False(string.IsNullOrWhiteSpace(s.ClusterLabel)));
        Assert.All(report.Samples, s => Assert.True(s.ChartX.Length > 1 && s.ChartX.Length == s.ChartY.Length));
    }

    [Fact]
    public void Engine_decision_window_changes_analysis_range_and_missing_ok_samples_report_insufficient_data()
    {
        var window = new CurveAnalysisOptions
        {
            DecisionStartRatio = 0.5,
            DecisionEndRatio = 1.0,
            AutoAlign = false
        };
        var windowed = CurveAnalysisEngine.Analyze(
            Context(),
            [Input(1, "P-OK", Judgement.Ok, Baseline)],
            window);
        var sample = Assert.Single(windowed.Samples);
        Assert.Equal(5, sample.WindowStartIndex);
        Assert.Equal(10, sample.WindowEndIndex);
        Assert.Equal(10, sample.Features.Max, 6);
        Assert.NotNull(windowed.Standard);

        var noOk = CurveAnalysisEngine.Analyze(
            Context(),
            [
                Input(1, "P-NG1", Judgement.Ng, Spike),
                Input(2, "P-NG2", Judgement.Ng, Baseline)
            ],
            new CurveAnalysisOptions { AutoAlign = false });
        Assert.True(noOk.HasData);
        Assert.Null(noOk.Standard);
        Assert.Contains(noOk.Warnings, w => w.Contains("未加载到判定为 OK", StringComparison.Ordinal));
        Assert.All(noOk.Samples, s => Assert.Equal(CurveAnalysisVerdict.InsufficientData, s.RejudgeVerdict));
        Assert.Equal(2, noOk.BatchRejudge.InsufficientCount);

        var empty = CurveAnalysisEngine.Analyze(Context(), [], new CurveAnalysisOptions());
        Assert.False(empty.HasData);
        Assert.NotNull(empty.EmptyReason);
        Assert.Empty(empty.Samples);
    }

    [Fact]
    public void Engine_auto_alignment_reports_lag_for_shifted_ok_sample()
    {
        double[] shifted = [0, 0, 0, 2, 4, 6, 8, 10, 8, 6, 4];
        var report = CurveAnalysisEngine.Analyze(
            Context(),
            [
                Input(1, "P-REF", Judgement.Ok, Baseline),
                Input(2, "P-SHIFT", Judgement.Ok, shifted)
            ],
            new CurveAnalysisOptions
            {
                AutoAlign = true,
                TolerancePercent = 50,
                SlidingWindowSigma = 4
            });

        var shiftedSample = report.Samples.Single(s => s.CurveRecordId == 2);
        Assert.NotNull(shiftedSample.AlignmentLag);
        Assert.True(Math.Abs(shiftedSample.AlignmentLag!.Value) >= 1);
        Assert.NotNull(shiftedSample.AlignmentCorrelation);
        Assert.NotEqual(CurveAnalysisVerdict.InsufficientData, shiftedSample.RejudgeVerdict);
        Assert.NotNull(shiftedSample.DtwDistance);
        Assert.Contains("自动对齐", shiftedSample.RejudgeReason);
    }
}
