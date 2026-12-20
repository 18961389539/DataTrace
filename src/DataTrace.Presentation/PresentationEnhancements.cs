using System.Globalization;
using DataTrace.Contracts;

namespace DataTrace.Presentation;

public enum SemanticStatus
{
    Normal = 0,
    Warning = 1,
    Critical = 2,
    Info = 3,
    Offline = 4,
    Unknown = 5
}

/// <summary>主题调色板：统一颜色语义，支持暗色模式与色盲友好模式，并配套 WCAG 对比度计算。</summary>
public sealed record PresentationTheme(
    string Name,
    bool IsDark,
    bool IsColorBlind,
    string Background,
    string Surface,
    string Text,
    string MutedText,
    string Primary,
    string Accent,
    string Success,
    string Warning,
    string Danger,
    string Info,
    string Offline,
    IReadOnlyList<string> Series);

public static class PresentationThemes
{
    public static readonly PresentationTheme Light = new(
        "light", false, false, "#f7f9fb", "#ffffff", "#1f2933", "#4a5568",
        DtColors.Primary, DtColors.Accent, DtColors.Success, DtColors.Warning, DtColors.Danger, DtColors.Info, "#607d8b",
        [DtColors.Primary, "#b45309", DtColors.SeriesGreen, DtColors.Accent, DtColors.Danger]);

    public static readonly PresentationTheme Dark = new(
        "dark", true, false, "#151e27", "#1c2733", "#f5f7fa", "#b8c2cc",
        "#64b5f6", "#4dd0e1", "#81c784", "#ffb74d", "#ff8a80", "#4fc3f7", "#90a4ae",
        ["#64b5f6", "#ffb74d", "#81c784", "#4dd0e1", "#ff8a80"]);

    // Okabe-Ito 色盲友好序列（在暗底上选高亮档）
    public static readonly PresentationTheme LightColorBlind = Light with
    {
        Name = "light-colorblind",
        IsColorBlind = true,
        Series = ["#00629b", "#8a5a00", "#007a59", "#8a3d72", "#b23a00"]
    };

    public static readonly PresentationTheme DarkColorBlind = Dark with
    {
        Name = "dark-colorblind",
        IsColorBlind = true,
        Series = ["#56b4e9", "#f0e442", "#00e396", "#ff9cd0", "#ff8a65"]
    };

    public static PresentationTheme Resolve(bool dark, bool colorBlind)
        => dark ? (colorBlind ? DarkColorBlind : Dark) : (colorBlind ? LightColorBlind : Light);
}

public static class ColorSemantics
{
    public static string Resolve(SemanticStatus status, bool colorBlind = false, bool dark = false)
    {
        var theme = PresentationThemes.Resolve(dark, colorBlind);
        return status switch
        {
            SemanticStatus.Normal => theme.Success,
            SemanticStatus.Warning => theme.Warning,
            SemanticStatus.Critical => theme.Danger,
            SemanticStatus.Info => theme.Info,
            SemanticStatus.Offline => theme.Offline,
            _ => theme.MutedText
        };
    }

    public static string SeriesColor(int index, bool colorBlind = false, bool dark = false)
    {
        var palette = PresentationThemes.Resolve(dark, colorBlind).Series;
        return palette[Math.Abs(index) % palette.Count];
    }

    public static double ContrastRatio(string foregroundHex, string backgroundHex)
    {
        var l1 = RelativeLuminance(foregroundHex);
        var l2 = RelativeLuminance(backgroundHex);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return Math.Round((lighter + 0.05) / (darker + 0.05), 2);
    }

