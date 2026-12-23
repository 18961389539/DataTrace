using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Traceability;

/// <summary>
/// 产品追溯纯规则：工站序列异常（跳站/漏站/重复过站）、首次与最终合格判定、
/// 返工次数/原因汇总、测试设备校准状态。不依赖数据库，便于单元测试。
/// </summary>
public static class ProductTraceAnalyzer
{
    /// <summary>
    /// 按给定工艺路线判定一次会话的工站覆盖情况。
    /// </summary>
    /// <remarks>
    /// 判定口径（四态）：
    /// <list type="bullet">
    /// <item><b>已过站</b>：该工站有且只有一次生产记录；</item>
    /// <item><b>待过站</b>：会话仍在进行中，该工站还没到（不能算漏站）；</item>
    /// <item><b>跳站</b>：后面的工站已经有生产记录，唯独它没有 —— 路线确实被跳过；</item>
    /// <item><b>漏站</b>：会话已结束，这条路线上的工站全程没有生产记录。</item>
    /// </list>
    /// 另有两类非异常状态：<b>正常返工</b>（同一工站二次过站，且有对应的返工/复测登记）与
    /// <b>路线外工站</b>（生产当时该工站还不在路线里，例如之后才新增或才启用）。
    /// 路线无法还原时既不判漏站也不判跳站，只给"无法确认"。
    /// </remarks>
    /// <param name="records">该会话的采集记录。</param>
    /// <param name="route">还原出来的工艺路线（不可信时由 IsHistorical 表明）。</param>
    /// <param name="sessionInProgress">会话是否仍在进行中（进行中的产品不能按漏站判）。</param>
    /// <param name="reworkStationCodes">已登记返工/复测的工站编码：这些工站的重复过站属正常返工。</param>
    /// <param name="monthKey">月库键（用于异常归属）。</param>
    /// <param name="sessionId">会话 Id（用于异常归属）。</param>
    public static TraceRouteAssessment AnalyzeRoute(
        IReadOnlyList<CollectRecord> records,
        TraceRouteResolution route,
        bool sessionInProgress,
        IReadOnlyCollection<string>? reworkStationCodes = null,
        string? monthKey = null,
        long? sessionId = null)
    {
        var anomalies = new List<TraceAnomaly>();
        var assessments = new List<TraceStationAssessment>();
        if (records.Count == 0)
        {
            return new TraceRouteAssessment(route, assessments, anomalies);
        }

        var visited = records
            .GroupBy(x => x.StationId)
            .ToDictionary(g => g.Key, g => g.Count());
        var reworkCodes = new HashSet<string>(
            reworkStationCodes ?? [],
            StringComparer.OrdinalIgnoreCase);
        var orderedRoute = route.Stations
            .OrderBy(x => x.Sequence)
            .ThenBy(x => x.Id)
            .ToList();
        var sequenceByStation = orderedRoute.ToDictionary(x => x.Id, x => x.Sequence);
        var maxVisitedSequence = records
            .Where(x => sequenceByStation.ContainsKey(x.StationId))
            .Select(x => sequenceByStation[x.StationId])
            .DefaultIfEmpty(int.MinValue)
            .Max();

        foreach (var station in orderedRoute)
        {
            var count = visited.TryGetValue(station.Id, out var visits) ? visits : 0;
            if (count > 0)
            {
                if (count > 1)
                {
                    if (reworkCodes.Contains(station.Code))
                    {
                        assessments.Add(new TraceStationAssessment(
                            station.Id, station.Code, station.Name, station.Sequence,
                            TraceStationStatus.Rework, count,
                            $"正常返工：{station.Code} {station.Name} 在同一会话内过站 {count} 次（已登记返工/复测）"));
                        continue;
                    }

                    anomalies.Add(new TraceAnomaly(
                        TraceAnomalyKind.DuplicateStation,
                        station.Code,
                        station.Name,
                        $"重复过站：{station.Code} {station.Name} 在同一会话内出现 {count} 条记录",
                        monthKey,
                        sessionId));
                }

                assessments.Add(new TraceStationAssessment(
                    station.Id, station.Code, station.Name, station.Sequence,
                    TraceStationStatus.Visited, count,
                    $"已过站：{station.Code} {station.Name}"));
                continue;
            }

            if (!route.CanJudgeCoverage)
            {
                assessments.Add(new TraceStationAssessment(
                    station.Id, station.Code, station.Name, station.Sequence,
                    TraceStationStatus.Unconfirmed, 0,
                    $"无法确认：{station.Code} {station.Name}（{route.Description}）"));
                continue;
            }

            if (maxVisitedSequence > station.Sequence)
            {
                anomalies.Add(new TraceAnomaly(
                    TraceAnomalyKind.SkippedStation,
                    station.Code,
                    station.Name,
                    $"跳站：{station.Code} {station.Name} 无记录，但后续工站已有生产记录",
                    monthKey,
                    sessionId));
                assessments.Add(new TraceStationAssessment(
                    station.Id, station.Code, station.Name, station.Sequence,
                    TraceStationStatus.Skipped, 0,
                    $"跳站：{station.Code} {station.Name} 无记录，但后续工站已有生产记录"));
                continue;
            }

            if (sessionInProgress)
            {
                assessments.Add(new TraceStationAssessment(
                    station.Id, station.Code, station.Name, station.Sequence,
                    TraceStationStatus.Pending, 0,
                    $"待过站：{station.Code} {station.Name}（会话进行中，尚未到达）"));
                continue;
            }

            anomalies.Add(new TraceAnomaly(
                TraceAnomalyKind.MissingStation,
                station.Code,
                station.Name,
                $"漏站：缺少 {station.Code} {station.Name} 的生产记录",
                monthKey,
                sessionId));
            assessments.Add(new TraceStationAssessment(
                station.Id, station.Code, station.Name, station.Sequence,
                TraceStationStatus.Missing, 0,
                $"漏站：缺少 {station.Code} {station.Name} 的生产记录"));
        }

        // 路线外工站：生产当时它还不在路线里（之后才新增或才启用），本身不算异常。
        foreach (var group in records
                     .Where(x => !sequenceByStation.ContainsKey(x.StationId))
                     .GroupBy(x => x.StationId))
        {
            var first = group.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id).First();
            if (!route.CanJudgeCoverage)
            {
                // 路线无法还原时当前配置不能代表生产当时的路线，不能把不在当前配置里的工站判成“路线外”。
                assessments.Add(new TraceStationAssessment(
                    first.StationId,
                    first.StationCode,
                    first.StationCode,
                    int.MaxValue,
                    TraceStationStatus.Unconfirmed,
                    group.Count(),
                    $"无法确认：{first.StationCode}（{route.Description}）"));
            }
            else
            {
                assessments.Add(new TraceStationAssessment(
                    first.StationId,
                    first.StationCode,
                    first.StationCode,
                    int.MaxValue,
                    TraceStationStatus.OutsideRoute,
                    group.Count(),
                    $"路线外工站：{first.StationCode}（生产当时的工艺路线里没有它）"));
            }

            if (group.Count() > 1)
            {
                anomalies.Add(new TraceAnomaly(
                    TraceAnomalyKind.DuplicateStation,
                    first.StationCode,
                    first.StationCode,
                    $"重复过站：{first.StationCode} 在同一会话内出现 {group.Count()} 条记录",
                    monthKey,
                    sessionId));
            }
        }

