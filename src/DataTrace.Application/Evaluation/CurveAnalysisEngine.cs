using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Evaluation;

/// <summary>
/// 曲线分析编排引擎（纯计算）：在已加载样本上完成自动标准曲线、特征提取、
/// 形状/DTW/对齐对比、分段独立判定、异常区段标记、频谱、滑动窗口、聚类与批量重新判定。
/// </summary>
public static class CurveAnalysisEngine
{
    private sealed class WorkingSample
    {
        public required CurveAnalysisSampleInput Input { get; init; }
        public required int WindowStart { get; init; }
        public required int WindowEnd { get; init; }
        public required double[] SliceX { get; init; }
        public required double[] SliceY { get; init; }
        public required CurveFeatureSummary Features { get; init; }
        public required IReadOnlyList<CurveAnalysisPeakValley> PeaksValleys { get; init; }
        public required List<CurveAnalysisAnomalySegment> Anomalies { get; init; }
        public required IReadOnlyList<CurveFourierPeak> SpectrumPeaks { get; init; }
        public CurveShapeAssessment? Shape { get; set; }
        public double? DtwDistance { get; set; }
        public int? AlignmentLag { get; set; }
        public double? AlignmentCorrelation { get; set; }
        public CurveAnalysisVerdict Verdict { get; set; } = CurveAnalysisVerdict.InsufficientData;
        public string VerdictReason { get; set; } = "";
        public IReadOnlyList<CurveSegmentAnalysis> Segments { get; set; } = [];
    }

    public static CurveAnalysisReport Analyze(
        CurveAnalysisContext context,
        IReadOnlyList<CurveAnalysisSampleInput> inputs,
        CurveAnalysisOptions? options = null)
    {
        var normalized = (options ?? new CurveAnalysisOptions()).Normalize();
        var warnings = context.Warnings.ToList();
        var validInputs = (inputs ?? [])
            .Where(sample => sample is not null
                             && sample.X is { Length: > 1 }
                             && sample.Y is { Length: > 1 }
                             && sample.X.Length == sample.Y.Length
                             && CurveAnalysisMath.AllFinite(sample.X)
                             && CurveAnalysisMath.AllFinite(sample.Y))
            .OrderByDescending(sample => sample.Time)
            .ThenByDescending(sample => sample.CurveRecordId)
            .ToList();

        if (validInputs.Count == 0)
        {
            return BuildReport(context, normalized, [], null, [], new List<string>(warnings),
                "所选时间范围内没有可分析的曲线样本（请检查样本数、型号范围或曲线文件是否完整）。");
        }

        var working = new List<WorkingSample>(validInputs.Count);
        foreach (var input in validInputs)
        {
            working.Add(ProcessSample(input, normalized));
        }

        // 自动标准曲线：仅使用实际判定为 OK 的样本，自动对齐后取逐点中位数与包络带。
        var okWorking = working.Where(w => w.Input.ActualJudgement == Judgement.Ok).ToList();
        CurveStandardResult? standard = null;
        CurveGeneratedStandard? generated = null;
        if (okWorking.Count > 0)
        {
            var lengths = okWorking.Select(w => w.SliceY.Length).OrderBy(x => x).ToList();
            var medianLength = lengths[lengths.Count / 2];
            var targetPoints = Math.Clamp(medianLength, 2, Math.Max(2, normalized.MaxStandardPoints));
            generated = CurveAnalysisMath.BuildStandard(
                okWorking.Select(w => w.SliceY).ToList(),
                targetPoints,
                normalized.AutoAlign);
            if (generated.Values.Length > 0)
            {
                var referenceX = CurveAnalysisMath.Resample(okWorking[0].SliceX, generated.Values.Length);
                standard = new CurveStandardResult
                {
                    X = referenceX,
                    Values = generated.Values,
                    Lower = generated.Lower,
                    Upper = generated.Upper,
                    SampleCount = generated.SampleCount,
                    GeneratedAt = context.GeneratedAt,
                    Note = normalized.AutoAlign
                        ? $"由 {generated.SampleCount} 条 OK 样本自动对齐后生成：逐点中位数曲线 + 10%/90% 包络带"
                        : $"由 {generated.SampleCount} 条 OK 样本生成：逐点中位数曲线 + 10%/90% 包络带"
                };
            }
        }
        else
        {
            warnings.Add("未加载到判定为 OK 的样本，无法自动生成标准曲线；仅输出特征、异常区段与聚类。");
        }

        foreach (var sample in working)
        {
            EvaluateAgainstStandard(sample, standard, normalized);
        }

        // 历史曲线聚类：特征向量标准化后 K-Means，识别不同故障模式。
        var vectors = working.Select(BuildFeatureVector).ToList();
        var clusterResult = CurveAnalysisMath.Cluster(vectors, normalized.ClusterCount);
        var clusterSummaries = BuildClusterSummaries(working, clusterResult);
        var sampleClusterMap = new Dictionary<long, int>();
        for (var i = 0; i < working.Count && i < clusterResult.Assignments.Count; i++)
        {
            sampleClusterMap[working[i].Input.CurveRecordId] = clusterResult.Assignments[i];
        }

        var report = BuildReport(context, normalized, working, standard, clusterSummaries, warnings, null, sampleClusterMap);
        return report;
    }

