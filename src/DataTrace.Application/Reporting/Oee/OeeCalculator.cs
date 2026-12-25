using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Reporting.Oee;

/// <summary>
/// 纯函数 OEE 与生产效率计算引擎。
/// 保证同一时间范围内开动率、性能效率、良品率、OEE、计划/非计划停机、微停、节拍与工单达成率口径完全一致：
/// 1. 计划停机（排程 + 人工修正为 Planned）从负荷时间扣除，绝不计入设备故障。
/// 2. 良品率 = OK / (OK + NG)，与直通率/产量报表一致。
/// 3. 理论节拍优先取型号/工站配置，未配置时回退区间中位节拍。
/// </summary>
public static class OeeCalculator
{
    public sealed record StationConfigInfo(
        int StationId,
        string StationCode,
        string StationName,
        int LineId,
        string LineName,
        int Sequence,
        bool IsLastStation,
        double? TheoreticalCycleTimeSeconds);

    public sealed record PlannedWindow(
        int Id,
        string Name,
        int? LineId,
        int? StationId,
        DateTime StartLocal,
        DateTime EndLocal,
        string Reason);

    public sealed record OverrideInfo(
        string EventKey,
        DowntimeCategory Category,
        string Reason,
        string UpdatedBy,
        DateTime UpdatedAtLocal);

    public sealed record CalculationInput(
        DateTime From,
        DateTime To,
        DateTime AsOf,
        int ShiftStartHour,
        int ShiftLengthHours,
        int MicroStopMinSeconds,
        int MicroStopMaxSeconds,
        IReadOnlyList<StationConfigInfo> Stations,
        IReadOnlyList<OeePassObservation> Passes,
        IReadOnlyList<PlannedWindow> PlannedWindows,
        IReadOnlyDictionary<string, OverrideInfo> Overrides,
        IReadOnlyDictionary<string, double> RecipeCycleTimesSeconds,
        IReadOnlyList<WorkOrder> WorkOrders,
        OeeQuery Query);

    private sealed record Interval(DateTime Start, DateTime End);

    private sealed record RawStop(
        int? LineId,
        string LineName,
        int? StationId,
        string StationCode,
        string StationName,
        DateTime Start,
        DateTime End,
        bool WholeLine,
        double BeatSeconds);

    public static OeeReport Calculate(CalculationInput input)
    {
        var measuredTo = input.AsOf < input.To ? input.AsOf : input.To;
        if (measuredTo <= input.From)
        {
            return new OeeReport { From = input.From, To = input.To };
        }

        var microMinSec = Math.Max(1, input.MicroStopMinSeconds);
        var microMaxSec = Math.Max(microMinSec + 1, input.MicroStopMaxSeconds);

        var stationMap = input.Stations.ToDictionary(s => s.StationId);
        var passes = input.Passes
            .Where(p => p.CompleteTime >= input.From && p.CompleteTime <= measuredTo)
            .OrderBy(p => p.CompleteTime)
            .ThenBy(p => p.Sequence)
            .ToList();

        var medianBeats = ComputeMedianBeatsSeconds(passes, microMaxSec);
        var rawStops = DetectStops(passes, stationMap, medianBeats, measuredTo, microMaxSec);
        var rawMicroIntervals = DetectMicroStopIntervals(passes, stationMap, microMinSec, microMaxSec);

        var downtimeEvents = BuildDowntimeEvents(
            rawStops,
            input.PlannedWindows,
            input.Overrides);

        var summary = ComputeWindowMetrics(
            input.From,
            measuredTo,
            passes,
            downtimeEvents,
            rawMicroIntervals,
            input.PlannedWindows,
            stationMap,
            medianBeats,
            input.RecipeCycleTimesSeconds,
            input.WorkOrders,
            input.Query);

        var byShift = BuildShiftBreakdowns(
            input,
            measuredTo,
            passes,
            downtimeEvents,
            rawMicroIntervals,
            stationMap,
            medianBeats);

        var byStation = BuildStationBreakdowns(
            input,
            measuredTo,
            passes,
            downtimeEvents,
            rawMicroIntervals,
            stationMap,
            medianBeats);

        var byWorkOrder = BuildWorkOrderBreakdowns(passes, input.WorkOrders, medianBeats);

        return new OeeReport
        {
            From = input.From,
            To = input.To,
            Summary = summary,
            ByShift = byShift,
            ByStation = byStation,
            ByWorkOrder = byWorkOrder,
            DowntimeEvents = downtimeEvents.OrderByDescending(e => e.StartTime).ToList()
        };
    }

