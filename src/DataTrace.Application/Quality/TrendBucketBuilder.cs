using DataTrace.Application.Runtime;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Quality;

/// <summary>把点位原始趋势点按固定时间桶聚合为均值序列，保留桶内样本数与当时生效的规格限。</summary>
public static class TrendBucketBuilder
{
    public static IReadOnlyList<TrendBucket> Build(
        IReadOnlyList<TagTrendPoint> points,
        int bucketMinutes,
        TagLimits configLimits)
    {
        ArgumentNullException.ThrowIfNull(points);
        var minutes = TrendPredictionEngine.NormalizeBucketMinutes(bucketMinutes);
        var filtered = points
            .Where(point => double.IsFinite(point.Value)
                            && (point.PurposeSnapshot is null or TagPurpose.QualityMeasurement))
            .OrderBy(point => point.Time)
            .ToList();
        if (filtered.Count == 0)
        {
            return [];
        }

        var buckets = new List<TrendBucket>();
        foreach (var group in filtered.GroupBy(point => BucketStart(point.Time, minutes)).OrderBy(group => group.Key))
        {
            var ordered = group.OrderBy(point => point.Time).ToList();
            var last = ordered[^1];
            var fromConfig = last.LowerLimit is null && last.UpperLimit is null;
            var lower = fromConfig ? configLimits.Lower : last.LowerLimit;
            var upper = fromConfig ? configLimits.Upper : last.UpperLimit;
            var warningLower = fromConfig ? configLimits.WarningLower : null;
            var warningUpper = fromConfig ? configLimits.WarningUpper : null;
            buckets.Add(new TrendBucket(
                group.Key,
                ordered.Average(point => point.Value),
                ordered.Count,
                lower,
                upper,
                warningLower,
                warningUpper));
        }

        return buckets;
    }

    private static DateTime BucketStart(DateTime time, int bucketMinutes)
    {
        var minuteOfDay = time.Hour * 60 + time.Minute;
        var bucketMinute = minuteOfDay / bucketMinutes * bucketMinutes;
        return new DateTime(time.Year, time.Month, time.Day, bucketMinute / 60, bucketMinute % 60, 0, time.Kind);
    }
}