    private static WorkingSample ProcessSample(CurveAnalysisSampleInput input, CurveAnalysisOptions options)
    {
        var n = input.Y.Length;
        var start = (int)Math.Floor(options.DecisionStartRatio * (n - 1));
        var end = (int)Math.Ceiling(options.DecisionEndRatio * (n - 1));
        start = Math.Clamp(start, 0, n - 1);
        end = Math.Clamp(end, start, n - 1);
        if (end - start + 1 < 2 && n >= 2)
        {
            if (end < n - 1) end++;
            else start = Math.Max(0, start - 1);
        }

        var sliceX = CurveAnalysisMath.Slice(input.X, start, end);
        var sliceY = CurveAnalysisMath.Slice(input.Y, start, end);
        var m = sliceY.Length;

        double min = sliceY[0];
        double max = sliceY[0];
        var minIndex = 0;
        var maxIndex = 0;
        double sum = 0;
        for (var i = 0; i < m; i++)
        {
            var v = sliceY[i];
            if (v < min)
            {
                min = v;
                minIndex = i;
            }

            if (v > max)
            {
                max = v;
                maxIndex = i;
            }

            sum += v;
        }

        var mean = sum / m;
        double squared = 0;
        for (var i = 0; i < m; i++)
        {
            var d = sliceY[i] - mean;
            squared += d * d;
        }

        var stdDev = Math.Sqrt(squared / m);
        var integral = CurveAnalysisMath.Integral(sliceY, sliceX);
        var slope = CurveAnalysisMath.Slope(sliceY, sliceX);
        var d1 = CurveAnalysisMath.FirstDerivative(sliceY, sliceX);
        var d2 = CurveAnalysisMath.SecondDerivative(sliceY, sliceX);
        var maxD1 = 0d;
        var maxD1Index = 0;
        var maxD2 = 0d;
        var maxD2Index = 0;
        for (var i = 0; i < m; i++)
        {
            var abs1 = Math.Abs(d1[i]);
            if (abs1 > maxD1)
            {
                maxD1 = abs1;
                maxD1Index = i;
            }

            var abs2 = Math.Abs(d2[i]);
            if (abs2 > maxD2)
            {
                maxD2 = abs2;
                maxD2Index = i;
            }
        }

        var peaksValleys = CurveAnalysisMath.FindPeaksValleys(sliceY, options.PeakRadius, options.PeakProminenceRatio)
            .Select(p => p with { Index = start + p.Index })
            .ToList();
        var envelope = CurveAnalysisMath.Envelope(sliceY, options.EnvelopeWindow);
        var envelopeUpperMean = envelope.Count > 0 ? envelope.Average(e => e.Upper) : 0;
        var envelopeLowerMean = envelope.Count > 0 ? envelope.Average(e => e.Lower) : 0;
        var envelopeMaxWidth = envelope.Count > 0 ? envelope.Max(e => e.Upper - e.Lower) : 0;

        var intervalMs = options.SampleIntervalMs
                         ?? (input.DurationMs > 0 && n > 1 ? input.DurationMs / (n - 1) : null);
        var fourier = intervalMs is > 0
            ? CurveAnalysisMath.Fourier(sliceY, intervalMs.Value / 1000d)
            : new CurveFourierResult([], [], null, 0, 0);

        var anomalies = new List<CurveAnalysisAnomalySegment>();
        AddDerivativeAnomalies(anomalies, d1, sliceX, start, options);
        AddSlidingWindowAnomalies(anomalies, sliceY, sliceX, start, options);

        var features = new CurveFeatureSummary
        {
            Min = min,
            MinIndex = start + minIndex,
            Max = max,
            MaxIndex = start + maxIndex,
            Mean = mean,
            StdDev = stdDev,
            Integral = integral,
            Slope = slope,
            MaxFirstDerivative = maxD1,
            MaxFirstDerivativeIndex = start + maxD1Index,
            MaxSecondDerivative = maxD2,
            MaxSecondDerivativeIndex = start + maxD2Index,
            InflectionCount = CurveAnalysisMath.CountInflections(d2),
            PeakCount = peaksValleys.Count(p => p.IsPeak),
            ValleyCount = peaksValleys.Count(p => !p.IsPeak),
            EnvelopeUpperMean = envelopeUpperMean,
            EnvelopeLowerMean = envelopeLowerMean,
            EnvelopeMaxWidth = envelopeMaxWidth,
            DominantFrequencyHz = fourier.DominantFrequencyHz,
            DominantAmplitude = fourier.DominantAmplitude,
            SpectralEnergy = fourier.SpectralEnergy
        };

        return new WorkingSample
        {
            Input = input,
            WindowStart = start,
            WindowEnd = end,
            SliceX = sliceX,
            SliceY = sliceY,
            Features = features,
            PeaksValleys = peaksValleys,
            Anomalies = anomalies,
            SpectrumPeaks = fourier.Peaks
        };
    }

