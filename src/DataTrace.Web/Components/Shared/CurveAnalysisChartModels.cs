namespace DataTrace.Web.Components.Shared;

/// <summary>曲线分析图表中的一条叠加曲线（XY 或按采样序号）。</summary>
public sealed class CurveAnalysisChartSeries
{
    public string Name { get; init; } = "";
    public double[] X { get; init; } = [];
    public double[] Y { get; init; } = [];
    public string Color { get; init; } = "#1976d2";
    public double StrokeWidth { get; init; } = 1.6;
    public bool IsDashed { get; init; }
}

/// <summary>曲线上自动标记的异常区段（按 X 坐标绘制高亮区域）。</summary>
public sealed class CurveAnalysisChartRegion
{
    public double XStart { get; init; }
    public double XEnd { get; init; }
    public string Label { get; init; } = "";
    public string Severity { get; init; } = "Medium";
    public string Kind { get; init; } = "";
}

/// <summary>标准曲线的包络带（上/下界曲线）。</summary>
public sealed class CurveAnalysisChartBand
{
    public string Name { get; init; } = "";
    public double[] X { get; init; } = [];
    public double[] Lower { get; init; } = [];
    public double[] Upper { get; init; } = [];
    public string Color { get; init; } = "#1565c0";
}

/// <summary>可拖动判定窗口变更事件。</summary>
public readonly record struct CurveDecisionWindowChange(double StartRatio, double EndRatio);

/// <summary>缩放范围变更事件。</summary>
public readonly record struct CurveZoomChange(double StartRatio, double EndRatio);
