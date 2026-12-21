using System.Globalization;
using DataTrace.Contracts;

namespace DataTrace.Presentation;

/// <summary>
/// 折线图序列配色：指向 app.css 的 --dt-series-* 变量，由主题在明暗两档之间切换，
/// 浅色档与 <see cref="DtColors"/> 同值、暗色档由 html.dt-theme-dark 覆盖。
/// </summary>
/// <remarks>
/// 这里曾经直接取 <see cref="DtColors"/> 的十六进制：暗色主题只把绘图底色换成 #151e27，
/// 线条却仍是浅色档的深蓝深红，#c62828 落在深底上只有约 2.5:1，低于图形元素 3:1 的下限，
/// 而这两条正是过程能力页判定上下控制限用的线。
/// SVG 的 stroke="" 这类呈现属性不解析 var()，所以取值一律走 style="stroke:…"（见 LineChart）。
/// </remarks>
public static class ChartColors
{
    public const string Primary = "var(--dt-series-primary)";
    public const string Secondary = "var(--dt-series-amber)";
    public const string Third = "var(--dt-series-green)";
    public const string Alert = "var(--dt-series-alert)";

    public static string ByIndex(int index) => (index % 3) switch
    {
        0 => Primary,
        1 => Secondary,
        _ => Third
    };

    public static string ForJudgement(bool isNg) => isNg ? Alert : Primary;
}

