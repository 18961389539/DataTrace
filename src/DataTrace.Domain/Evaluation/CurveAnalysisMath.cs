namespace DataTrace.Domain.Evaluation;

/// <summary>曲线局部峰谷：索引为原始采样序号，Prominence 为相对邻近更高/更低点的突出度。</summary>
public sealed record CurveAnalysisPeakValley(int Index, double Value, bool IsPeak, double Prominence);

/// <summary>包络线上/下界采样点。</summary>
public sealed record CurveAnalysisEnvelopePoint(int Index, double Upper, double Lower);

/// <summary>两条曲线的自动对齐结果：Lag 为正表示目标曲线整体右移，需左移对齐到参考曲线。</summary>
public sealed record CurveAlignmentResult(int Lag, double Correlation, double NormalizedError, double Score);

/// <summary>标准曲线对比指标；阈值判断由上层按容差与绝对容差计算。</summary>
public sealed record CurveMathComparison(
    double Rms,
    double MeanAbsoluteError,
    double MaxDeviation,
    int MaxDeviationIndex,
    double NormalizedRms,
    double Correlation);

/// <summary>DTW（动态时间规整）匹配结果；NormalizedDistance ≈ 0 表示形状高度一致。</summary>
public sealed record CurveDtwResult(double Distance, double NormalizedDistance, int PathLength);

/// <summary>频谱中的一根频率分量。</summary>
public sealed record CurveFourierPeak(double FrequencyHz, double Amplitude);

/// <summary>傅里叶分析结果。</summary>
public sealed record CurveFourierResult(
    IReadOnlyList<CurveFourierPeak> Spectrum,
    IReadOnlyList<CurveFourierPeak> Peaks,
    double? DominantFrequencyHz,
    double DominantAmplitude,
    double SpectralEnergy);

/// <summary>滑动窗口检测出的连续异常区段。</summary>
public sealed record CurveWindowAnomaly(int StartIndex, int EndIndex, double MaxScore, string Severity);

/// <summary>历史曲线聚类结果；Centroids 位于标准化后的特征空间。</summary>
public sealed record CurveClusterResult(
    int ClusterCount,
    IReadOnlyList<int> Assignments,
    IReadOnlyList<double[]> Centroids,
    double Inertia);

/// <summary>由多条 OK 样本自动生成的标准曲线：Values 为中位数，Lower/Upper 为包络带。</summary>
public sealed record CurveGeneratedStandard(
    double[] Values,
    double[] Lower,
    double[] Upper,
    int SampleCount);

/// <summary>
/// 曲线分析纯算法库（无 IO、无状态）：
/// 极值/积分/斜率、一阶与二阶导数、峰谷检测、包络线、标准曲线对比、DTW、
/// 自动对齐、傅里叶分析、滑动窗口异常、历史曲线聚类与标准曲线自动生成。
/// </summary>
public static class CurveAnalysisMath
{
    private const double Epsilon = 1e-12;

    public static double[] Slice(double[] values, int start, int end)
    {
        if (values is null || values.Length == 0)
        {
            return [];
        }

        var from = Math.Clamp(Math.Min(start, end), 0, values.Length - 1);
        var to = Math.Clamp(Math.Max(start, end), 0, values.Length - 1);
        var result = new double[to - from + 1];
        Array.Copy(values, from, result, 0, result.Length);
        return result;
    }

    public static double[] Range(int count)
    {
        if (count <= 0)
        {
            return [];
        }

        var result = new double[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = i;
        }

        return result;
    }