    private static Dictionary<int, double> ComputeMedianBeatsSeconds(
        IReadOnlyList<OeePassObservation> passes,
        int stopThresholdSeconds)
    {
        var result = new Dictionary<int, double>();
        var capSeconds = Math.Max(stopThresholdSeconds * 5.0, 300.0);

        foreach (var group in passes.GroupBy(p => p.StationId))
        {
            var times = group.Select(p => p.CompleteTime).OrderBy(t => t).ToList();
            var deltas = new List<double>();
            for (var i = 1; i < times.Count; i++)
            {
                var sec = (times[i] - times[i - 1]).TotalSeconds;
                if (sec > 0.1 && sec <= capSeconds)
                {
                    deltas.Add(sec);
                }
            }

            if (deltas.Count > 0)
            {
                deltas.Sort();
                var mid = deltas.Count / 2;
                result[group.Key] = deltas.Count % 2 == 1
                    ? deltas[mid]
                    : (deltas[mid - 1] + deltas[mid]) / 2.0;
            }
        }

        return result;
    }

    private static List<RawStop> DetectStops(
        IReadOnlyList<OeePassObservation> passes,
        IReadOnlyDictionary<int, StationConfigInfo> stationMap,
        IReadOnlyDictionary<int, double> medianBeats,
        DateTime measuredTo,
        int stopThresholdSeconds)
    {
        var stops = new List<RawStop>();
        if (passes.Count == 0)
        {
            return stops;
        }

        var minStop = TimeSpan.FromSeconds(stopThresholdSeconds);

        foreach (var group in passes.GroupBy(p => p.StationId))
        {
            var list = group.OrderBy(p => p.CompleteTime).ToList();
            var beat = medianBeats.TryGetValue(group.Key, out var b) ? b : 10.0;
            var threshold = Math.Max(stopThresholdSeconds, beat * 3.0);
            stationMap.TryGetValue(group.Key, out var info);

            for (var i = 0; i < list.Count - 1; i++)
            {
                var gap = list[i + 1].CompleteTime - list[i].CompleteTime;
                if (gap >= minStop && gap.TotalSeconds >= threshold)
                {
                    stops.Add(new RawStop(
                        info?.LineId ?? list[i].LineId,
                        info?.LineName ?? $"产线 {list[i].LineId}",
                        group.Key,
                        info?.StationCode ?? list[i].StationCode,
                        info?.StationName ?? list[i].StationCode,
                        list[i].CompleteTime,
                        list[i + 1].CompleteTime,
                        WholeLine: false,
                        beat));
                }
            }

            var tailGap = measuredTo - list[^1].CompleteTime;
            if (tailGap >= minStop && tailGap.TotalSeconds >= threshold)
            {
                stops.Add(new RawStop(
                    info?.LineId ?? list[^1].LineId,
                    info?.LineName ?? $"产线 {list[^1].LineId}",
                    group.Key,
                    info?.StationCode ?? list[^1].StationCode,
                    info?.StationName ?? list[^1].StationCode,
                    list[^1].CompleteTime,
                    measuredTo,
                    WholeLine: false,
                    beat));
            }
        }

        return stops;
    }