    private static void AddDerivativeAnomalies(
        List<CurveAnalysisAnomalySegment> anomalies,
        double[] derivative,
        double[] sliceX,
        int windowStart,
        CurveAnalysisOptions options)
    {
        if (derivative.Length < 3)
        {
            return;
        }

        var mean = derivative.Average();
        double squared = 0;
        for (var i = 0; i < derivative.Length; i++)
        {
            var d = derivative[i] - mean;
            squared += d * d;
        }

        var std = Math.Sqrt(squared / derivative.Length);
        if (std < 1e-9)
        {
            return;
        }

        var threshold = Math.Abs(mean) + options.DerivativeSigma * std;
        var marked = new bool[derivative.Length];
        var scores = new double[derivative.Length];
        for (var i = 0; i < derivative.Length; i++)
        {
            var magnitude = Math.Abs(derivative[i]);
            scores[i] = magnitude / Math.Max(1e-9, std);
            marked[i] = magnitude >= threshold && magnitude > 1e-9;
        }

        foreach (var (localStart, localEnd, maxScore) in GroupMarked(marked, scores))
        {
            var maxAbs = 0d;
            for (var i = localStart; i <= localEnd; i++)
            {
                maxAbs = Math.Max(maxAbs, Math.Abs(derivative[i]));
            }

            anomalies.Add(new CurveAnalysisAnomalySegment(
                "突变",
                windowStart + localStart,
                windowStart + localEnd,
                sliceX[localStart],
                sliceX[localEnd],
                maxScore >= options.DerivativeSigma * 1.5 ? "High" : "Medium",
                maxScore,
                $"一阶导数突变：最大 |dy/dx|={maxAbs:0.###}，超过均值+{options.DerivativeSigma}σ 阈值 {threshold:0.###}"));
        }
    }

