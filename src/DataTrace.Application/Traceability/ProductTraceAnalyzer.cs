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
    /// 检测一次生产会话（一组记录）相对当前工艺路线的序列异常：
    /// 缺站且后续工站已有记录 = 跳站；路线内无记录 = 漏站；同站多条记录 = 重复过站。
    /// </summary>
    public static IReadOnlyList<TraceAnomaly> DetectStationAnomalies(
        IReadOnlyList<CollectRecord> records,
        IReadOnlyList<TraceRouteStation> route,
        string? monthKey = null,
        long? sessionId = null)
    {
        if (records.Count == 0 || route.Count == 0)
        {
            return [];
        }

        var anomalies = new List<TraceAnomaly>();
        var orderedRoute = route.OrderBy(x => x.Sequence).ThenBy(x => x.Id).ToList();
        var sequenceByStation = orderedRoute.ToDictionary(x => x.Id, x => x.Sequence);
        var visited = records
            .GroupBy(x => x.StationId)
            .ToDictionary(g => g.Key, g => g.Count());
        var maxVisitedSequence = records
            .Where(x => sequenceByStation.ContainsKey(x.StationId))
            .Select(x => sequenceByStation[x.StationId])
            .DefaultIfEmpty(int.MinValue)
            .Max();

        foreach (var station in orderedRoute)
        {
            if (!visited.TryGetValue(station.Id, out var count))
            {
                var hasLaterRecord = maxVisitedSequence > station.Sequence;
                anomalies.Add(new TraceAnomaly(
                    hasLaterRecord ? TraceAnomalyKind.SkippedStation : TraceAnomalyKind.MissingStation,
                    station.Code,
                    station.Name,
                    hasLaterRecord
                        ? $"跳站：{station.Code} {station.Name} 无记录，但后续工站已有生产记录"
                        : $"漏站：缺少 {station.Code} {station.Name} 的生产记录",
                    monthKey,
                    sessionId));
                continue;
            }

            if (count > 1)
            {
                anomalies.Add(new TraceAnomaly(
                    TraceAnomalyKind.DuplicateStation,
                    station.Code,
                    station.Name,
                    $"重复过站：{station.Code} {station.Name} 在同一会话内出现 {count} 条记录",
                    monthKey,
                    sessionId));
            }
        }

        // 路线外工站也可能重复过站；没有配置路线名时用记录里的工站编码。
        foreach (var group in records
                     .Where(x => !sequenceByStation.ContainsKey(x.StationId))
                     .GroupBy(x => x.StationId)
                     .Where(g => g.Count() > 1))
        {
            var first = group.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id).First();
            anomalies.Add(new TraceAnomaly(
                TraceAnomalyKind.DuplicateStation,
                first.StationCode,
                first.StationCode,
                $"重复过站：{first.StationCode} 在同一会话内出现 {group.Count()} 条记录",
                monthKey,
                sessionId));
        }

        return anomalies;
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
}
