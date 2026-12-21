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

    /// <summary>抽稀时必须保留的原始采样下标（越限点、首尾点、峰谷等）。</summary>
    public int[]? ProtectedIndices { get; init; }

    /// <summary>越限点下标；绘图抽稀时强制保留，确保缩放前后仍可定位。</summary>
    public int[]? OutOfLimitIndices { get; init; }
}

/// <summary>曲线叠加来源：当前件、合格基线或指定对照件。</summary>
public enum CurveOverlayKind
{
    QualifiedBaseline = 0,
    Reference = 1,
    Current = 2
}

/// <summary>叠加到曲线图上的另一条波形（保留其原始采样索引）。</summary>
public sealed class CurveOverlay
{
    public required string Name { get; init; }
    public required float[] Values { get; init; }
    public float[]? XValues { get; init; }
    public string Color { get; init; } = "var(--dt-series-amber)";
    public CurveOverlayKind Kind { get; init; } = CurveOverlayKind.Reference;
    public string? Unit { get; init; }
    public int[]? OutOfLimitIndices { get; init; }
}