    private static void AddSlidingWindowAnomalies(
        List<CurveAnalysisAnomalySegment> anomalies,
        double[] sliceY,
        double[] sliceX,
        int windowStart,
        CurveAnalysisOptions options)
    {
        var ranges = CurveAnalysisMath.SlidingWindowAnomalies(
            sliceY,
            options.SlidingWindowSize,
            options.SlidingWindowSigma);
        foreach (var range in ranges)
        {
            var start = Math.Clamp(range.StartIndex, 0, sliceY.Length - 1);
            var end = Math.Clamp(range.EndIndex, start, sliceY.Length - 1);
            anomalies.Add(new CurveAnalysisAnomalySegment(
                "滑动窗口",
                windowStart + start,
                windowStart + end,
                sliceX[start],
                sliceX[end],
                range.Severity,
                range.MaxScore,
                $"局部异常：滑动窗口 Z 分数峰值 {range.MaxScore:0.##}（阈值 {options.SlidingWindowSigma:0.##}σ）"));
        }
    }

    private static IEnumerable<(int Start, int End, double MaxScore)> GroupMarked(bool[] marked, double[] scores)
    {
        var start = -1;
        var max = 0d;
        for (var i = 0; i <= marked.Length; i++)
        {
            var active = i < marked.Length && marked[i];
            if (active && start < 0)
            {
                start = i;
                max = scores[i];
            }
            else if (active)
            {
                max = Math.Max(max, scores[i]);
            }
            else if (start >= 0)
            {
                yield return (start, i - 1, max);
                start = -1;
                max = 0;
            }
        }
    }

    private static void EvaluateAgainstStandard(
        WorkingSample sample,
        CurveStandardResult? standard,
        CurveAnalysisOptions options)
    {
        if (standard is null || standard.Values.Length < 2)
        {
            sample.Verdict = CurveAnalysisVerdict.InsufficientData;
            sample.VerdictReason = "缺少可用 OK 样本，无法生成标准曲线";
            sample.Segments = BuildSegments(sample, null, null, options);
            return;
        }

        var stdLength = standard.Values.Length;
        var actual = CurveAnalysisMath.Resample(sample.SliceY, stdLength);

        // 自动对齐：先找目标相对标准的平移量，勾选自动对齐时把目标移回参考位置再比较。
        var alignment = CurveAnalysisMath.Align(
            actual,
            standard.Values,
            Math.Max(1, stdLength / 6));
        sample.AlignmentLag = alignment.Lag;
        sample.AlignmentCorrelation = alignment.Correlation;
        var aligned = options.AutoAlign && alignment.Lag != 0
            ? CurveAnalysisMath.ShiftToReference(actual, alignment.Lag)
            : actual;

        var comparison = CurveAnalysisMath.Compare(standard.Values, aligned);
        var (threshold, refRange) = ComputeThreshold(standard.Values, options);
        var verdict = Classify(comparison, threshold);
        var maxDeviationOriginalIndex = MapResampledIndex(
            comparison.MaxDeviationIndex,
            stdLength,
            sample.SliceY.Length,
            sample.WindowStart);
        var message = verdict switch
        {
            CurveAnalysisVerdict.Pass => $"与标准曲线一致：RMS {comparison.Rms:0.###} ≤ 阈值 {threshold:0.###}，最大偏差 {comparison.MaxDeviation:0.###}",
            CurveAnalysisVerdict.Warning => $"轻度偏离：RMS {comparison.Rms:0.###}，最大偏差 {comparison.MaxDeviation:0.###}（阈值 {threshold:0.###}），相关系数 {comparison.Correlation:0.###}",
            _ => $"显著偏离：RMS {comparison.Rms:0.###}，最大偏差 {comparison.MaxDeviation:0.###}（阈值 {threshold:0.###}），相关系数 {comparison.Correlation:0.###}"
        };
        sample.Shape = new CurveShapeAssessment(
            comparison.Rms,
            comparison.MeanAbsoluteError,
            comparison.MaxDeviation,
            maxDeviationOriginalIndex,
            comparison.NormalizedRms,
            comparison.Correlation,
            threshold,
            verdict,
            message);
        sample.Verdict = verdict;
        sample.VerdictReason = message;

        // DTW：不同节拍相似度，允许一定局部时间伸缩。
        var dtwPoints = Math.Clamp(
            Math.Min(options.MaxDtwPoints, Math.Min(stdLength, sample.SliceY.Length)),
            8,
            512);
        var stdDtw = CurveAnalysisMath.Resample(standard.Values, dtwPoints);
        var actualDtw = CurveAnalysisMath.Resample(aligned, dtwPoints);
        var dtw = CurveAnalysisMath.Dtw(stdDtw, actualDtw, Math.Max(4, dtwPoints / 3));
        sample.DtwDistance = double.IsFinite(dtw.NormalizedDistance) ? Math.Round(dtw.NormalizedDistance, 4) : null;

        AddShapeDeviationAnomalies(sample, standard.Values, aligned, threshold);
        sample.Segments = BuildSegments(sample, standard, aligned, options, refRange);

        // 重新判定原因中带上自动对齐信息，便于定位起始位置偏差。
        if (alignment.Lag != 0)
        {
            sample.VerdictReason += options.AutoAlign
                ? $"；已自动对齐 {alignment.Lag} 个采样点"
                : $"；检测到起始偏移 {alignment.Lag} 个采样点（未启用自动对齐）";
        }
    }