    private static List<(int StationId, int LineId, DateTime Start, DateTime End)> DetectMicroStopIntervals(
        IReadOnlyList<OeePassObservation> passes,
        IReadOnlyDictionary<int, StationConfigInfo> stationMap,
        int microMinSec,
        int microMaxSec)
    {
        var results = new List<(int, int, DateTime, DateTime)>();
        foreach (var group in passes.GroupBy(p => p.StationId))
        {
            var list = group.OrderBy(p => p.CompleteTime).ToList();
            stationMap.TryGetValue(group.Key, out var info);
            var lineId = info?.LineId ?? list[0].LineId;

            for (var i = 0; i < list.Count - 1; i++)
            {
                var sec = (list[i + 1].CompleteTime - list[i].CompleteTime).TotalSeconds;
                if (sec >= microMinSec && sec < microMaxSec)
                {
                    results.Add((group.Key, lineId, list[i].CompleteTime, list[i + 1].CompleteTime));
                }
            }
        }

        return results;
    }

    private static List<DowntimeEventItem> BuildDowntimeEvents(
        IReadOnlyList<RawStop> rawStops,
        IReadOnlyList<PlannedWindow> plannedWindows,
        IReadOnlyDictionary<string, OverrideInfo> overrides)
    {
        var items = new List<DowntimeEventItem>();

        foreach (var stop in rawStops)
        {
            var eventKey = BuildEventKey(stop.LineId, stop.StationId, stop.Start, stop.End);
            var hasOverride = overrides.TryGetValue(eventKey, out var ov);

            var matchedPlanned = plannedWindows.FirstOrDefault(w =>
                MatchesScope(w, stop.LineId, stop.StationId)
                && w.StartLocal < stop.End
                && w.EndLocal > stop.Start);

            DowntimeCategory category;
            string reason;
            if (hasOverride && ov is not null)
            {
                category = ov.Category;
                reason = string.IsNullOrWhiteSpace(ov.Reason)
                    ? DowntimeCategoryRules.DisplayText(category)
                    : ov.Reason;
            }
            else if (matchedPlanned is not null)
            {
                category = DowntimeCategory.Planned;
                reason = string.IsNullOrWhiteSpace(matchedPlanned.Reason) ? matchedPlanned.Name : matchedPlanned.Reason;
            }
            else
            {
                category = DowntimeCategory.EquipmentFault;
                reason = "系统识别停机（未归因）";
            }

            var durationSec = (stop.End - stop.Start).TotalSeconds;
            var beat = stop.BeatSeconds > 0 ? stop.BeatSeconds : 10.0;
            var lost = (int)Math.Round(durationSec / beat, MidpointRounding.AwayFromZero);

            items.Add(new DowntimeEventItem
            {
                EventKey = eventKey,
                LineId = stop.LineId,
                LineName = stop.LineName,
                StationId = stop.StationId,
                StationCode = stop.StationCode,
                StationName = stop.StationName,
                StartTime = stop.Start,
                EndTime = stop.End,
                StartTimeUtc = stop.Start.Kind == DateTimeKind.Utc ? stop.Start : stop.Start.ToUniversalTime(),
                EndTimeUtc = stop.End.Kind == DateTimeKind.Utc ? stop.End : stop.End.ToUniversalTime(),
                DurationMinutes = Math.Round(durationSec / 60.0, 2),
                LostPieces = lost,
                WholeLine = stop.WholeLine,
                Category = category,
                IsManuallyAdjusted = hasOverride,
                Reason = reason,
                AdjustedBy = ov?.UpdatedBy,
                AdjustedAt = ov?.UpdatedAtLocal
            });
        }

        return items;
    }

    public static string BuildEventKey(int? lineId, int? stationId, DateTime startLocal, DateTime endLocal)
        => $"L{lineId?.ToString() ?? "0"}-S{stationId?.ToString() ?? "0"}-{startLocal:yyyyMMddHHmmss}-{endLocal:yyyyMMddHHmmss}";

    private static bool MatchesScope(PlannedWindow w, int? lineId, int? stationId)
    {
        if (w.StationId is int sid && stationId is int targetSid && sid != targetSid)
        {
            return false;
        }

        if (w.LineId is int lid && lineId is int targetLid && lid != targetLid)
        {
            return false;
        }

        return true;
    }