/// <summary>折线图公共计算：量程、降采样、点数与网格刻度。</summary>
public static class ChartUtil
{
    /// <summary>是否存在 NaN / Infinity 等非有限数值（图表需按“数据异常”提示并跳过绘制）。</summary>
    public static bool HasInvalidValues(IReadOnlyList<float> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (!float.IsFinite(values[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>取量程；全平数据也给出一点上下裕度，避免除零。非有限数值会被忽略，全部异常时回退到 (0,1)。</summary>
    public static (double Min, double Max) Range(IReadOnlyList<float> values)
    {
        double min = double.MaxValue;
        double max = double.MinValue;
        var found = false;
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (!float.IsFinite(value))
            {
                continue;
            }

            found = true;
            if (value < min) min = value;
            if (value > max) max = value;
        }

        if (!found)
        {
            return (0, 1);
        }

        if (Math.Abs(max - min) < 1e-9)
        {
            var pad = Math.Abs(max) < 1e-9 ? 1 : Math.Abs(max) * 0.05;
            return (min - pad, max + pad);
        }

        return (min, max);
    }

    public static (double Min, double Max) Range(IReadOnlyList<double> values)
    {
        double min = double.MaxValue;
        double max = double.MinValue;
        var found = false;
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (!double.IsFinite(value))
            {
                continue;
            }

            found = true;
            if (value < min) min = value;
            if (value > max) max = value;
        }

        if (!found)
        {
            return (0, 1);
        }

        if (Math.Abs(max - min) < 1e-9)
        {
            var pad = Math.Abs(max) < 1e-9 ? 1 : Math.Abs(max) * 0.05;
            return (min - pad, max + pad);
        }

        return (min, max);
    }

    /// <summary>
    /// 按 X 分桶抽稀时保留下来的下标（升序，含末点），桶内保留最小值点与最大值点（按 x 先后写入）。
    /// 给"X 就是点序号"的调用方用：先拿下标，再只给留下的点建 X 列，
    /// 不必为一列最终用不上的序号铺满整条原始长度。
    /// </summary>
    public static int[] SampleIndices(
        float[] values,
        int maxPoints,
        IReadOnlyCollection<int>? mustKeep = null,
        IReadOnlyCollection<int>? outOfLimitIndices = null)
    {
        var count = values.Length;
        if (count == 0)
        {
            return [];
        }

        if (count <= maxPoints)
        {
            var all = new int[count];
            for (var i = 0; i < count; i++)
            {
                all[i] = i;
            }

            return all;
        }

        var protectedIndices = new HashSet<int> { 0, count - 1 };
        var minIndex = -1;
        var maxIndex = -1;
        for (var i = 0; i < count; i++)
        {
            if (!float.IsFinite(values[i]))
            {
                continue;
            }

            if (minIndex < 0 || values[i] < values[minIndex])
            {
                minIndex = i;
            }

            if (maxIndex < 0 || values[i] > values[maxIndex])
            {
                maxIndex = i;
            }
        }

        if (minIndex >= 0) protectedIndices.Add(minIndex);
        if (maxIndex >= 0) protectedIndices.Add(maxIndex);
        if (mustKeep is not null)
        {
            foreach (var index in mustKeep)
            {
                if (index >= 0 && index < count) protectedIndices.Add(index);
            }
        }

        if (outOfLimitIndices is not null)
        {
            foreach (var index in outOfLimitIndices)
            {
                if (index >= 0 && index < count) protectedIndices.Add(index);
            }
        }

        var buckets = Math.Max(1, maxPoints / 2);
        var picks = new HashSet<int>(protectedIndices);
        var size = (double)count / buckets;

        for (var b = 0; b < buckets; b++)
        {
            var from = (int)(b * size);
            var to = Math.Min(count - 1, (int)((b + 1) * size) - 1);
            if (to < from)
            {
                continue;
            }

            var low = from;
            var high = from;
            for (var i = from; i <= to; i++)
            {
                if (!float.IsFinite(values[i]))
                {
                    continue;
                }

                if (!float.IsFinite(values[low]) || values[i] < values[low])
                {
                    low = i;
                }

                if (!float.IsFinite(values[high]) || values[i] > values[high])
                {
                    high = i;
                }
            }

            picks.Add(low);
            picks.Add(high);
        }

        var ordered = picks.OrderBy(index => index).ToArray();
        return ordered;
    }

    /// <summary>
    /// 按 X 分桶抽稀：每桶保留该桶的最小点与最大点（按 x 先后写入），并返回<b>抽稀前</b>的真实极值。
    /// </summary>
    /// <remarks>
    /// 就近取点会把尖峰整条抹掉，而压力曲线与 SPC 要看的恰恰是尖峰。
    /// 极值也必须在抽稀之前算：否则图例上的最小/最大不是真实最值，
    /// Y 轴还会按抽稀后的量程画，把尖峰裁到画框外面。
    /// </remarks>
    public static (float[] X, float[] Y, double Min, double Max) SampleEnvelope(
        float[] values,
        float[] xs,
        int maxPoints,
        IReadOnlyCollection<int>? mustKeep = null,
        IReadOnlyCollection<int>? outOfLimitIndices = null)
    {
        var count = values.Length;
        var (min, max) = Range(values);

        if (count == 0 || count <= maxPoints)
        {
            return (xs, values, min, max);
        }

        var indices = SampleIndices(values, maxPoints, mustKeep, outOfLimitIndices);
        var outX = new float[indices.Length];
        var outY = new float[indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            outX[i] = xs[indices[i]];
            outY[i] = values[indices[i]];
        }

        return (outX, outY, min, max);
    }

    /// <summary>把一列数值转成 SVG polyline 的 points 属性。</summary>
    public static string Polyline(IReadOnlyList<float> values, in ChartBox box, double min, double max)
    {
        if (values.Count == 0)
        {
            return "";
        }

        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append(Format(box.X(i, values.Count)));
            builder.Append(',');
            builder.Append(Format(box.Y(values[i], min, max)));
        }

        return builder.ToString();
    }

    /// <summary>Y 轴 5 档刻度值（从大到小）。</summary>
    public static IReadOnlyList<double> Ticks(double min, double max, int count = 5)
    {
        var span = max - min;
        if (count < 2)
        {
            count = 2;
        }

        var ticks = new double[count];
        for (var i = 0; i < count; i++)
        {
            ticks[i] = min + span * i / (count - 1);
        }

        return ticks;
    }

    /// <summary>刻度文本：大数走科学计数法的简化写法，保持标签短。</summary>
    public static string Label(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 100000)
        {
            return value.ToString("0.0E+0", CultureInfo.InvariantCulture);
        }

        var digits = abs >= 100 ? 0 : abs >= 1 ? 1 : 3;
        return value.ToString("F" + digits, CultureInfo.InvariantCulture);
    }

    private static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