    private static void AddShapeDeviationAnomalies(
        WorkingSample sample,
        double[] standardValues,
        double[] alignedActual,
        double threshold)
    {
        var stdLength = standardValues.Length;
        var sliceLength = sample.SliceY.Length;
        var start = -1;
        var maxDiff = 0d;
        for (var i = 0; i <= stdLength; i++)
        {
            var diff = i < stdLength ? Math.Abs(alignedActual[i] - standardValues[i]) : 0;
            var outside = i < stdLength && diff > threshold;
            if (outside && start < 0)
            {
                start = i;
                maxDiff = diff;
            }
            else if (outside)
            {
                if (diff > maxDiff)
                {
                    maxDiff = diff;
                }
            }
            else if (start >= 0)
            {
                var localStart = MapStdToLocal(start, stdLength, sliceLength);
                var localEnd = MapStdToLocal(i - 1, stdLength, sliceLength);
                localEnd = Math.Max(localStart, localEnd);
                sample.Anomalies.Add(new CurveAnalysisAnomalySegment(
                    "形状偏差",
                    sample.WindowStart + localStart,
                    sample.WindowStart + localEnd,
                    sample.SliceX[localStart],
                    sample.SliceX[localEnd],
                    maxDiff > threshold * 2 ? "High" : "Medium",
                    threshold > 1e-9 ? Math.Round(maxDiff / threshold, 2) : 0,
                    $"与标准曲线偏差超过阈值 {threshold:0.###}（最大偏差 {maxDiff:0.###}）"));
                start = -1;
                maxDiff = 0;
            }
        }
    }