        return new TraceRouteAssessment(route, assessments, anomalies);
    }

    /// <summary>
    /// 检测一次生产会话（一组记录）相对当前工艺路线的序列异常：
    /// 缺站且后续工站已有记录 = 跳站；路线内无记录 = 漏站；同站多条记录 = 重复过站。
    /// </summary>
    /// <remarks>
    /// 历史保留入口：这里的路线由调用方给定且视为可信。需要区分待过站/正常返工/无法确认的场合，
    /// 请改用 <see cref="AnalyzeRoute"/>。
    /// </remarks>
    public static IReadOnlyList<TraceAnomaly> DetectStationAnomalies(
        IReadOnlyList<CollectRecord> records,
        IReadOnlyList<TraceRouteStation> route,
        string? monthKey = null,
        long? sessionId = null)
    {
        var resolution = new TraceRouteResolution(
            route,
            TraceRouteBasis.CurrentConfiguration,
            null,
            IsHistorical: true,
            "按调用方给定的工艺路线判定");
        return AnalyzeRoute(records, resolution, sessionInProgress: false, monthKey: monthKey, sessionId: sessionId).Anomalies;
    }

    /// <summary>首次合格结果与最终合格结果（含返工/复测登记影响）。</summary>
    public static ProductJudgementSummary SummarizeJudgement(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyList<ProductReworkRecord> reworkRecords)
    {
        var orderedTraces = traces
            .OrderBy(x => x.Session?.StartTime ?? x.Records.Min(r => r.TriggerTime))
            .ThenBy(x => x.SessionId ?? 0)
            .ToList();

        var firstPass = orderedTraces.Count == 0
            ? Judgement.None
            : ResolveSessionJudgement(orderedTraces[0].Session, orderedTraces[0].Records);
        var final = orderedTraces.Count == 0
            ? Judgement.None
            : ResolveSessionJudgement(orderedTraces[^1].Session, orderedTraces[^1].Records);

        var reworkCount = reworkRecords.Count(x => x.Kind == ProductReworkKind.Rework);
        var retestCount = reworkRecords.Count(x => x.Kind == ProductReworkKind.Retest);
        var reasons = reworkRecords
            .Where(x => x.Kind == ProductReworkKind.Rework && !string.IsNullOrWhiteSpace(x.Reason))
            .Select(x => x.Reason.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var latestRework = reworkRecords
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .FirstOrDefault();
        var latestTraceTime = orderedTraces.Count == 0
            ? (DateTime?)null
            : orderedTraces[^1].Session?.EndTime
              ?? orderedTraces[^1].Session?.StartTime
              ?? orderedTraces[^1].Records.Max(r => r.CompleteTime == default ? r.TriggerTime : r.CompleteTime);

        if (latestRework is not null && (latestTraceTime is null || latestRework.OccurredAt >= latestTraceTime))
        {
            final = latestRework.Result switch
            {
                ProductReworkResult.Ok => Judgement.Ok,
                ProductReworkResult.Ng => Judgement.Ng,
                _ => Judgement.None
            };
        }

        var explanation = BuildJudgementExplanation(firstPass, final, reworkCount, retestCount, reasons);
        return new ProductJudgementSummary(firstPass, final, reworkCount, retestCount, reasons, explanation);
    }

    /// <summary>
    /// 构建完整判定变化历史：生产首次判定 + 每次返工/复测登记（按实际发生时间排序）。
    /// 登记时间与发生时间分开记录，补录不会因为登记得更晚而改写判定顺序。
    /// </summary>
    public static IReadOnlyList<ProductJudgementHistoryItem> BuildJudgementHistory(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyList<ProductReworkRecord> reworkRecords)
    {
        var items = new List<ProductJudgementHistoryItem>();
        var orderedTraces = traces
            .OrderBy(x => x.Session?.StartTime ?? x.Records.Min(r => r.TriggerTime))
            .ThenBy(x => x.SessionId ?? 0)
            .ToList();
        if (orderedTraces.Count > 0)
        {
            var first = orderedTraces[0];
            var firstJudgement = ResolveSessionJudgement(first.Session, first.Records);
            var firstTime = first.Session?.StartTime
                            ?? first.Records.Min(r => r.TriggerTime);
            var firstEnd = first.Session?.EndTime
                           ?? first.Records.Max(r => r.CompleteTime == default ? r.TriggerTime : r.CompleteTime);
            items.Add(new ProductJudgementHistoryItem(
                firstTime,
                firstEnd,
                "生产判定",
                Judgement.None,
                firstJudgement,
                $"首次生产判定 {DisplayJudgement(firstJudgement)}",
                "",
                first.Records.FirstOrDefault()?.StationCode ?? "",
                first.SessionId,
                first.MonthKey,
                first.Records.FirstOrDefault()?.Id,
                null));
        }

        var orderedReworks = reworkRecords
            .OrderBy(x => x.OccurredAt)
            .ThenBy(x => x.Id)
            .ToList();
        for (var index = 0; index < orderedReworks.Count; index++)
        {
            var record = orderedReworks[index];
            var before = SummarizeJudgement(orderedTraces, orderedReworks.Take(index).ToList()).Final;
            var after = SummarizeJudgement(orderedTraces, orderedReworks.Take(index + 1).ToList()).Final;
            var kindText = record.Kind == ProductReworkKind.Retest ? "复测补录" : "返工补录";
            items.Add(new ProductJudgementHistoryItem(
                record.OccurredAt,
                record.RegisteredAt,
                kindText,
                before,
                after,
                string.IsNullOrWhiteSpace(record.Reason)
                    ? $"{ReworkKindText(record.Kind)} · {ReworkResultText(record.Result)}"
                    : $"{ReworkKindText(record.Kind)} · {ReworkResultText(record.Result)} · {record.Reason}",
                record.Operator,
                string.IsNullOrWhiteSpace(record.StationCode) ? null : record.StationCode,
                record.SessionId,
                record.CollectMonthKey,
                record.CollectRecordId,
                record.Id));
        }

        return items
            .OrderBy(item => item.OccurredAt)
            .ThenBy(item => item.ReworkRecordId ?? 0)
            .ToList();
    }

    /// <summary>单次会话判定：流程异常/任意 NG 记录判 NG，否则优先会话判定，再取最后一条有判定的记录。</summary>
    public static Judgement ResolveSessionJudgement(
        PalletSession? session,
        IReadOnlyList<CollectRecord> records)
    {
        if (session?.Status == SessionStatus.Abnormal
            || records.Any(x => x.ResultCode == ResultCodes.ProcessAbnormal))
        {
            return Judgement.Ng;
        }

        if (session is { Judgement: Judgement.Ok or Judgement.Ng })
        {
            return session.Judgement;
        }

        if (records.Any(x => x.Judgement == Judgement.Ng))
        {
            return Judgement.Ng;
        }

        var judged = records
            .OrderBy(x => x.TriggerTime)
            .ThenBy(x => x.Id)
            .LastOrDefault(x => x.Judgement != Judgement.None);
        return judged?.Judgement ?? session?.Judgement ?? Judgement.None;
    }

    /// <summary>按参考日期计算测试设备校准状态。</summary>
    public static (EquipmentCalibrationStatus Status, int? DaysUntilDue) EvaluateCalibration(
        TestEquipment equipment,
        DateTime asOf,
        int warningDays = 30)
    {
        if (equipment.CalibrationDate is null && equipment.NextCalibrationDueAt is null)
        {
            return (EquipmentCalibrationStatus.NotCalibrated, null);
        }

        if (equipment.NextCalibrationDueAt is not { } due)
        {
            return (EquipmentCalibrationStatus.Valid, null);
        }

        var days = (int)Math.Floor((due.Date - asOf.Date).TotalDays);
        if (days < 0)
        {
            return (EquipmentCalibrationStatus.Expired, days);
        }

        return days <= warningDays
            ? (EquipmentCalibrationStatus.ExpiringSoon, days)
            : (EquipmentCalibrationStatus.Valid, days);
    }

    private static string BuildJudgementExplanation(
        Judgement firstPass,
        Judgement final,
        int reworkCount,
        int retestCount,
        IReadOnlyList<string> reasons)
    {
        var first = DisplayJudgement(firstPass);
        var last = DisplayJudgement(final);
        if (reworkCount == 0 && retestCount == 0)
        {
            return $"无返工/复测登记；首次判定 {first}，最终判定 {last}";
        }

        var parts = new List<string>
        {
            $"首次判定 {first}",
            $"返工 {reworkCount} 次"
        };
        if (retestCount > 0)
        {
            parts.Add($"复测 {retestCount} 次");
        }

        if (reasons.Count > 0)
        {
            parts.Add($"返工原因：{string.Join("；", reasons)}");
        }

        parts.Add($"最终判定 {last}");
        return string.Join("；", parts);
    }

    private static string DisplayJudgement(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "OK",
        Judgement.Ng => "NG",
        _ => "未判定"
    };

    private static string ReworkKindText(ProductReworkKind kind) => kind == ProductReworkKind.Retest ? "复测" : "返工";

    private static string ReworkResultText(ProductReworkResult result) => result switch
    {
        ProductReworkResult.Ok => "OK",
        ProductReworkResult.Ng => "NG",
        _ => "待复测"
    };
}
