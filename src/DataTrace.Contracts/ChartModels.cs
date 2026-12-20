namespace DataTrace.Contracts;

/// <summary>
/// 折线图的绘图区几何：边距与坐标换算。
/// </summary>
public readonly record struct ChartBox(
    double Width,
    double Height,
    double Left = 52,
    double Right = 14,
    double Top = 12,
    double Bottom = 26)
{
    public double PlotWidth => Math.Max(1, Width - Left - Right);

    public double PlotHeight => Math.Max(1, Height - Top - Bottom);

    public double X(int index, int count)
        => count <= 1 ? Left + PlotWidth / 2 : Left + index * PlotWidth / (count - 1);

    public double Y(double value, double min, double max)
    {
        var span = Math.Max(1e-9, max - min);
        return Top + PlotHeight - (value - min) / span * PlotHeight;
    }
}

/// <summary>一条曲线：Values 为 Y 值，XValues 为空时按点序号作为 X。</summary>
[ContractVersion(ContractVersions.V1)]
public sealed class LineSeries
{
    public required string Name { get; init; }
    public required float[] Values { get; init; }
    public float[]? XValues { get; init; }
    public DateTime[]? TimeValues { get; init; }
    public string Color { get; init; } = "var(--dt-series-primary)";
    public string? Unit { get; init; }

    /// <summary>离散状态（例如布尔结果）使用阶梯线，避免暗示状态之间存在连续变化。</summary>
    public bool IsDiscrete { get; init; }
}