    private static IReadOnlyList<CurveSegmentAnalysis> BuildSegments(
        WorkingSample sample,
        CurveStandardResult? standard,
        double[]? alignedActual,
        CurveAnalysisOptions options,
        double referenceRange = 0)
    {
        var sliceLength = sample.SliceY.Length;
        var localSegments = BuildLocalSegments(sample);
        var result = new List<CurveSegmentAnalysis>(localSegments.Count);
        foreach (var (label, localStart, localEnd) in localSegments)
        {
            var segmentY = CurveAnalysisMath.Slice(sample.SliceY, localStart, localEnd);
            var segmentX = CurveAnalysisMath.Slice(sample.SliceX, localStart, localEnd);
            var peak = 0d;
            double sum = 0;
            for (var i = 0; i < segmentY.Length; i++)
            {
                if (i == 0 || segmentY[i] > peak) peak = segmentY[i];
                sum += segmentY[i];
            }

            CurveAnalysisVerdict verdict;
            string reason;
            if (standard is { Values.Length: >= 2 })
            {
                var stdLength = standard.Values.Length;
                var stdStart = MapLocalToStd(localStart, sliceLength, stdLength);
                var stdEnd = MapLocalToStd(localEnd, sliceLength, stdLength);
                if (stdEnd < stdStart)
                {
                    (stdStart, stdEnd) = (stdEnd, stdStart);
                }

                var stdSegment = CurveAnalysisMath.Slice(standard.Values, stdStart, stdEnd);
                if (stdSegment.Length < 2)
                {
                    stdSegment = [standard.Values[stdStart], standard.Values[Math.Min(stdLength - 1, stdStart + 1)]];
                }

                var actualSegment = CurveAnalysisMath.Resample(segmentY, stdSegment.Length);
                var comparison = CurveAnalysisMath.Compare(stdSegment, actualSegment);
                var range = stdSegment.Max() - stdSegment.Min();
                var threshold = Math.Max(options.AbsoluteTolerance, range * options.TolerancePercent / 100d);
                if (threshold <= 1e-9)
                {
                    threshold = Math.Max(options.AbsoluteTolerance, referenceRange * options.TolerancePercent / 100d);
                }

                if (threshold <= 1e-9)
                {
                    threshold = 1e-9;
                }

                verdict = Classify(comparison, threshold);
                reason = verdict switch
                {
                    CurveAnalysisVerdict.Pass => $"段内 RMS {comparison.Rms:0.###} ≤ 阈值 {threshold:0.###}",
                    CurveAnalysisVerdict.Warning => $"段内轻度偏离：RMS {comparison.Rms:0.###}，最大偏差 {comparison.MaxDeviation:0.###}（阈值 {threshold:0.###}）",
                    _ => $"段内显著偏离：RMS {comparison.Rms:0.###}，最大偏差 {comparison.MaxDeviation:0.###}（阈值 {threshold:0.###}）"
                };
            }
            else
            {
                verdict = CurveAnalysisVerdict.InsufficientData;
                reason = "缺少 OK 标准曲线，无法独立判定该工艺阶段";
            }

            result.Add(new CurveSegmentAnalysis(
                label,
                sample.WindowStart + localStart,
                sample.WindowStart + localEnd,
                sample.SliceX[localStart],
                sample.SliceX[localEnd],
                sum / Math.Max(1, segmentY.Length),
                peak,
                CurveAnalysisMath.Integral(segmentY, segmentX),
                CurveAnalysisMath.Slope(segmentY, segmentX),
                verdict,
                reason));
        }

        return result;
    }

    private static List<(string Label, int Start, int End)> BuildLocalSegments(WorkingSample sample)
    {
        var n = sample.SliceY.Length;
        if (n < 2)
        {
            return [("全段", 0, Math.Max(0, n - 1))];
        }

        var process = CurveDataQualityAnalyzer.SegmentXy(
            sample.SliceX.Select(v => (float)v).ToArray(),
            sample.SliceY.Select(v => (float)v).ToArray());
        if (process.Count > 0)
        {
            return process
                .Select(segment => (segment.Label, segment.StartIndex, segment.EndIndex))
                .ToList();
        }

        if (n < 6)
        {
            return [("全段", 0, n - 1)];
        }

        var firstEnd = (n - 1) / 3;
        var secondStart = firstEnd + 1;
        var secondEnd = secondStart + (n - 1) / 3;
        if (secondEnd >= n - 1)
        {
            secondEnd = n - 2;
        }

        return
        [
            ("起始段", 0, firstEnd),
            ("中间段", secondStart, Math.Max(secondStart, secondEnd)),
            ("末段", Math.Min(n - 1, secondEnd + 1), n - 1)
        ];
    }

    private static (double Threshold, double Range) ComputeThreshold(
        double[] reference,
        CurveAnalysisOptions options)
    {
        var min = reference.Min();
        var max = reference.Max();
        var range = Math.Max(0, max - min);
        var threshold = Math.Max(options.AbsoluteTolerance, range * options.TolerancePercent / 100d);
        if (threshold <= 1e-9)
        {
            threshold = Math.Max(1e-9, Math.Max(options.AbsoluteTolerance, Math.Abs(max) * 0.01));
        }

        return (threshold, range);
    }

    private static CurveAnalysisVerdict Classify(CurveMathComparison comparison, double threshold)
    {
        if (comparison.Correlation < 0.2 && comparison.NormalizedRms > 0.08)
        {
            return CurveAnalysisVerdict.Fail;
        }

        if (comparison.Rms <= threshold && comparison.MaxDeviation <= threshold * 1.5)
        {
            return CurveAnalysisVerdict.Pass;
        }

        if (comparison.Rms <= threshold * 1.5 && comparison.MaxDeviation <= threshold * 2.5)
        {
            return CurveAnalysisVerdict.Warning;
        }

        return CurveAnalysisVerdict.Fail;
    }

