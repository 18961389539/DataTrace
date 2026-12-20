namespace DataTrace.Application.Evaluation;

/// <summary>曲线查询输出点（降采样/分页后）。</summary>
public readonly record struct CurvePoint(int Index, double Value);

/// <summary>曲线查询计划：首屏只加载摘要，缩放后再加载细节，大曲线服务端降采样。</summary>
public sealed record CurveQueryPlan(
    int TotalPoints,
    int TargetPoints,
    int PageIndex,
    int PageSize,
    bool SummaryOnly,
    bool Downsampled)
{
    public static CurveQueryPlan Create(int totalPoints, int targetPoints = 0, int pageSize = 0, bool summaryOnly = false)
    {
        var effectiveTarget = targetPoints > 0 ? targetPoints : totalPoints;
        var effectivePage = pageSize > 0 ? pageSize : 1000;
        return new CurveQueryPlan(
            totalPoints,
            effectiveTarget,
            pageSize > 0 ? 1 : 0,
            effectivePage,
            summaryOnly,
            effectiveTarget < totalPoints);
    }
}

/// <summary>大曲线服务端降采样：LTTB（最大三角形三桶）保留峰值与形状特征。</summary>
public static class CurveDownsampler
{
    public static IReadOnlyList<CurvePoint> Downsample(IReadOnlyList<double> values, int targetPoints)
    {
        if (values is null || values.Count == 0)
        {
            return [];
        }

        if (targetPoints <= 0 || values.Count <= targetPoints || targetPoints < 3)
        {
            return values.Select((v, i) => new CurvePoint(i, v)).ToList();
        }

        var result = new List<CurvePoint>(targetPoints) { new(0, values[0]) };
        var bucketSize = (double)(values.Count - 2) / (targetPoints - 2);
        var a = 0;

        for (var i = 0; i < targetPoints - 2; i++)
        {
            var rangeStart = (int)Math.Floor((i + 1) * bucketSize) + 1;
            var rangeEnd = Math.Min((int)Math.Floor((i + 2) * bucketSize) + 1, values.Count - 1);
            var avgCount = Math.Max(1, rangeEnd - rangeStart);
            double avgX = 0;
            double avgY = 0;
            for (var j = rangeStart; j < Math.Min(values.Count - 1, rangeStart + avgCount); j++)
            {
                avgX += j;
                avgY += values[j];
            }

            avgX /= avgCount;
            avgY /= avgCount;

            var bucketStart = (int)Math.Floor(i * bucketSize) + 1;
            var bucketEnd = Math.Min((int)Math.Floor((i + 1) * bucketSize) + 1, values.Count - 1);
            var maxArea = -1.0;
            var selected = bucketStart;
            for (var j = bucketStart; j < bucketEnd; j++)
            {
                var area = Math.Abs(
                    (a - avgX) * (values[j] - values[a])
                    - (a - j) * (avgY - values[a]));
                if (area > maxArea)
                {
                    maxArea = area;
                    selected = j;
                }
            }

            result.Add(new CurvePoint(selected, values[selected]));
            a = selected;
        }

        result.Add(new CurvePoint(values.Count - 1, values[^1]));
        return result;
    }

    public static IReadOnlyList<CurvePoint> DownsamplePage(
        IReadOnlyList<double> values,
        CurveQueryPlan plan)
    {
        var downsampled = Downsample(values, plan.TargetPoints);
        if (plan.PageSize <= 0)
        {
            return downsampled;
        }

        var pageSize = Math.Max(1, plan.PageSize);
        var skip = Math.Max(0, plan.PageIndex - 1) * pageSize;
        return downsampled.Skip(skip).Take(pageSize).ToList();
    }

    /// <summary>首屏摘要统计：不返回整条曲线，只给点数、极值与均值。</summary>
    public static CurveSummarySummary Summarize(IReadOnlyList<double> values)
    {
        if (values is null || values.Count == 0)
        {
            return new CurveSummarySummary(0, null, null, null);
        }

        var finite = values.Where(double.IsFinite).ToList();
        return new CurveSummarySummary(
            values.Count,
            finite.Count == 0 ? null : finite.Min(),
            finite.Count == 0 ? null : finite.Max(),
            finite.Count == 0 ? null : finite.Average());
    }
}

public sealed record CurveSummarySummary(int PointCount, double? Min, double? Max, double? Mean);

/// <summary>原始曲线下载描述：长期曲线以压缩二进制保存，接口按需返回原始字节与校验摘要。</summary>
public sealed record CurveRawDownloadDescriptor(
    string CurveCode,
    string StorageFormat,
    int PointCount,
    string RelativePath,
    long FileSize,
    uint Crc32,
    bool SupportsRangeDownload = true);
