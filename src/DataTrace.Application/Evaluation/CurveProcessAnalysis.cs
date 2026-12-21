using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Evaluation;

/// <summary>曲线类型：时间序列曲线或 XY 工艺曲线（如压装位移-压力）。</summary>
public enum CurveKind
{
    TimeSeries = 0,
    XyProcess = 1
}

/// <summary>压装等工艺曲线的物理分段。</summary>
public enum CurveSegmentKind
{
    Loading = 0,
    Holding = 1,
    Unloading = 2
}

/// <summary>按采样顺序划分的工艺段，索引指向完整采样，不按 X 值重排。</summary>
public sealed record CurveSegment(
    CurveSegmentKind Kind,
    int StartIndex,
    int EndIndex,
    double StartValue,
    double EndValue)
{
    public int PointCount => EndIndex - StartIndex + 1;

    public string Label => Kind switch
    {
        CurveSegmentKind.Loading => "加载",
        CurveSegmentKind.Holding => "保压",
        CurveSegmentKind.Unloading => "卸载",
        _ => Kind.ToString()
    };
}

public static partial class CurveDataQualityAnalyzer
{
    /// <summary>按序列角色判断曲线类型：同时存在 X 与 Y 视为 XY 工艺曲线，否则为时间序列。</summary>
    public static CurveKind Classify(CurveDefinition? curve)
        => curve is null ? CurveKind.TimeSeries : Classify(curve.Series.Select(series => series.Role));

    public static CurveKind Classify(IEnumerable<SeriesRole>? roles)
    {
        if (roles is null)
        {
            return CurveKind.TimeSeries;
        }

        var hasX = false;
        var hasY = false;
        foreach (var role in roles)
        {
            if (role == SeriesRole.X)
            {
                hasX = true;
            }
            else if (role == SeriesRole.Y)
            {
                hasY = true;
            }
        }

        return hasX && hasY ? CurveKind.XyProcess : CurveKind.TimeSeries;
    }

    /// <summary>
    /// 分析 XY 工艺曲线。位移序列允许正常回程（X 非单调），不按 X 排序；
    /// 长度不一致、NaN/Infinity、量程异常或明显跳变仍显式报告。
    /// </summary>
    public static CurveDataQualityReport AnalyzeXy(
        IReadOnlyList<float>? xValues,
        IReadOnlyList<float>? yValues,
        CurveDataQualityOptions? options = null,
        bool allowReturnStroke = true,
        int? expectedPointCount = null)
    {
        options ??= new CurveDataQualityOptions();
        var anomalies = new List<CurveDataAnomaly>();
        var xList = xValues ?? [];
        var yList = yValues ?? [];

        if (xList.Count != yList.Count)
        {
            anomalies.Add(new CurveDataAnomaly(
                CurveDataAnomalyKind.LengthMismatch,
                CurveAnomalyCategory.InvalidData,
                null,
                $"XY 曲线长度不一致：X {xList.Count} 点，Y {yList.Count} 点"));
        }

        var yOptions = options;
        var xOptions = allowReturnStroke ? options with { SuddenJumpRatio = 0 } : options;
        var yReport = Analyze(yList, expectedPointCount: expectedPointCount, options: yOptions);
        var xReport = Analyze(xList, options: xOptions);
        anomalies.AddRange(yReport.Anomalies);
        anomalies.AddRange(xReport.Anomalies);

        var missing = yReport.MissingPointCount + xReport.MissingPointCount;
        var outliers = yReport.OutlierCount + xReport.OutlierCount;
        return Finish(anomalies, missing, outliers, Math.Max(xList.Count, yList.Count));
    }

    /// <summary>位移序列是否出现回程（达到峰值后再次下降）。</summary>
    public static bool HasReturnStroke(IReadOnlyList<float>? xValues)
    {
        if (xValues is null || xValues.Count < 3)
        {
            return false;
        }

        var peakIndex = 0;
        var peak = float.MinValue;
        for (var i = 0; i < xValues.Count; i++)
        {
            if (!float.IsFinite(xValues[i]))
            {
                continue;
            }

            if (xValues[i] > peak)
            {
                peak = xValues[i];
                peakIndex = i;
            }
        }

        for (var i = peakIndex + 1; i < xValues.Count; i++)
        {
            if (float.IsFinite(xValues[i]) && xValues[i] < peak)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按完整采样顺序把工艺曲线分成加载、保压、卸载段。
    /// 时间序列没有压装工艺段，返回空列表；XY 曲线以主序列峰值平台划分，保留原始索引。
    /// </summary>
    public static IReadOnlyList<CurveSegment> Segment(
        IReadOnlyList<float>? values,
        CurveKind kind = CurveKind.XyProcess)
    {
        if (kind != CurveKind.XyProcess || values is null || values.Count < 3)
        {
            return [];
        }

        var n = values.Count;
        double min = double.MaxValue;
        double max = double.MinValue;
        var peakIndex = 0;
        var finite = false;
        for (var i = 0; i < n; i++)
        {
            var value = values[i];
            if (!float.IsFinite(value))
            {
                continue;
            }

            finite = true;
            if (value < min) min = value;
            if (value > max)
            {
                max = value;
                peakIndex = i;
            }
        }

        if (!finite)
        {
            return [];
        }

        var span = max - min;
        if (span <= 0)
        {
            return
            [
                new CurveSegment(CurveSegmentKind.Holding, 0, n - 1, values[0], values[^1])
            ];
        }

        var plateauThreshold = max - span * 0.05;
        var holdStart = peakIndex;
        while (holdStart > 0 && float.IsFinite(values[holdStart - 1]) && values[holdStart - 1] >= plateauThreshold)
        {
            holdStart--;
        }

        var holdEnd = peakIndex;
        while (holdEnd + 1 < n && float.IsFinite(values[holdEnd + 1]) && values[holdEnd + 1] >= plateauThreshold)
        {
            holdEnd++;
        }

        var segments = new List<CurveSegment>(3);
        if (holdStart > 0)
        {
            segments.Add(new CurveSegment(
                CurveSegmentKind.Loading, 0, holdStart, values[0], values[holdStart]));
        }

        segments.Add(new CurveSegment(
            CurveSegmentKind.Holding, holdStart, holdEnd, values[holdStart], values[holdEnd]));

        if (holdEnd < n - 1)
        {
            segments.Add(new CurveSegment(
                CurveSegmentKind.Unloading, holdEnd, n - 1, values[holdEnd], values[^1]));
        }

        return segments;
    }

    /// <summary>XY 曲线按 Y（压力/力）分段；X 回程不改变采样顺序与索引。</summary>
    public static IReadOnlyList<CurveSegment> SegmentXy(
        IReadOnlyList<float>? xValues,
        IReadOnlyList<float>? yValues)
    {
        var primary = yValues is { Count: > 0 } ? yValues : xValues;
        return Segment(primary, CurveKind.XyProcess);
    }
}