    private static double[] BuildFeatureVector(WorkingSample sample)
    {
        var f = sample.Features;
        return
        [
            f.Max,
            f.Min,
            f.Integral,
            f.Slope,
            f.StdDev,
            f.MaxFirstDerivative,
            f.MaxSecondDerivative,
            f.DominantAmplitude
        ];
    }

    private static IReadOnlyList<CurveClusterSummary> BuildClusterSummaries(
        IReadOnlyList<WorkingSample> working,
        CurveClusterResult clusterResult)
    {
        var summaries = new List<CurveClusterSummary>();
        for (var cluster = 0; cluster < clusterResult.ClusterCount; cluster++)
        {
            var members = Enumerable.Range(0, working.Count)
                .Where(i => i < clusterResult.Assignments.Count && clusterResult.Assignments[i] == cluster)
                .Select(i => working[i])
                .ToList();
            if (members.Count == 0)
            {
                continue;
            }

            var ngCount = members.Count(m => m.Input.ActualJudgement == Judgement.Ng);
            var meanPeak = members.Average(m => m.Features.Max);
            var meanIntegral = members.Average(m => m.Features.Integral);
            var dtws = members.Where(m => m.DtwDistance is not null).Select(m => m.DtwDistance!.Value).ToList();
            double? meanDtw = dtws.Count > 0 ? Math.Round(dtws.Average(), 4) : null;
            summaries.Add(new CurveClusterSummary(
                cluster,
                $"模式 {cluster + 1}",
                members.Count,
                ngCount,
                Math.Round(meanPeak, 4),
                Math.Round(meanIntegral, 4),
                meanDtw,
                $"{members.Count} 条样本（NG {ngCount}），峰值均值 {meanPeak:0.###}，积分均值 {meanIntegral:0.###}"
                + (meanDtw is { } d ? $"，DTW 均值 {d:0.####}" : "")));
        }

        return summaries;
    }

    private static CurveAnalysisReport BuildReport(
        CurveAnalysisContext context,
        CurveAnalysisOptions options,
        IReadOnlyList<WorkingSample> working,
        CurveStandardResult? standard,
        IReadOnlyList<CurveClusterSummary> clusters,
        List<string> warnings,
        string? emptyReason,
        IReadOnlyDictionary<long, int>? clusterAssignments = null)
    {
        var samples = new List<CurveAnalysisSample>(working.Count);
        foreach (var w in working)
        {
            var downsampled = CurveDownsampler.Downsample(w.Input.Y, options.MaxChartPoints);
            var chartX = new double[downsampled.Count];
            var chartY = new double[downsampled.Count];
            for (var i = 0; i < downsampled.Count; i++)
            {
                var index = Math.Clamp(downsampled[i].Index, 0, w.Input.X.Length - 1);
                // 保留原始 X 语义（XY 曲线按位移，时间序列按采样序号）。
                chartX[i] = w.Input.X[index];
                chartY[i] = downsampled[i].Value;
            }

            var clusterId = clusterAssignments is not null && clusterAssignments.TryGetValue(w.Input.CurveRecordId, out var id)
                ? id
                : -1;
            samples.Add(new CurveAnalysisSample
            {
                CurveRecordId = w.Input.CurveRecordId,
                Time = w.Input.Time,
                PalletCode = w.Input.PalletCode,
                RecipeCode = w.Input.RecipeCode,
                ActualJudgement = w.Input.ActualJudgement,
                DurationMs = w.Input.DurationMs,
                PointCount = w.Input.Y.Length,
                WindowStartIndex = w.WindowStart,
                WindowEndIndex = w.WindowEnd,
                ChartX = chartX,
                ChartY = chartY,
                Features = w.Features,
                Shape = w.Shape,
                RejudgeVerdict = w.Verdict,
                RejudgeReason = w.VerdictReason,
                DtwDistance = w.DtwDistance,
                AlignmentLag = w.AlignmentLag,
                AlignmentCorrelation = w.AlignmentCorrelation,
                ClusterId = clusterId,
                ClusterLabel = clusterId >= 0 ? $"模式 {clusterId + 1}" : "",
                PeaksValleys = w.PeaksValleys,
                Anomalies = w.Anomalies
                    .OrderBy(a => a.StartIndex)
                    .ThenBy(a => a.Kind, StringComparer.Ordinal)
                    .ToList(),
                Segments = w.Segments,
                SpectrumPeaks = w.SpectrumPeaks
            });
        }

        var batch = BuildBatchRejudge(samples, options, context.GeneratedAt);
        return new CurveAnalysisReport
        {
            CurveDefinitionId = context.CurveDefinitionId,
            CurveCode = context.CurveCode,
            CurveName = context.CurveName,
            StationCode = context.StationCode,
            StationName = context.StationName,
            SeriesName = context.SeriesName,
            SeriesRole = context.SeriesRole,
            Unit = context.Unit,
            From = context.From,
            To = context.To,
            RecipeCode = context.RecipeCode,
            GeneratedAt = context.GeneratedAt,
            Options = options,
            Samples = samples,
            Standard = standard,
            Clusters = clusters,
            BatchRejudge = batch,
            Warnings = warnings,
            EmptyReason = emptyReason
        };
    }