    private static OeeMetricsSummary ComputeWindowMetrics(
        DateTime from,
        DateTime to,
        IReadOnlyList<OeePassObservation> allPasses,
        IReadOnlyList<DowntimeEventItem> allDowntimes,
        IReadOnlyList<(int StationId, int LineId, DateTime Start, DateTime End)> allMicroIntervals,
        IReadOnlyList<PlannedWindow> plannedWindows,
        IReadOnlyDictionary<int, StationConfigInfo> stationMap,
        IReadOnlyDictionary<int, double> medianBeats,
        IReadOnlyDictionary<string, double> recipeCycleTimes,
        IReadOnlyList<WorkOrder> workOrders,
        OeeQuery query,
        int? overrideStationId = null)
    {
        var windowPasses = allPasses
            .Where(p => p.CompleteTime >= from && p.CompleteTime <= to
                && (overrideStationId is null || p.StationId == overrideStationId))
            .ToList();

        IReadOnlyList<OeePassObservation> outputPasses;
        if (overrideStationId is not null || query.StationId is not null)
        {
            outputPasses = windowPasses;
        }
        else
        {
            var lastStations = windowPasses.Where(p => p.IsLastStation).ToList();
            outputPasses = lastStations.Count > 0
                ? lastStations
                : windowPasses.GroupBy(p => p.SessionId).Select(g => g.OrderByDescending(x => x.Sequence).First()).ToList();
        }

        var totalCount = outputPasses.Count;
        var goodCount = outputPasses.Count(p => p.Judgement == Judgement.Ok);
        var ngCount = outputPasses.Count(p => p.Judgement == Judgement.Ng);
        var pendingCount = outputPasses.Count(p => p.Judgement == Judgement.None);
        var judged = goodCount + ngCount;
        var quality = judged == 0 ? 0.0 : (double)goodCount / judged;

        var scheduledSec = Math.Max(0.0, (to - from).TotalSeconds);

        var plannedIntervals = new List<Interval>();
        foreach (var pw in plannedWindows)
        {
            if (overrideStationId is int sid)
            {
                stationMap.TryGetValue(sid, out var st);
                if (!MatchesScope(pw, st?.LineId, sid))
                {
                    continue;
                }
            }
            else if (!MatchesScope(pw, query.LineId, query.StationId))
            {
                continue;
            }

            var s = pw.StartLocal > from ? pw.StartLocal : from;
            var e = pw.EndLocal < to ? pw.EndLocal : to;
            if (e > s)
            {
                plannedIntervals.Add(new Interval(s, e));
            }
        }

        var clippedDowntimes = new List<(DowntimeCategory Category, DateTime Start, DateTime End)>();
        foreach (var dt in allDowntimes)
        {
            if (overrideStationId is int sid && dt.StationId != sid)
            {
                continue;
            }

            var s = dt.StartTime > from ? dt.StartTime : from;
            var e = dt.EndTime < to ? dt.EndTime : to;
            if (e <= s)
            {
                continue;
            }

            clippedDowntimes.Add((dt.Category, s, e));
            if (dt.Category == DowntimeCategory.Planned)
            {
                plannedIntervals.Add(new Interval(s, e));
            }
        }

        var mergedPlanned = MergeIntervals(plannedIntervals);
        var plannedSec = Math.Min(scheduledSec, mergedPlanned.Sum(i => (i.End - i.Start).TotalSeconds));
        var plannedProdSec = Math.Max(0.0, scheduledSec - plannedSec);

        var unplannedRaw = clippedDowntimes
            .Where(d => d.Category != DowntimeCategory.Planned)
            .Select(d => new Interval(d.Start, d.End))
            .ToList();
        var unplannedMinusPlanned = SubtractIntervals(MergeIntervals(unplannedRaw), mergedPlanned);
        var unplannedSec = Math.Min(plannedProdSec, unplannedMinusPlanned.Sum(i => (i.End - i.Start).TotalSeconds));

        var faultRaw = clippedDowntimes
            .Where(d => d.Category == DowntimeCategory.EquipmentFault)
            .Select(d => new Interval(d.Start, d.End))
            .ToList();
        var faultMinusPlanned = SubtractIntervals(MergeIntervals(faultRaw), mergedPlanned);
        var faultSec = Math.Min(unplannedSec, faultMinusPlanned.Sum(i => (i.End - i.Start).TotalSeconds));

        var operatingSec = Math.Max(0.0, plannedProdSec - unplannedSec);
        var availability = plannedProdSec <= 0 ? 0.0 : Math.Clamp(operatingSec / plannedProdSec, 0.0, 1.0);

        var microFiltered = allMicroIntervals
            .Where(m => m.Start >= from && m.End <= to
                && (overrideStationId is null || m.StationId == overrideStationId)
                && !mergedPlanned.Any(p => p.Start < m.End && p.End > m.Start))
            .ToList();
        var microCount = microFiltered.Count;
        var microSec = microFiltered.Sum(m => (m.End - m.Start).TotalSeconds);

        var theoreticalCt = ResolveTheoreticalCycleTime(
            outputPasses, stationMap, medianBeats, recipeCycleTimes, overrideStationId ?? query.StationId);
        var actualCt = totalCount > 0 && operatingSec > 0
            ? operatingSec / totalCount
            : (overrideStationId is int osid && medianBeats.TryGetValue(osid, out var ob) ? ob : 0.0);

        var performance = operatingSec <= 0 || theoreticalCt <= 0 || totalCount == 0
            ? 0.0
            : Math.Clamp((theoreticalCt * totalCount) / operatingSec, 0.0, 1.0);

        var oee = availability * performance * quality;

        int? plannedQty = ResolvePlannedQuantity(workOrders, query);
        double? achievementRate = plannedQty is > 0
            ? (double)goodCount / plannedQty.Value
            : null;

        return new OeeMetricsSummary
        {
            Availability = availability,
            Performance = performance,
            Quality = quality,
            Oee = oee,
            ScheduledMinutes = Math.Round(scheduledSec / 60.0, 2),
            PlannedProductionMinutes = Math.Round(plannedProdSec / 60.0, 2),
            OperatingMinutes = Math.Round(operatingSec / 60.0, 2),
            PlannedDowntimeMinutes = Math.Round(plannedSec / 60.0, 2),
            UnplannedDowntimeMinutes = Math.Round(unplannedSec / 60.0, 2),
            EquipmentFaultMinutes = Math.Round(faultSec / 60.0, 2),
            MicroStopCount = microCount,
            MicroStopMinutes = Math.Round(microSec / 60.0, 2),
            TheoreticalCycleTimeSeconds = Math.Round(theoreticalCt, 2),
            ActualCycleTimeSeconds = Math.Round(actualCt, 2),
            TotalCount = totalCount,
            GoodCount = goodCount,
            NgCount = ngCount,
            PendingCount = pendingCount,
            WorkOrderPlannedQuantity = plannedQty,
            WorkOrderAchievementRate = achievementRate
        };
    }