    public static bool AllFinite(IReadOnlyList<double> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (!double.IsFinite(values[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>梯形积分；提供 xValues 时按 ΔX 计算（XY 工艺曲线得到压装能量/做功），否则按采样序号。</summary>
    public static double Integral(IReadOnlyList<double>? values, IReadOnlyList<double>? xValues = null)
    {
        if (values is null || values.Count < 2)
        {
            return 0;
        }

        var useX = xValues is not null && xValues.Count == values.Count;
        double sum = 0;
        for (var i = 0; i + 1 < values.Count; i++)
        {
            var dx = useX ? xValues![i + 1] - xValues[i] : 1d;
            if (!double.IsFinite(dx) || !double.IsFinite(values[i]) || !double.IsFinite(values[i + 1]))
            {
                continue;
            }

            sum += (values[i] + values[i + 1]) / 2d * dx;
        }

        return sum;
    }

    /// <summary>最小二乘斜率；提供 xValues 时按 X 回归，否则按采样序号。</summary>
    public static double Slope(IReadOnlyList<double>? values, IReadOnlyList<double>? xValues = null)
    {
        if (values is null || values.Count < 2)
        {
            return 0;
        }

        var useX = xValues is not null && xValues.Count == values.Count;
        double sumX = 0;
        double sumY = 0;
        double sumXX = 0;
        double sumXY = 0;
        var n = 0;
        for (var i = 0; i < values.Count; i++)
        {
            var x = useX ? xValues![i] : i;
            var y = values[i];
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                continue;
            }

            sumX += x;
            sumY += y;
            sumXX += x * x;
            sumXY += x * y;
            n++;
        }

        if (n < 2)
        {
            return 0;
        }

        var denominator = n * sumXX - sumX * sumX;
        if (Math.Abs(denominator) < Epsilon)
        {
            return 0;
        }

        return (n * sumXY - sumX * sumY) / denominator;
    }

    /// <summary>一阶导数（中心差分；端点单侧差分）。X 非等距时按实际 ΔX。</summary>
    public static double[] FirstDerivative(IReadOnlyList<double> values, IReadOnlyList<double>? xValues = null)
    {
        var n = values.Count;
        var result = new double[n];
        if (n < 2)
        {
            return result;
        }

        var useX = xValues is not null && xValues.Count == n;
        for (var i = 0; i < n; i++)
        {
            var left = Math.Max(0, i - 1);
            var right = Math.Min(n - 1, i + 1);
            var dx = useX ? xValues![right] - xValues[left] : right - left;
            if (Math.Abs(dx) < Epsilon)
            {
                dx = right - left;
            }

            if (Math.Abs(dx) < Epsilon)
            {
                result[i] = 0;
                continue;
            }

            result[i] = (values[right] - values[left]) / dx;
        }

        return result;
    }

    /// <summary>二阶导数（中心差分），用于拐点检测；端点置 0 避免边界假拐点。</summary>
    public static double[] SecondDerivative(IReadOnlyList<double> values, IReadOnlyList<double>? xValues = null)
    {
        var n = values.Count;
        var result = new double[n];
        if (n < 3)
        {
            return result;
        }

        var useX = xValues is not null && xValues.Count == n;
        for (var i = 1; i < n - 1; i++)
        {
            var h = useX ? (xValues![i + 1] - xValues[i - 1]) / 2d : 1d;
            if (Math.Abs(h) < Epsilon)
            {
                h = 1d;
            }

            result[i] = (values[i + 1] - 2d * values[i] + values[i - 1]) / (h * h);
        }

        return result;
    }

    /// <summary>统计二阶导数符号变化次数作为拐点近似数量。</summary>
    public static int CountInflections(IReadOnlyList<double> secondDerivative)
    {
        var sign = 0;
        var count = 0;
        for (var i = 0; i < secondDerivative.Count; i++)
        {
            var value = secondDerivative[i];
            if (!double.IsFinite(value) || Math.Abs(value) < 1e-9)
            {
                continue;
            }

            var current = value > 0 ? 1 : -1;
            if (sign != 0 && current != sign)
            {
                count++;
            }

            sign = current;
        }

        return count;
    }

    /// <summary>局部峰谷检测（含突出度过滤）。窗口半径和最小突出度比例控制灵敏度。</summary>
    public static IReadOnlyList<CurveAnalysisPeakValley> FindPeaksValleys(
        IReadOnlyList<double> values,
        int radius = 2,
        double minProminenceRatio = 0.02)
    {
        var n = values.Count;
        if (n < 3)
        {
            return [];
        }

        radius = Math.Max(1, radius);
        double min = double.MaxValue;
        double max = double.MinValue;
        for (var i = 0; i < n; i++)
        {
            if (!double.IsFinite(values[i]))
            {
                continue;
            }

            if (values[i] < min) min = values[i];
            if (values[i] > max) max = values[i];
        }

        if (min > max)
        {
            return [];
        }

        var range = Math.Max(0, max - min);
        var minProminence = Math.Max(0, minProminenceRatio) * Math.Max(range, 1e-9);
        var result = new List<CurveAnalysisPeakValley>();
        for (var i = 1; i < n - 1; i++)
        {
            var value = values[i];
            if (!double.IsFinite(value))
            {
                continue;
            }

            var left = Math.Max(0, i - radius);
            var right = Math.Min(n - 1, i + radius);
            var isPeak = true;
            var isValley = true;
            for (var j = left; j <= right; j++)
            {
                if (j == i || !double.IsFinite(values[j]))
                {
                    continue;
                }

                if (values[j] >= value) isPeak = false;
                if (values[j] <= value) isValley = false;
            }

            if (!isPeak && !isValley)
            {
                continue;
            }

            double prominence;
            if (isPeak)
            {
                var leftMin = value;
                for (var j = i - 1; j >= 0; j--)
                {
                    leftMin = Math.Min(leftMin, values[j]);
                    if (values[j] > value)
                    {
                        break;
                    }
                }

                var rightMin = value;
                for (var j = i + 1; j < n; j++)
                {
                    rightMin = Math.Min(rightMin, values[j]);
                    if (values[j] > value)
                    {
                        break;
                    }
                }

                prominence = value - Math.Max(leftMin, rightMin);
            }
            else
            {
                var leftMax = value;
                for (var j = i - 1; j >= 0; j--)
                {
                    leftMax = Math.Max(leftMax, values[j]);
                    if (values[j] < value)
                    {
                        break;
                    }
                }

                var rightMax = value;
                for (var j = i + 1; j < n; j++)
                {
                    rightMax = Math.Max(rightMax, values[j]);
                    if (values[j] < value)
                    {
                        break;
                    }
                }

                prominence = Math.Min(leftMax, rightMax) - value;
            }

            if (prominence >= minProminence)
            {
                result.Add(new CurveAnalysisPeakValley(i, value, isPeak, Math.Max(0, prominence)));
            }
        }

        return result;
    }

    /// <summary>滑动包络线：以当前点为中心、窗口宽度内取滚动最大值（上包络）与最小值（下包络）。</summary>
    public static IReadOnlyList<CurveAnalysisEnvelopePoint> Envelope(IReadOnlyList<double> values, int windowSize)
    {
        var n = values.Count;
        if (n == 0)
        {
            return [];
        }

        var width = Math.Max(1, windowSize);
        var half = width / 2;
        var result = new List<CurveAnalysisEnvelopePoint>(n);
        for (var i = 0; i < n; i++)
        {
            var left = Math.Max(0, i - half);
            var right = Math.Min(n - 1, i + half);
            var upper = double.MinValue;
            var lower = double.MaxValue;
            for (var j = left; j <= right; j++)
            {
                if (!double.IsFinite(values[j]))
                {
                    continue;
                }

                if (values[j] > upper) upper = values[j];
                if (values[j] < lower) lower = values[j];
            }

            if (upper < lower)
            {
                upper = values[i];
                lower = values[i];
            }

            result.Add(new CurveAnalysisEnvelopePoint(i, upper, lower));
        }

        return result;
    }

    public static double[] Resample(IReadOnlyList<double> values, int targetPoints)
    {
        if (values is null || values.Count == 0 || targetPoints <= 0)
        {
            return [];
        }

        var n = values.Count;
        if (n == targetPoints)
        {
            return values.ToArray();
        }

        var result = new double[targetPoints];
        if (targetPoints == 1)
        {
            result[0] = values[0];
            return result;
        }

        for (var i = 0; i < targetPoints; i++)
        {
            var position = (double)i * (n - 1) / (targetPoints - 1);
            var left = (int)Math.Floor(position);
            var right = Math.Min(n - 1, left + 1);
            var fraction = position - left;
            result[i] = values[left] + (values[right] - values[left]) * fraction;
        }

        return result;
    }

    /// <summary>按 Lag 平移曲线：aligned[i] = values[i + lag]，越界处用端点延拓。</summary>
    public static double[] ShiftToReference(IReadOnlyList<double> values, int lag)
    {
        var n = values.Count;
        var result = new double[n];
        if (n == 0)
        {
            return result;
        }

        for (var i = 0; i < n; i++)
        {
            var j = Math.Clamp(i + lag, 0, n - 1);
            result[i] = values[j];
        }

        return result;
    }

    /// <summary>
    /// 自动对齐：在 [-maxLag, maxLag] 内搜索使目标曲线与参考曲线最相似的平移量。
    /// 优先标准化互相关系数，平坦曲线退化为归一化误差最小。
    /// </summary>
    public static CurveAlignmentResult Align(
        IReadOnlyList<double> target,
        IReadOnlyList<double> reference,
        int maxLag)
    {
        var targetCount = target?.Count ?? 0;
        var refCount = reference?.Count ?? 0;
        if (target is null || reference is null || targetCount == 0 || refCount == 0)
        {
            return new CurveAlignmentResult(0, 0, 0, double.NegativeInfinity);
        }

        maxLag = Math.Max(0, Math.Min(maxLag, Math.Max(targetCount, refCount)));
        var best = new CurveAlignmentResult(0, double.NaN, double.PositiveInfinity, double.NegativeInfinity);
        for (var lag = -maxLag; lag <= maxLag; lag++)
        {
            // reference[i] 与 target[i + lag] 对齐
            var start = Math.Max(0, -lag);
            var endExclusive = Math.Min(refCount, targetCount - lag);
            var count = endExclusive - start;
            if (count < 2)
            {
                continue;
            }

            double sumRef = 0;
            double sumTarget = 0;
            double minRef = double.MaxValue;
            double maxRef = double.MinValue;
            for (var i = start; i < endExclusive; i++)
            {
                var r = reference[i];
                var t = target[i + lag];
                sumRef += r;
                sumTarget += t;
                if (r < minRef) minRef = r;
                if (r > maxRef) maxRef = r;
            }

            var meanRef = sumRef / count;
            var meanTarget = sumTarget / count;
            double cov = 0;
            double varRef = 0;
            double varTarget = 0;
            double squaredError = 0;
            for (var i = start; i < endExclusive; i++)
            {
                var r = reference[i] - meanRef;
                var t = target[i + lag] - meanTarget;
                cov += r * t;
                varRef += r * r;
                varTarget += t * t;
                var diff = target[i + lag] - reference[i];
                squaredError += diff * diff;
            }

            var denom = Math.Sqrt(varRef * varTarget);
            var correlation = denom > Epsilon ? cov / denom : (varRef < Epsilon && varTarget < Epsilon ? 1d : 0d);
            var range = Math.Max(Epsilon, maxRef - minRef);
            var normalizedError = Math.Sqrt(squaredError / count) / range;
            var score = correlation - normalizedError * 0.01;
            if (score > best.Score + 1e-12
                || (Math.Abs(score - best.Score) <= 1e-12 && Math.Abs(lag) < Math.Abs(best.Lag)))
            {
                best = new CurveAlignmentResult(lag, correlation, normalizedError, score);
            }
        }

        return double.IsFinite(best.Score) ? best : new CurveAlignmentResult(0, 0, 0, 0);
    }

    /// <summary>标准曲线对比：长度不一致时把实际曲线重采样到参考长度。</summary>
    public static CurveMathComparison Compare(IReadOnlyList<double> reference, IReadOnlyList<double> actual)
    {
        var n = reference?.Count ?? 0;
        if (reference is null || n == 0 || actual is null || actual.Count == 0)
        {
            return new CurveMathComparison(0, 0, 0, 0, 0, 1);
        }

        var referenceValues = reference;
        var candidate = actual.Count == n ? actual : Resample(actual, n);
        double sumRef = 0;
        double sumActual = 0;
        var minRef = double.MaxValue;
        var maxRef = double.MinValue;
        for (var i = 0; i < n; i++)
        {
            sumRef += referenceValues[i];
            sumActual += candidate[i];
            if (referenceValues[i] < minRef) minRef = referenceValues[i];
            if (referenceValues[i] > maxRef) maxRef = referenceValues[i];
        }

        var meanRef = sumRef / n;
        var meanActual = sumActual / n;
        double sumSquared = 0;
        double sumAbs = 0;
        double maxDeviation = 0;
        var maxIndex = 0;
        double cov = 0;
        double varRef = 0;
        double varActual = 0;
        for (var i = 0; i < n; i++)
        {
            var diff = candidate[i] - referenceValues[i];
            sumSquared += diff * diff;
            sumAbs += Math.Abs(diff);
            if (Math.Abs(diff) > maxDeviation)
            {
                maxDeviation = Math.Abs(diff);
                maxIndex = i;
            }

            var r = referenceValues[i] - meanRef;
            var a = candidate[i] - meanActual;
            cov += r * a;
            varRef += r * r;
            varActual += a * a;
        }

        var denom = Math.Sqrt(varRef * varActual);
        var correlation = denom > Epsilon ? cov / denom : (varRef < Epsilon && varActual < Epsilon ? 1d : 0d);
        var rms = Math.Sqrt(sumSquared / n);
        var range = Math.Max(Epsilon, maxRef - minRef);
        return new CurveMathComparison(
            rms,
            sumAbs / n,
            maxDeviation,
            maxIndex,
            rms / range,
            correlation);
    }

    /// <summary>动态时间规整：返回累计距离、按路径长度与跨度归一化的距离以及路径长度。</summary>
    public static CurveDtwResult Dtw(IReadOnlyList<double> reference, IReadOnlyList<double> actual, int band = 0)
    {
        var n = reference?.Count ?? 0;
        var m = actual?.Count ?? 0;
        if (n == 0 && m == 0)
        {
            return new CurveDtwResult(0, 0, 0);
        }

        if (n == 0 || m == 0)
        {
            return new CurveDtwResult(double.PositiveInfinity, double.PositiveInfinity, 0);
        }

        var width = band > 0 ? Math.Max(band, Math.Abs(n - m)) : Math.Max(n, m);
        var dp = new double[n + 1, m + 1];
        for (var i = 0; i <= n; i++)
        {
            for (var j = 0; j <= m; j++)
            {
                dp[i, j] = double.PositiveInfinity;
            }
        }

        dp[0, 0] = 0;
        for (var i = 1; i <= n; i++)
        {
            var jStart = Math.Max(1, i - width);
            var jEnd = Math.Min(m, i + width);
            for (var j = jStart; j <= jEnd; j++)
            {
                var cost = Math.Abs(reference![i - 1] - actual![j - 1]);
                var previous = Math.Min(Math.Min(dp[i - 1, j], dp[i, j - 1]), dp[i - 1, j - 1]);
                dp[i, j] = cost + previous;
            }
        }

        var distance = dp[n, m];
        var pathLength = 0;
        var ci = n;
        var cj = m;
        while (ci > 0 && cj > 0)
        {
            pathLength++;
            var a = dp[ci - 1, cj];
            var b = dp[ci, cj - 1];
            var c = dp[ci - 1, cj - 1];
            if (c <= a && c <= b)
            {
                ci--;
                cj--;
            }
            else if (a <= b)
            {
                ci--;
            }
            else
            {
                cj--;
            }
        }

        while (ci > 0 || cj > 0)
        {
            pathLength++;
            if (ci > 0) ci--; else cj--;
        }

        var min = double.MaxValue;
        var max = double.MinValue;
        for (var i = 0; i < n; i++)
        {
            if (reference![i] < min) min = reference[i];
            if (reference[i] > max) max = reference[i];
        }

        var range = Math.Max(Epsilon, max - min);
        var normalized = distance / Math.Max(1, n + m) / range;
        return new CurveDtwResult(distance, normalized, pathLength);
    }

    /// <summary>
    /// 傅里叶分析：补零到 2 的幂并加 Hann 窗，返回幅值谱、局部谱峰、主频与谱能量。
    /// sampleIntervalSeconds 为采样间隔（秒）。
    /// </summary>
    public static CurveFourierResult Fourier(IReadOnlyList<double> values, double sampleIntervalSeconds)
    {
        if (values is null || values.Count < 2 || sampleIntervalSeconds <= 0 || !double.IsFinite(sampleIntervalSeconds))
        {
            return new CurveFourierResult([], [], null, 0, 0);
        }

        const int maxLength = 2048;
        var source = values.Count > maxLength ? Resample(values, maxLength) : values.ToArray();
        var n = source.Length;
        var fftLength = 1;
        while (fftLength < n)
        {
            fftLength <<= 1;
        }

        var mean = source.Average();
        var re = new double[fftLength];
        var im = new double[fftLength];
        for (var i = 0; i < n; i++)
        {
            var window = 0.5 * (1 - Math.Cos(2 * Math.PI * i / Math.Max(1, n - 1)));
            re[i] = (source[i] - mean) * window;
        }

        // 位反转重排
        for (int i = 1, j = 0; i < fftLength; i++)
        {
            var bit = fftLength >> 1;
            for (; (j & bit) != 0; bit >>= 1)
            {
                j ^= bit;
            }

            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (var length = 2; length <= fftLength; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var wRe = Math.Cos(angle);
            var wIm = Math.Sin(angle);
            for (var offset = 0; offset < fftLength; offset += length)
            {
                double curRe = 1;
                double curIm = 0;
                for (var k = 0; k < length / 2; k++)
                {
                    var uRe = re[offset + k];
                    var uIm = im[offset + k];
                    var vRe = re[offset + k + length / 2] * curRe - im[offset + k + length / 2] * curIm;
                    var vIm = re[offset + k + length / 2] * curIm + im[offset + k + length / 2] * curRe;
                    re[offset + k] = uRe + vRe;
                    im[offset + k] = uIm + vIm;
                    re[offset + k + length / 2] = uRe - vRe;
                    im[offset + k + length / 2] = uIm - vIm;
                    var nextRe = curRe * wRe - curIm * wIm;
                    curIm = curRe * wIm + curIm * wRe;
                    curRe = nextRe;
                }
            }
        }

        var spectrum = new List<CurveFourierPeak>(fftLength / 2);
        double dominantAmplitude = 0;
        double dominantFrequency = 0;
        double energy = 0;
        var half = fftLength / 2;
        for (var k = 1; k <= half; k++)
        {
            var amplitude = 2 * Math.Sqrt(re[k] * re[k] + im[k] * im[k]) / fftLength;
            var frequency = k / (fftLength * sampleIntervalSeconds);
            spectrum.Add(new CurveFourierPeak(frequency, amplitude));
            energy += amplitude * amplitude / 2;
            if (amplitude > dominantAmplitude)
            {
                dominantAmplitude = amplitude;
                dominantFrequency = frequency;
            }
        }

        var peaks = new List<CurveFourierPeak>();
        for (var k = 1; k < spectrum.Count - 1; k++)
        {
            if (spectrum[k].Amplitude > spectrum[k - 1].Amplitude
                && spectrum[k].Amplitude >= spectrum[k + 1].Amplitude)
            {
                peaks.Add(spectrum[k]);
            }
        }

        var topPeaks = peaks
            .OrderByDescending(p => p.Amplitude)
            .Take(5)
            .OrderBy(p => p.FrequencyHz)
            .ToList();
        return new CurveFourierResult(
            spectrum,
            topPeaks,
            dominantAmplitude > 0 ? dominantFrequency : null,
            dominantAmplitude,
            energy);
    }

    /// <summary>滑动窗口异常检测：以局部均值和标准差计算 Z 分数，合并连续异常点为区段。</summary>
    public static IReadOnlyList<CurveWindowAnomaly> SlidingWindowAnomalies(
        IReadOnlyList<double> values,
        int windowSize,
        double sigmaThreshold)
    {
        var n = values.Count;
        if (n < 3)
        {
            return [];
        }

        var width = Math.Clamp(windowSize, 3, n);
        var half = width / 2;
        var threshold = Math.Max(0.5, sigmaThreshold);
        var marked = new bool[n];
        var scores = new double[n];
        for (var i = 0; i < n; i++)
        {
            var left = Math.Max(0, i - half);
            var right = Math.Min(n - 1, i + half);
            // 留一法：邻域统计量不包含当前点，避免孤立尖峰把自身标准布拉大导致漏检。
            var count = 0;
            double sum = 0;
            for (var j = left; j <= right; j++)
            {
                if (j == i)
                {
                    continue;
                }

                sum += values[j];
                count++;
            }

            if (count == 0)
            {
                scores[i] = 0;
                continue;
            }

            var mean = sum / count;
            double squared = 0;
            for (var j = left; j <= right; j++)
            {
                if (j == i)
                {
                    continue;
                }

                var d = values[j] - mean;
                squared += d * d;
            }

            var std = Math.Sqrt(squared / count);
            double score;
            if (std < 1e-9)
            {
                score = Math.Abs(values[i] - mean) > 1e-9 ? 999 : 0;
            }
            else
            {
                score = Math.Abs(values[i] - mean) / std;
            }

            scores[i] = score;
            marked[i] = score >= threshold;
        }

        var result = new List<CurveWindowAnomaly>();
        var start = -1;
        double maxScore = 0;
        for (var i = 0; i <= n; i++)
        {
            var active = i < n && marked[i];
            if (active && start < 0)
            {
                start = i;
                maxScore = scores[i];
            }
            else if (active)
            {
                maxScore = Math.Max(maxScore, scores[i]);
            }
            else if (start >= 0)
            {
                var severity = maxScore >= threshold * 2 ? "High" : "Medium";
                result.Add(new CurveWindowAnomaly(start, i - 1, maxScore, severity));
                start = -1;
                maxScore = 0;
            }
        }

        return result;
    }

    /// <summary>确定性 K-Means 聚类（先按维度标准化），用于识别历史曲线故障模式。</summary>
    public static CurveClusterResult Cluster(IReadOnlyList<double[]> vectors, int k, int maxIterations = 50)
    {
        var count = vectors?.Count ?? 0;
        if (count == 0)
        {
            return new CurveClusterResult(0, [], [], 0);
        }

        var dimension = vectors![0]?.Length ?? 0;
        if (dimension == 0)
        {
            return new CurveClusterResult(1, Enumerable.Repeat(0, count).ToArray(), [Array.Empty<double>()], 0);
        }

        var clusters = Math.Clamp(k, 1, count);
        // 标准化到零均值、单位标准差，避免峰值/积分量纲相差悬殊主导距离。
        var normalized = new double[count][];
        var means = new double[dimension];
        var stds = new double[dimension];
        for (var d = 0; d < dimension; d++)
        {
            double sum = 0;
            for (var i = 0; i < count; i++)
            {
                sum += vectors[i][d];
            }

            means[d] = sum / count;
            double squared = 0;
            for (var i = 0; i < count; i++)
            {
                var diff = vectors[i][d] - means[d];
                squared += diff * diff;
            }

            stds[d] = Math.Sqrt(squared / count);
        }

        for (var i = 0; i < count; i++)
        {
            var row = new double[dimension];
            for (var d = 0; d < dimension; d++)
            {
                row[d] = stds[d] > 1e-9 ? (vectors[i][d] - means[d]) / stds[d] : 0;
            }

            normalized[i] = row;
        }

        var centroids = new List<double[]>();
        centroids.Add((double[])normalized[0].Clone());
        while (centroids.Count < clusters)
        {
            var farthestIndex = 0;
            var farthestDistance = -1d;
            for (var i = 0; i < count; i++)
            {
                var nearest = double.MaxValue;
                foreach (var centroid in centroids)
                {
                    nearest = Math.Min(nearest, SquaredDistance(normalized[i], centroid));
                }

                if (nearest > farthestDistance)
                {
                    farthestDistance = nearest;
                    farthestIndex = i;
                }
            }

            centroids.Add((double[])normalized[farthestIndex].Clone());
        }

        var assignments = new int[count];
        for (var iteration = 0; iteration < maxIterations; iteration++)
        {
            var changed = false;
            for (var i = 0; i < count; i++)
            {
                var bestCluster = 0;
                var bestDistance = double.MaxValue;
                for (var c = 0; c < clusters; c++)
                {
                    var distance = SquaredDistance(normalized[i], centroids[c]);
                    if (distance < bestDistance)
                    {
                        bestDistance = distance;
                        bestCluster = c;
                    }
                }

                if (assignments[i] != bestCluster)
                {
                    assignments[i] = bestCluster;
                    changed = true;
                }
            }

            if (!changed && iteration > 0)
            {
                break;
            }

            for (var c = 0; c < clusters; c++)
            {
                var members = Enumerable.Range(0, count).Where(i => assignments[i] == c).ToList();
                if (members.Count == 0)
                {
                    continue;
                }

                var next = new double[dimension];
                foreach (var member in members)
                {
                    for (var d = 0; d < dimension; d++)
                    {
                        next[d] += normalized[member][d];
                    }
                }

                for (var d = 0; d < dimension; d++)
                {
                    next[d] /= members.Count;
                }

                centroids[c] = next;
            }
        }

        double inertia = 0;
        for (var i = 0; i < count; i++)
        {
            inertia += SquaredDistance(normalized[i], centroids[assignments[i]]);
        }

        return new CurveClusterResult(clusters, assignments, centroids, inertia);
    }

    /// <summary>
    /// 标准曲线自动生成：将样本重采样到同一长度，自动对齐后逐点取中位数，
    /// 并以 10%/90% 分位数形成包络带（样本少时退化为最小/最大）。
    /// </summary>
    public static CurveGeneratedStandard BuildStandard(
        IReadOnlyList<double[]> curves,
        int targetPoints = 0,
        bool autoAlign = true)
    {
        var valid = curves?
            .Where(c => c is { Length: > 0 })
            .ToList() ?? [];
        if (valid.Count == 0)
        {
            return new CurveGeneratedStandard([], [], [], 0);
        }

        if (targetPoints <= 0)
        {
            var lengths = valid.Select(c => c.Length).OrderBy(x => x).ToList();
            targetPoints = lengths[lengths.Count / 2];
        }

        targetPoints = Math.Max(1, targetPoints);
        var resampled = valid.Select(c => Resample(c, targetPoints)).ToList();
        if (autoAlign && resampled.Count > 1)
        {
            var reference = resampled[0];
            var maxLag = Math.Max(1, targetPoints / 4);
            for (var i = 1; i < resampled.Count; i++)
            {
                var alignment = Align(resampled[i], reference, maxLag);
                if (alignment.Lag != 0)
                {
                    resampled[i] = ShiftToReference(resampled[i], alignment.Lag);
                }
            }
        }

        var values = new double[targetPoints];
        var lower = new double[targetPoints];
        var upper = new double[targetPoints];
        var column = new double[resampled.Count];
        for (var p = 0; p < targetPoints; p++)
        {
            for (var i = 0; i < resampled.Count; i++)
            {
                column[i] = resampled[i][p];
            }

            Array.Sort(column);
            values[p] = Percentile(column, 0.5);
            lower[p] = resampled.Count >= 2 ? Percentile(column, 0.1) : values[p];
            upper[p] = resampled.Count >= 2 ? Percentile(column, 0.9) : values[p];
        }

        return new CurveGeneratedStandard(values, lower, upper, resampled.Count);
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var position = Math.Clamp(percentile, 0, 1) * (sorted.Length - 1);
        var left = (int)Math.Floor(position);
        var right = Math.Min(sorted.Length - 1, left + 1);
        var fraction = position - left;
        return sorted[left] + (sorted[right] - sorted[left]) * fraction;
    }

    private static double SquaredDistance(double[] a, double[] b)
    {
        double sum = 0;
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++)
        {
            var diff = a[i] - b[i];
            sum += diff * diff;
        }

        return sum;
    }
}
