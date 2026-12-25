namespace DataTrace.Domain.Assets;

/// <summary>设备可靠性指标计算结果。</summary>
public sealed record AssetReliabilityMetrics(
    int AssetId,
    DateTime WindowStart,
    DateTime WindowEnd,
    int DowntimeCount,
    int UnplannedFaultCount,
    double TotalDowntimeMinutes,
    double FaultDowntimeMinutes,
    double? MtbfHours,
    double? MttrMinutes,
    double AvailabilityPercent);

/// <summary>
/// 纯领域可靠性计算器：按统计窗口内的停机记录与维修记录计算 MTBF、MTTR、停机次数与可用率。
/// </summary>
public static class AssetReliabilityCalculator
{
    public static AssetReliabilityMetrics Calculate(
        int assetId,
        DateTime windowStart,
        DateTime windowEnd,
        IReadOnlyList<DowntimeRecord> downtimes,
        IReadOnlyList<RepairRecord> repairs)
    {
        if (windowEnd <= windowStart)
        {
            return new AssetReliabilityMetrics(assetId, windowStart, windowEnd, 0, 0, 0, 0, null, null, 100d);
        }

        var windowMinutes = (windowEnd - windowStart).TotalMinutes;
        double totalDowntimeMinutes = 0;
        double faultDowntimeMinutes = 0;
        int downtimeCount = 0;
        int unplannedFaultCount = 0;

        foreach (var dt in downtimes)
        {
            if (dt.AssetId != assetId)
            {
                continue;
            }

            var effectiveStart = dt.StartedAt > windowStart ? dt.StartedAt : windowStart;
            var rawEnd = dt.EndedAt ?? windowEnd;
            var effectiveEnd = rawEnd < windowEnd ? rawEnd : windowEnd;
            if (effectiveEnd <= effectiveStart)
            {
                continue;
            }

            var minutes = (effectiveEnd - effectiveStart).TotalMinutes;
            downtimeCount++;
            totalDowntimeMinutes += minutes;

            if (dt.Category is DowntimeCategory.UnplannedFault or DowntimeCategory.EmergencyStop)
            {
                unplannedFaultCount++;
                faultDowntimeMinutes += minutes;
            }
        }

        // 若没有非计划停机记录，但存在已关闭且含起止时间的故障维修单，也可补算维修时长
        var closedRepairsWithDuration = repairs
            .Where(r => r.AssetId == assetId
                        && r.StartedAt.HasValue
                        && r.CompletedAt.HasValue
                        && r.CompletedAt.Value > r.StartedAt.Value
                        && r.CompletedAt.Value >= windowStart
                        && r.StartedAt.Value <= windowEnd)
            .ToList();

        var operatingMinutes = Math.Max(0, windowMinutes - totalDowntimeMinutes);
        var availability = windowMinutes > 0
            ? Math.Round(Math.Clamp(operatingMinutes / windowMinutes * 100d, 0d, 100d), 2)
            : 100d;

        double? mtbfHours = unplannedFaultCount > 0
            ? Math.Round((operatingMinutes / 60d) / unplannedFaultCount, 2)
            : null;

        double? mttrMinutes = null;
        if (unplannedFaultCount > 0 && faultDowntimeMinutes > 0)
        {
            mttrMinutes = Math.Round(faultDowntimeMinutes / unplannedFaultCount, 2);
        }
        else if (closedRepairsWithDuration.Count > 0)
        {
            var avgRepair = closedRepairsWithDuration
                .Average(r => (r.CompletedAt!.Value - r.StartedAt!.Value).TotalMinutes);
            mttrMinutes = Math.Round(avgRepair, 2);
        }

        return new AssetReliabilityMetrics(
            assetId,
            windowStart,
            windowEnd,
            downtimeCount,
            unplannedFaultCount,
            Math.Round(totalDowntimeMinutes, 2),
            Math.Round(faultDowntimeMinutes, 2),
            mtbfHours,
            mttrMinutes,
            availability);
    }
}