    private static double ResolveTheoreticalCycleTime(
        IReadOnlyList<OeePassObservation> passes,
        IReadOnlyDictionary<int, StationConfigInfo> stationMap,
        IReadOnlyDictionary<int, double> medianBeats,
        IReadOnlyDictionary<string, double> recipeCycleTimes,
        int? stationId)
    {
        var dominantRecipe = passes
            .Where(p => !string.IsNullOrWhiteSpace(p.RecipeCode))
            .GroupBy(p => p.RecipeCode)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(dominantRecipe)
            && recipeCycleTimes.TryGetValue(dominantRecipe, out var recipeCt)
            && recipeCt > 0)
        {
            return recipeCt;
        }

        if (stationId is int sid && stationMap.TryGetValue(sid, out var st) && st.TheoreticalCycleTimeSeconds is > 0)
        {
            return st.TheoreticalCycleTimeSeconds.Value;
        }

        var configuredStations = stationMap.Values
            .Where(s => s.TheoreticalCycleTimeSeconds is > 0)
            .Select(s => s.TheoreticalCycleTimeSeconds!.Value)
            .ToList();
        if (configuredStations.Count > 0)
        {
            return configuredStations.Max();
        }

        if (stationId is int sid2 && medianBeats.TryGetValue(sid2, out var b))
        {
            return b;
        }