    private static CurveBatchRejudgeResult BuildBatchRejudge(
        IReadOnlyList<CurveAnalysisSample> samples,
        CurveAnalysisOptions options,
        DateTime executedAt)
    {
        var items = samples.Select(sample =>
        {
            var originalNg = sample.ActualJudgement == Judgement.Ng;
            var originalOk = sample.ActualJudgement == Judgement.Ok;
            var wouldChange = (originalNg && sample.RejudgeVerdict == CurveAnalysisVerdict.Pass)
                              || (originalOk && sample.RejudgeVerdict == CurveAnalysisVerdict.Fail);
            return new CurveRejudgeItem(
                sample.CurveRecordId,
                string.IsNullOrWhiteSpace(sample.PalletCode) ? $"#{sample.CurveRecordId}" : sample.PalletCode,
                sample.Time,
                sample.ActualJudgement,
                sample.RejudgeVerdict,
                sample.Shape?.MaxDeviation,
                sample.DtwDistance,
                wouldChange,
                sample.RejudgeReason);
        }).ToList();

        return new CurveBatchRejudgeResult
        {
            ExecutedAt = executedAt,
            TolerancePercent = options.TolerancePercent,
            Total = items.Count,
            PassCount = items.Count(i => i.NewVerdict == CurveAnalysisVerdict.Pass),
            WarningCount = items.Count(i => i.NewVerdict == CurveAnalysisVerdict.Warning),
            FailCount = items.Count(i => i.NewVerdict == CurveAnalysisVerdict.Fail),
            InsufficientCount = items.Count(i => i.NewVerdict == CurveAnalysisVerdict.InsufficientData),
            OriginalOkCount = items.Count(i => i.OriginalJudgement == Judgement.Ok),
            OriginalNgCount = items.Count(i => i.OriginalJudgement == Judgement.Ng),
            WouldChangeCount = items.Count(i => i.WouldChange),
            Items = items
        };
    }

    private static int MapResampledIndex(int resampledIndex, int resampledLength, int localLength, int windowStart)
    {
        var local = MapStdToLocal(resampledIndex, resampledLength, localLength);
        return windowStart + local;
    }

    private static int MapStdToLocal(int stdIndex, int stdLength, int localLength)
    {
        if (localLength <= 1 || stdLength <= 1)
        {
            return 0;
        }

        var ratio = (double)Math.Clamp(stdIndex, 0, stdLength - 1) / (stdLength - 1);
        return Math.Clamp((int)Math.Round(ratio * (localLength - 1)), 0, localLength - 1);
    }

    private static int MapLocalToStd(int localIndex, int localLength, int stdLength)
    {
        if (localLength <= 1 || stdLength <= 1)
        {
            return 0;
        }

        var ratio = (double)Math.Clamp(localIndex, 0, localLength - 1) / (localLength - 1);
        return Math.Clamp((int)Math.Round(ratio * (stdLength - 1)), 0, stdLength - 1);
    }
}