    private static double RelativeLuminance(string hex)
    {
        var clean = hex.TrimStart('#');
        if (clean.Length != 6)
        {
            throw new ArgumentException($"非法颜色值：{hex}");
        }
        var r = Channel(clean[0..2]);
        var g = Channel(clean[2..4]);
        var b = Channel(clean[4..6]);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Channel(string hex)
    {
        var value = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    public static IReadOnlyList<string> CheckContrast(PresentationTheme theme)
    {
        var failures = new List<string>();
        void Check(string name, string color, double min)
        {
            var ratio = ContrastRatio(color, theme.Background);
            if (ratio < min)
            {
                failures.Add($"{theme.Name}.{name} 对比度 {ratio:0.##} 低于 {min:0.##}");
            }
        }
        Check("Text", theme.Text, 4.5);
        Check("MutedText", theme.MutedText, 3.0);
        Check("Primary", theme.Primary, 3.0);
        Check("Success", theme.Success, 3.0);
        Check("Warning", theme.Warning, 3.0);
        Check("Danger", theme.Danger, 3.0);
        Check("Info", theme.Info, 3.0);
        foreach (var series in theme.Series)
        {
            var ratio = ContrastRatio(series, theme.Background);
            if (ratio < 3.0)
            {
                failures.Add($"{theme.Name}.Series({series}) 对比度 {ratio:0.##} 低于 3.0");
            }
        }
        return failures;
    }
}

/// <summary>纯函数大数据降采样（LTTB）与展示/导出共用数据管线。</summary>
public static class ChartDataDownsampler
{
    /// <summary>Largest-Triangle-Three-Buckets：保留首尾并优先保留视觉特征点，结果确定性可复现。</summary>
    public static (T[] X, T[] Y) Lttb<T>(T[] xs, T[] ys, int threshold, Func<T, double>? toDouble = null)
    {
        var count = Math.Min(xs.Length, ys.Length);
        if (threshold >= count || threshold < 3)
        {
            return (xs.Take(count).ToArray(), ys.Take(count).ToArray());
        }

        var convert = toDouble ?? (v => Convert.ToDouble(v, CultureInfo.InvariantCulture));
        var sampledX = new List<T>(threshold) { xs[0] };
        var sampledY = new List<T>(threshold) { ys[0] };
        var every = (double)(count - 2) / (threshold - 2);
        var a = 0;
        for (var i = 0; i < threshold - 2; i++)
        {
            // 下一桶平均值
            var avgStart = (int)Math.Floor((i + 1) * every) + 1;
            var avgEnd = Math.Min(count, (int)Math.Floor((i + 2) * every) + 1);
            if (avgEnd <= avgStart)
            {
                avgEnd = Math.Min(count, avgStart + 1);
            }
            var avgX = 0.0;
            var avgY = 0.0;
            for (var j = avgStart; j < avgEnd; j++)
            {
                avgX += convert(xs[j]);
                avgY += convert(ys[j]);
            }
            var avgLength = Math.Max(1, avgEnd - avgStart);
            avgX /= avgLength;
            avgY /= avgLength;

            // 当前桶选择最大三角形面积点
            var rangeStart = (int)Math.Floor(i * every) + 1;
            var rangeEnd = Math.Min(count - 1, (int)Math.Floor((i + 1) * every) + 1);
            if (rangeEnd <= rangeStart)
            {
                rangeEnd = Math.Min(count - 1, rangeStart + 1);
            }
            rangeStart = Math.Min(rangeStart, count - 1);
            rangeEnd = Math.Max(rangeEnd, Math.Min(count, rangeStart + 1));

            var ax = convert(xs[a]);
            var ay = convert(ys[a]);
            var maxArea = -1.0;
            var best = rangeStart;
            for (var j = rangeStart; j < rangeEnd; j++)
            {
                var area = Math.Abs((ax - avgX) * (convert(ys[j]) - ay) - (ax - convert(xs[j])) * (avgY - ay)) * 0.5;
                if (area > maxArea)
                {
                    maxArea = area;
                    best = j;
                }
            }
            sampledX.Add(xs[best]);
            sampledY.Add(ys[best]);
            a = best;
        }
        sampledX.Add(xs[count - 1]);
        sampledY.Add(ys[count - 1]);
        return (sampledX.ToArray(), sampledY.ToArray());
    }
}

public sealed record PreparedChartSeries(
    string Name,
    double[] X,
    double[] Y,
    double Min,
    double Max,
    int OriginalCount,
    bool Sampled,
    string? Unit,
    string Color);

public sealed record PreparedChartData(
    string ThemeName,
    bool Downsampled,
    double Min,
    double Max,
    IReadOnlyList<PreparedChartSeries> Series,
    DateTime[]? SharedTimestamps);

/// <summary>页面展示与图表导出共用同一份降采样/配色/极值计算结果，避免展示与导出数据口径不一致。</summary>
public static class ChartDataPipeline
{
    public static PreparedChartData Prepare(
        IReadOnlyList<LineSeries> series,
        int maxPoints = 500,
        bool colorBlind = false,
        bool dark = false,
        DateTime[]? sharedTimestamps = null)
    {
        maxPoints = Math.Clamp(maxPoints, 10, 10_000);
        var theme = PresentationThemes.Resolve(dark, colorBlind);
        var prepared = new List<PreparedChartSeries>(series.Count);
        var downsampled = false;
        double globalMin = double.MaxValue;
        double globalMax = double.MinValue;
        var index = 0;
        foreach (var item in series)
        {
            var values = item.Values ?? [];
            var xs = item.XValues ?? Enumerable.Range(0, values.Length).Select(i => (float)i).ToArray();
            var count = Math.Min(values.Length, xs.Length);
            var (min, max) = ChartUtil.Range(values);
            double[] outX;
            double[] outY;
            if (count > maxPoints)
            {
                downsampled = true;
                var (sx, sy) = ChartDataDownsampler.Lttb(
                    xs.Take(count).ToArray(), values.Take(count).ToArray(), maxPoints, v => v);
                outX = sx.Select(v => (double)v).ToArray();
                outY = sy.Select(v => (double)v).ToArray();
            }
            else
            {
                outX = xs.Take(count).Select(v => (double)v).ToArray();
                outY = values.Take(count).Select(v => (double)v).ToArray();
            }
            globalMin = Math.Min(globalMin, min);
            globalMax = Math.Max(globalMax, max);
            prepared.Add(new PreparedChartSeries(
                item.Name, outX, outY, min, max, count, count > maxPoints, item.Unit,
                string.IsNullOrWhiteSpace(item.Color) ? theme.Series[index % theme.Series.Count] : item.Color));
            index++;
        }
        if (prepared.Count == 0)
        {
            globalMin = 0;
            globalMax = 1;
        }
        return new PreparedChartData(theme.Name, downsampled, globalMin, globalMax, prepared, sharedTimestamps);
    }
}

/// <summary>图表导出数据构造：直接消费 PreparedChartData，与页面展示使用同一份数据与配色。</summary>
public static class ChartExportDataBuilder
{
    public static IReadOnlyList<string> Headers(PreparedChartData chart)
        => chart.Series.SelectMany(s => new[] { $"{s.Name} X", $"{s.Name} Y" }).ToList();

    public static IReadOnlyList<IReadOnlyList<string?>> Rows(PreparedChartData chart)
    {
        var maxPoints = chart.Series.Count == 0 ? 0 : chart.Series.Max(s => s.Y.Length);
        var rows = new List<IReadOnlyList<string?>>(maxPoints);
        for (var row = 0; row < maxPoints; row++)
        {
            var values = new List<string?>();
            foreach (var series in chart.Series)
            {
                values.Add(row < series.X.Length ? Format(series.X[row]) : "");
                values.Add(row < series.Y.Length ? Format(series.Y[row]) : "");
            }
            rows.Add(values);
        }
        return rows;
    }

    private static string Format(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