        return medianBeats.Count > 0 ? medianBeats.Values.Max() : 0.0;
    }

    private static int? ResolvePlannedQuantity(IReadOnlyList<WorkOrder> workOrders, OeeQuery query)
    {
        if (query.WorkOrderId is int wid)
        {
            return workOrders.FirstOrDefault(w => w.Id == wid)?.PlannedQuantity;
        }

        if (!string.IsNullOrWhiteSpace(query.WorkOrderCode))
        {
            return workOrders.FirstOrDefault(w =>
                string.Equals(w.Code, query.WorkOrderCode.Trim(), StringComparison.OrdinalIgnoreCase))?.PlannedQuantity;
        }

        var total = workOrders.Where(w => w.PlannedQuantity is > 0).Sum(w => w.PlannedQuantity!.Value);
        return total > 0 ? total : null;
    }

    private static List<OeeShiftBreakdown> BuildShiftBreakdowns(
        CalculationInput input,
        DateTime measuredTo,
        IReadOnlyList<OeePassObservation> passes,
        IReadOnlyList<DowntimeEventItem> downtimes,
        IReadOnlyList<(int StationId, int LineId, DateTime Start, DateTime End)> microIntervals,
        IReadOnlyDictionary<int, StationConfigInfo> stationMap,
        IReadOnlyDictionary<int, double> medianBeats)
    {
        ShiftWindow.Normalize(input.ShiftStartHour, input.ShiftLengthHours, out var hour, out var length);
        var rows = new List<OeeShiftBreakdown>();
        var cursor = ShiftWindow.Containing(input.From, hour, length).Start;

        while (cursor < measuredTo)
        {
            var shiftEnd = cursor.AddHours(length);
            var clipFrom = cursor > input.From ? cursor : input.From;
            var clipTo = shiftEnd < measuredTo ? shiftEnd : measuredTo;

            if (clipTo > clipFrom)
            {
                var metrics = ComputeWindowMetrics(
                    clipFrom,
                    clipTo,
                    passes,
                    downtimes,
                    microIntervals,
                    input.PlannedWindows,
                    stationMap,
                    medianBeats,
                    input.RecipeCycleTimesSeconds,
                    input.WorkOrders,
                    input.Query);

                rows.Add(new OeeShiftBreakdown
                {
                    ShiftStart = cursor,
                    ShiftEnd = shiftEnd,
                    ShiftLabel = new ShiftWindow(cursor, shiftEnd).Label,
                    Metrics = metrics
                });
            }

            cursor = shiftEnd;
        }

        return rows;
    }

    private static List<OeeStationBreakdown> BuildStationBreakdowns(
        CalculationInput input,
        DateTime measuredTo,
        IReadOnlyList<OeePassObservation> passes,
        IReadOnlyList<DowntimeEventItem> downtimes,
        IReadOnlyList<(int StationId, int LineId, DateTime Start, DateTime End)> microIntervals,
        IReadOnlyDictionary<int, StationConfigInfo> stationMap,
        IReadOnlyDictionary<int, double> medianBeats)
    {
        var rows = new List<OeeStationBreakdown>();
        foreach (var st in input.Stations.OrderBy(s => s.LineId).ThenBy(s => s.Sequence))
        {
            if (input.Query.LineId is int lid && st.LineId != lid)
            {
                continue;
            }

            if (input.Query.StationId is int sid && st.StationId != sid)
            {
                continue;
            }

            var metrics = ComputeWindowMetrics(
                input.From,
                measuredTo,
                passes,
                downtimes,
                microIntervals,
                input.PlannedWindows,
                stationMap,
                medianBeats,
                input.RecipeCycleTimesSeconds,
                input.WorkOrders,
                input.Query,
                overrideStationId: st.StationId);

            rows.Add(new OeeStationBreakdown
            {
                StationId = st.StationId,
                StationCode = st.StationCode,
                StationName = st.StationName,
                LineId = st.LineId,
                LineName = st.LineName,
                Metrics = metrics
            });
        }

        return rows;
    }

    private static List<OeeWorkOrderBreakdown> BuildWorkOrderBreakdowns(
        IReadOnlyList<OeePassObservation> passes,
        IReadOnlyList<WorkOrder> workOrders,
        IReadOnlyDictionary<int, double> medianBeats)
    {
        var rows = new List<OeeWorkOrderBreakdown>();
        var orderMap = workOrders.ToDictionary(w => w.Code, StringComparer.OrdinalIgnoreCase);

        var grouped = passes
            .Where(p => !string.IsNullOrWhiteSpace(p.WorkOrderCode))
            .GroupBy(p => p.WorkOrderCode!, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            orderMap.TryGetValue(group.Key, out var wo);
            var list = group.ToList();
            var lastPasses = list.Where(p => p.IsLastStation).ToList();
            var output = lastPasses.Count > 0
                ? lastPasses
                : list.GroupBy(p => p.SessionId).Select(g => g.OrderByDescending(x => x.Sequence).First()).ToList();

            var total = output.Count;
            var ok = output.Count(p => p.Judgement == Judgement.Ok);
            var ng = output.Count(p => p.Judgement == Judgement.Ng);
            var judged = ok + ng;
            var qualityRate = judged == 0 ? 0.0 : (double)ok / judged;
            double? achievement = wo?.PlannedQuantity is > 0 ? (double)ok / wo.PlannedQuantity.Value : null;

            var orderedTimes = output.Select(p => p.CompleteTime).OrderBy(t => t).ToList();
            var actualCt = orderedTimes.Count >= 2
                ? (orderedTimes[^1] - orderedTimes[0]).TotalSeconds / Math.Max(1, orderedTimes.Count - 1)
                : (medianBeats.Count > 0 ? medianBeats.Values.Max() : 0.0);

            rows.Add(new OeeWorkOrderBreakdown
            {
                WorkOrderId = wo?.Id ?? output[0].WorkOrderId,
                WorkOrderCode = wo?.Code ?? group.Key,
                Model = wo?.Model,
                RecipeCode = wo?.Recipe?.Code ?? output.Select(p => p.RecipeCode).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)),
                PlannedQuantity = wo?.PlannedQuantity,
                TotalCount = total,
                GoodCount = ok,
                NgCount = ng,
                AchievementRate = achievement,
                QualityRate = qualityRate,
                ActualCycleTimeSeconds = Math.Round(actualCt, 2)
            });
        }

        return rows.OrderByDescending(r => r.TotalCount).ToList();
    }

    private static List<Interval> MergeIntervals(IReadOnlyList<Interval> intervals)
    {
        if (intervals.Count == 0)
        {
            return [];
        }

        var sorted = intervals.Where(i => i.End > i.Start).OrderBy(i => i.Start).ToList();
        if (sorted.Count == 0)
        {
            return [];
        }

        var merged = new List<Interval> { sorted[0] };
        for (var i = 1; i < sorted.Count; i++)
        {
            var last = merged[^1];
            if (sorted[i].Start <= last.End)
            {
                merged[^1] = new Interval(last.Start, sorted[i].End > last.End ? sorted[i].End : last.End);
            }
            else
            {
                merged.Add(sorted[i]);
            }
        }

        return merged;
    }

    private static List<Interval> SubtractIntervals(IReadOnlyList<Interval> sources, IReadOnlyList<Interval> subtracts)
    {
        if (sources.Count == 0 || subtracts.Count == 0)
        {
            return sources.ToList();
        }

        var current = sources.ToList();
        foreach (var sub in subtracts)
        {
            var next = new List<Interval>();
            foreach (var src in current)
            {
                if (sub.End <= src.Start || sub.Start >= src.End)
                {
                    next.Add(src);
                    continue;
                }

                if (sub.Start > src.Start)
                {
                    next.Add(new Interval(src.Start, sub.Start));
                }

                if (sub.End < src.End)
                {
                    next.Add(new Interval(sub.End, src.End));
                }
            }

            current = next;
        }

        return current;
    }
}
