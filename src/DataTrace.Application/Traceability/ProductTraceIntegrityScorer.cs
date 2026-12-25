using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Traceability;

/// <summary>
/// 追溯链数据完整性量化评分器：
/// 从工序完成度、判定覆盖度、重复采集/断链/重复绑定、关联文件完整度与 MES 同步状态五个维度计算 0-100 分，
/// 并给出“最终 OK 覆盖了哪些检查”的可读说明与可定位到具体事件的缺口清单。
/// </summary>
public static class ProductTraceIntegrityScorer
{
    public static ProductTraceIntegrityScore Evaluate(ProductDigitalDossier dossier)
    {
        ArgumentNullException.ThrowIfNull(dossier);

        var issues = new List<TraceIntegrityIssue>();

        // 1. 工序完成度（35 分）
        var routeStations = dossier.SessionRoutes
            .SelectMany(r => r.Stations)
            .GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var missingStations = new List<string>();
        int expectedStationCount;
        int completedStationCount;
        if (routeStations.Count > 0)
        {
            expectedStationCount = routeStations.Count;
            completedStationCount = routeStations.Count(s =>
                s.Status is TraceStationStatus.Visited or TraceStationStatus.Rework or TraceStationStatus.OutsideRoute);

            foreach (var route in dossier.SessionRoutes)
            {
                foreach (var st in route.Stations.Where(s => s.Status is TraceStationStatus.Missing or TraceStationStatus.Skipped))
                {
                    if (!missingStations.Contains(st.Code, StringComparer.OrdinalIgnoreCase))
                    {
                        missingStations.Add(st.Code);
                    }

                    issues.Add(new TraceIntegrityIssue(
                        "缺失工站",
                        "Error",
                        st.Code,
                        st.Description,
                        route.MonthKey,
                        route.SessionId));
                }

                if (!route.RouteConfirmed)
                {
                    issues.Add(new TraceIntegrityIssue(
                        "路线未确认",
                        "Warning",
                        "—",
                        $"会话 {route.SessionId} 历史工艺路线无法完全还原（{route.RouteSourceText}）",
                        route.MonthKey,
                        route.SessionId));
                }
            }
        }
        else
        {
            var distinctStations = dossier.StationHistory
                .Select(h => h.StationCode)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            expectedStationCount = distinctStations.Count;
            completedStationCount = distinctStations.Count;
        }

        var routeCompletionRate = expectedStationCount == 0
            ? (dossier.StationHistory.Count > 0 ? 1.0 : 0.0)
            : Math.Clamp((double)completedStationCount / expectedStationCount, 0.0, 1.0);
        var routeScore = routeCompletionRate * 35.0;

        // 2. 判定覆盖度：已参与判定工站 vs 仅采集未判定工站（20 分）
        var stationGroups = dossier.StationHistory
            .Where(h => !string.IsNullOrWhiteSpace(h.StationCode))
            .GroupBy(h => h.StationCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var judgedStationCodes = new List<string>();
        var collectOnlyStationCodes = new List<string>();
        foreach (var group in stationGroups)
        {
            if (group.Any(h => h.Judgement != Judgement.None))
            {
                judgedStationCodes.Add(group.Key);
            }
            else
            {
                collectOnlyStationCodes.Add(group.Key);
                var sample = group.OrderByDescending(h => h.TriggerTime).First();
                issues.Add(new TraceIntegrityIssue(
                    "仅采集未判定",
                    "Warning",
                    group.Key,
                    $"工站 {group.Key} 有采集记录但未产生质量判定（Judgement=None），未纳入最终 OK/NG 检查范围",
                    sample.MonthKey,
                    sample.SessionId,
                    sample.RecordId));
            }
        }

        var totalVisitedStations = stationGroups.Count;
        var judgementScore = totalVisitedStations == 0
            ? 0.0
            : 20.0 * ((double)judgedStationCodes.Count / totalVisitedStations);

        // 3. 重复采集、断链与重复绑定（15 分）
        var duplicateStations = new List<string>();
        foreach (var anomaly in dossier.Anomalies.Where(a => a.Kind == TraceAnomalyKind.DuplicateStation))
        {
            if (!duplicateStations.Contains(anomaly.StationCode, StringComparer.OrdinalIgnoreCase))
            {
                duplicateStations.Add(anomaly.StationCode);
            }

            var matchingRecord = dossier.StationHistory
                .FirstOrDefault(h => string.Equals(h.StationCode, anomaly.StationCode, StringComparison.OrdinalIgnoreCase)
                                     && (anomaly.SessionId is null || h.SessionId == anomaly.SessionId));
            issues.Add(new TraceIntegrityIssue(
                "重复采集",
                "Warning",
                anomaly.StationCode,
                anomaly.Description,
                anomaly.MonthKey ?? matchingRecord?.MonthKey,
                anomaly.SessionId ?? matchingRecord?.SessionId,
                matchingRecord?.RecordId));
        }

        // 断链与重复绑定检查（定位到具体绑定事件与采集记录）
        var visitedCodeSet = dossier.StationHistory
            .Select(h => h.StationCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chainAnomalies = 0;

        foreach (var binding in dossier.Genealogy)
        {
            if (string.IsNullOrWhiteSpace(binding.ComponentSerialNo) && string.IsNullOrWhiteSpace(binding.ComponentBatchNo))
            {
                chainAnomalies++;
                issues.Add(new TraceIntegrityIssue(
                    "断链",
                    "Error",
                    binding.StationCode,
                    $"绑定记录 #{binding.Id}（{binding.ComponentName}）缺少零部件序列号与批次号，无法向下游追溯",
                    binding.MonthKey,
                    null,
                    binding.CollectRecordId,
                    binding.Id,
                    binding.EventIdentity));
            }

            if (!string.IsNullOrWhiteSpace(binding.StationCode) && visitedCodeSet.Count > 0 && !visitedCodeSet.Contains(binding.StationCode))
            {
                chainAnomalies++;
                issues.Add(new TraceIntegrityIssue(
                    "断链",
                    "Warning",
                    binding.StationCode,
                    $"绑定记录 #{binding.Id}（工站 {binding.StationCode}）未匹配到对应的采集过站事件",
                    binding.MonthKey,
                    null,
                    binding.CollectRecordId,
                    binding.Id,
                    binding.EventIdentity));
            }
        }

        // 重复绑定：同一产品上相同零部件序列号或相同物料号存在多条有效绑定
        foreach (var dup in dossier.Genealogy
                     .Where(g => g.IsActive && !string.IsNullOrWhiteSpace(g.ComponentSerialNo))
                     .GroupBy(g => g.ComponentSerialNo, StringComparer.OrdinalIgnoreCase)
                     .Where(g => g.Count() > 1))
        {
            chainAnomalies++;
            var latest = dup.OrderByDescending(x => x.BoundAt).First();
            issues.Add(new TraceIntegrityIssue(
                "重复绑定",
                "Error",
                latest.StationCode,
                $"零部件序列号 {dup.Key} 在该产品上存在 {dup.Count()} 条有效绑定记录（绑定事件 #{latest.Id}）",
                latest.MonthKey,
                null,
                latest.CollectRecordId,
                latest.Id,
                latest.EventIdentity));
        }

        var integrityPenalty = duplicateStations.Count * 5.0 + chainAnomalies * 5.0;
        var chainScore = Math.Max(0.0, 15.0 - integrityPenalty);

        // 4. 关联文件完整度（15 分）
        var expectedCurves = dossier.StationHistory.Sum(h => Math.Max(0, h.CurveCount));
        var actualCurves = dossier.Curves.Count(c => !string.IsNullOrWhiteSpace(c.RelativePath) && c.FileSize > 0);
        var invalidAttachments = dossier.Attachments.Count(a => string.IsNullOrWhiteSpace(a.Path) || a.FileSize <= 0);
        var validAttachments = dossier.Attachments.Count - invalidAttachments;

        var expectedFiles = Math.Max(expectedCurves, dossier.Curves.Count) + dossier.Attachments.Count;
        var actualFiles = actualCurves + validAttachments;
        var attachmentRate = expectedFiles == 0 ? 1.0 : Math.Clamp((double)actualFiles / expectedFiles, 0.0, 1.0);
        var attachmentScore = attachmentRate * 15.0;

        if (expectedCurves > actualCurves)
        {
            var missingCurveStation = dossier.StationHistory.FirstOrDefault(h => h.CurveCount > 0);
            issues.Add(new TraceIntegrityIssue(
                "关联文件缺失",
                "Warning",
                missingCurveStation?.StationCode ?? "—",
                $"应有 {expectedCurves} 份波形曲线文件，实际有效 {actualCurves} 份（可能文件丢失或为空）",
                missingCurveStation?.MonthKey,
                missingCurveStation?.SessionId,
                missingCurveStation?.RecordId));
        }

        if (invalidAttachments > 0)
        {
            var badAtt = dossier.Attachments.First(a => string.IsNullOrWhiteSpace(a.Path) || a.FileSize <= 0);
            issues.Add(new TraceIntegrityIssue(
                "关联文件缺失",
                "Warning",
                badAtt.StationCode,
                $"存在 {invalidAttachments} 个无效或空文件附件（如 {badAtt.Kind}: {badAtt.Path}）",
                badAtt.MonthKey,
                null,
                badAtt.RecordId));
        }

        // 5. MES 同步状态（15 分）
        var mesTotal = dossier.MesUploads.Count;
        var mesSucceeded = dossier.MesUploads.Count(m => m.Status == MesOutboxStatus.Sent);
        var mesFailed = dossier.MesUploads.Count(m =>
            m.Status is MesOutboxStatus.DeadLetter or MesOutboxStatus.RetryWaiting);
        var mesPending = dossier.MesUploads.Count(m =>
            m.Status is MesOutboxStatus.Pending or MesOutboxStatus.Sending);

        string mesSyncStatus;
        double mesScore;
        if (mesTotal == 0)
        {
            mesSyncStatus = "无 MES 记录";
            mesScore = 15.0;
        }
        else if (mesFailed > 0)
        {
            mesSyncStatus = $"存在同步失败（成功 {mesSucceeded}/{mesTotal}，失败 {mesFailed}）";
            mesScore = 15.0 * ((double)mesSucceeded / mesTotal);
            var failedItem = dossier.MesUploads.First(m =>
                m.Status is MesOutboxStatus.DeadLetter or MesOutboxStatus.RetryWaiting);
            issues.Add(new TraceIntegrityIssue(
                "MES未同步",
                "Error",
                failedItem.StationCode,
                $"MES 同步失败：{failedItem.LastError ?? failedItem.StatusText}（出站 #{failedItem.Id}）",
                failedItem.MonthKey,
                failedItem.SessionId,
                null,
                null,
                failedItem.EventId));
        }
        else if (mesPending > 0)
        {
            mesSyncStatus = $"部分待同步（成功 {mesSucceeded}/{mesTotal}，待同步 {mesPending}）";
            mesScore = 15.0 * ((double)mesSucceeded / mesTotal);
            var pendingItem = dossier.MesUploads.First(m => m.Status is MesOutboxStatus.Pending or MesOutboxStatus.Sending);
            issues.Add(new TraceIntegrityIssue(
                "MES未同步",
                "Warning",
                pendingItem.StationCode,
                $"MES 尚有 {mesPending} 条记录待同步（出站 #{pendingItem.Id}）",
                pendingItem.MonthKey,
                pendingItem.SessionId,
                null,
                null,
                pendingItem.EventId));
        }
        else
        {
            mesSyncStatus = $"全部已同步（{mesSucceeded}/{mesTotal}）";
            mesScore = 15.0;
        }

        var overall = (int)Math.Round(routeScore + judgementScore + chainScore + attachmentScore + mesScore, MidpointRounding.AwayFromZero);
        overall = Math.Clamp(overall, 0, 100);
        var grade = overall switch
        {
            >= 90 => "A · 完整",
            >= 75 => "B · 较完整",
            >= 60 => "C · 存在缺口",
            _ => "D · 严重缺失"
        };

        var finalText = dossier.BasicInfo.Judgement.Final switch
        {
            Judgement.Ok => "最终 OK",
            Judgement.Ng => "最终 NG",
            _ => "最终未判定"
        };
        var coverageStatement =
            $"{finalText} 覆盖 {completedStationCount}/{Math.Max(expectedStationCount, completedStationCount)} 道工序、" +
            $"{judgedStationCodes.Count} 个已判定工站（{(judgedStationCodes.Count == 0 ? "无" : string.Join("、", judgedStationCodes))}），" +
            $"{collectOnlyStationCodes.Count} 个仅采集未判定工站，" +
            $"关联文件完整度 {attachmentRate:P0}，MES 状态：{mesSyncStatus}。";

        return new ProductTraceIntegrityScore(
            overall,
            grade,
            coverageStatement,
            expectedStationCount,
            completedStationCount,
            routeCompletionRate,
            judgedStationCodes.Count,
            judgedStationCodes,
            collectOnlyStationCodes.Count,
            collectOnlyStationCodes,
            missingStations,
            duplicateStations,
            dossier.BasicInfo.Judgement.ReworkCount,
            expectedFiles,
            actualFiles,
            attachmentRate,
            mesSyncStatus,
            mesTotal,
            mesSucceeded,
            mesFailed,
            mesPending,
            issues);
    }
}
