using System.Globalization;
using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Application.Reporting;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 交接班内容采集器：产量/计划取报表与工单，未解除报警与待上传 MES 取配置库，
/// 重点异常综合班次内报警、趋势预测预警、不良原因线索与未关闭质量异常，自动生成交接建议。
/// 只读，不修改任何原始记录、报警、配置或质量异常单。
/// </summary>
public sealed class ShiftHandoverContentGenerator : IShiftHandoverContentGenerator
{
    private readonly IReportService _reports;
    private readonly IDefectCauseAnalysisService _defects;
    private readonly ITrendPredictionService _trends;
    private readonly IDbContextFactory<ConfigDbContext> _factory;

    public ShiftHandoverContentGenerator(
        IReportService reports,
        IDefectCauseAnalysisService defects,
        ITrendPredictionService trends,
        IDbContextFactory<ConfigDbContext> factory)
    {
        _reports = reports ?? throw new ArgumentNullException(nameof(reports));
        _defects = defects ?? throw new ArgumentNullException(nameof(defects));
        _trends = trends ?? throw new ArgumentNullException(nameof(trends));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public async Task<GeneratedShiftHandoverContent> GenerateAsync(
        DateTime shiftStart,
        DateTime shiftEnd,
        DateTime now,
        CancellationToken cancellationToken = default)
    {
        if (shiftEnd <= shiftStart)
        {
            throw new ArgumentException("班次结束时间必须晚于开始时间", nameof(shiftEnd));
        }

        var windowEnd = now < shiftEnd ? now : shiftEnd;
        if (windowEnd <= shiftStart)
        {
            windowEnd = shiftEnd;
        }

        var analysisNotes = new List<string>();
        var anomalies = new List<ShiftHandoverAnomalyDraft>();
        var autoItems = new List<ShiftHandoverItemDraft>();

        var pieceYield = await _reports.GetPieceYieldAsync(shiftStart, shiftEnd, null, null, cancellationToken)
            .ConfigureAwait(false);
        var shiftRow = pieceYield.ByShift.FirstOrDefault(row => row.Day == shiftStart)
                       ?? pieceYield.ByShift.FirstOrDefault();
        var good = shiftRow?.Ok ?? 0;
        var defect = shiftRow?.Ng ?? 0;
        var actual = good + defect;

        List<Station> stations;
        List<ShiftHandoverAnomalyDraft> alarmAnomalies;
        int planned;
        int unresolvedAlarms;
        int pendingMes;
        List<QualityIncident> openIncidents;

        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            stations = await db.Stations.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var stationById = stations.ToDictionary(station => station.Id);
            var orders = await db.WorkOrders.AsNoTracking()
                .Where(order => order.Status != WorkOrderStatus.Cancelled && order.PlannedQuantity != null)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            planned = orders
                .Where(order => Overlaps(order, shiftStart, shiftEnd))
                .Sum(order => order.PlannedQuantity ?? 0);

            unresolvedAlarms = await db.AlarmIncidents.AsNoTracking()
                .CountAsync(
                    alarm => alarm.RaisedAt <= now && alarm.ClearedAt == null && alarm.ClosedAt == null,
                    cancellationToken)
                .ConfigureAwait(false);
            pendingMes = await db.MesOutbox.AsNoTracking()
                .CountAsync(
                    item => item.Status == MesOutboxStatus.Pending
                            || item.Status == MesOutboxStatus.Sending
                            || item.Status == MesOutboxStatus.RetryWaiting
                            || item.Status == MesOutboxStatus.DeadLetter,
                    cancellationToken)
                .ConfigureAwait(false);

            var shiftAlarms = await db.AlarmIncidents.AsNoTracking()
                .Where(alarm => alarm.RaisedAt >= shiftStart && alarm.RaisedAt < windowEnd)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            alarmAnomalies = BuildAlarmAnomalies(shiftAlarms, stationById, autoItems);

            openIncidents = await db.QualityIncidents.AsNoTracking()
                .Where(incident => incident.Status != QualityIncidentStatus.Closed
                                   && incident.CreatedAt <= windowEnd
                                   && incident.UpdatedAt >= shiftStart)
                .OrderByDescending(incident => incident.Severity)
                .ThenByDescending(incident => incident.UpdatedAt)
                .Take(2)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        anomalies.AddRange(alarmAnomalies);
        if (unresolvedAlarms > 0 && alarmAnomalies.Count == 0)
        {
            autoItems.Add(new ShiftHandoverItemDraft(
                $"接手并处理未解除报警（{unresolvedAlarms} 条），确认恢复后关闭",
                "/alarms",
                "查看报警中心",
                "alarm:unresolved"));
        }

        foreach (var incident in openIncidents)
        {
            var link = $"/quality/incidents/{incident.Id}";
            anomalies.Add(new ShiftHandoverAnomalyDraft(
                ShiftHandoverAnomalyKind.QualityIncident,
                $"质量异常单 {incident.IncidentNumber} 待关闭",
                $"{incident.Title}（状态 {QualityIncidentStatusText(incident.Status)}，负责人 {incident.Owner ?? "未指派"}）",
                link,
                "查看质量异常单",
                85));
            autoItems.Add(new ShiftHandoverItemDraft(
                $"跟踪质量异常单 {incident.IncidentNumber} 关闭并复核措施",
                link,
                "查看质量异常单",
                $"incident:{incident.Id}"));
        }

        if (windowEnd > shiftStart)
        {
            try
            {
                var trendReport = await _trends.AnalyzeAsync(
                        new TrendPredictionRequest
                        {
                            From = shiftStart,
                            To = windowEnd,
                            BucketMinutes = 60,
                            MaxBuckets = 240
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                foreach (var result in trendReport.Warnings
                             .OrderByDescending(item => item.AlertLevel)
                             .ThenBy(item => item.Forecast.HoursToLimit ?? double.MaxValue)
                             .Take(2))
                {
                    var direction = result.Direction switch
                    {
                        TrendDirection.Rising => "均值持续上升",
                        TrendDirection.Falling => "均值持续下降",
                        _ => "出现趋势预警"
                    };
                    var title = BuildTagTitle(result.StationCode, result.TagName) + direction;
                    anomalies.Add(new ShiftHandoverAnomalyDraft(
                        ShiftHandoverAnomalyKind.Trend,
                        title,
                        result.AlertMessage,
                        "/quality/trend-prediction",
                        "查看趋势预测",
                        result.AlertLevel == TrendAlertLevel.Critical ? 96 : 88));
                    autoItems.Add(new ShiftHandoverItemDraft(
                        $"{BuildTagTitle(result.StationCode, result.TagName)} 趋势核查：{result.Recommendation}",
                        "/quality/trend-prediction",
                        "查看趋势预测",
                        $"trend:{result.TagId}"));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                analysisNotes.Add("趋势预测分析暂不可用，报告按其余数据生成。");
            }

            try
            {
                var defectReport = await _defects.AnalyzeAsync(
                        new DefectCauseAnalysisRequest
                        {
                            From = shiftStart,
                            To = windowEnd,
                            IncludePriorPeriod = false
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                var chosen = defectReport.Findings
                    .Where(item => item.Priority == DefectRiskPriority.High)
                    .Take(2)
                    .ToList();
                if (chosen.Count == 0)
                {
                    chosen = defectReport.Findings
                        .Where(item => item.Priority == DefectRiskPriority.Medium)
                        .Take(1)
                        .ToList();
                }

                foreach (var finding in chosen)
                {
                    var label = DescribeFindingGroup(finding);
                    var link = finding.RawRecords.FirstOrDefault()?.Url ?? "/quality/defect-analysis";
                    var linkLabel = finding.RawRecords.Count > 0 ? "查看原始不良记录" : "查看不良原因分析";
                    anomalies.Add(new ShiftHandoverAnomalyDraft(
                        ShiftHandoverAnomalyKind.DefectCause,
                        $"{label} 不良率偏高",
                        $"当前组不良率 {Percent(finding.CurrentRate)}（{finding.DefectCount}/{finding.SampleSize}），对照组 {Percent(finding.ControlRate)}（{finding.ControlDefectCount}/{finding.ControlSampleSize}）。",
                        link,
                        linkLabel,
                        finding.Priority == DefectRiskPriority.High ? 92 : 80));
                    autoItems.Add(new ShiftHandoverItemDraft(
                        DefectFollowUpText(finding, label),
                        link,
                        linkLabel,
                        $"defect:{finding.Dimension}:{finding.GroupValue}"));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                analysisNotes.Add("不良原因分析暂不可用，报告按其余数据生成。");
            }
        }

        if (pendingMes > 0)
        {
            anomalies.Add(new ShiftHandoverAnomalyDraft(
                ShiftHandoverAnomalyKind.Mes,
                $"待上传 MES {pendingMes} 条",
                "MES 出站队列仍有未成功送达或未人工关闭的消息，请下一班跟踪补传或处理。",
                "/mes-reconciliation",
                "查看 MES 对账",
                75));
            autoItems.Add(new ShiftHandoverItemDraft(
                $"跟踪 MES 待上传消息（{pendingMes} 条），确认补传或人工处理",
                "/mes-reconciliation",
                "查看 MES 对账",
                "mes:pending"));
        }

        var orderedAnomalies = anomalies
            .OrderByDescending(item => item.Priority)
            .ThenBy(item => item.Kind)
            .ThenBy(item => item.Title, StringComparer.Ordinal)
            .Take(8)
            .ToList();
        var orderedItems = autoItems
            .GroupBy(item => item.SourceKey ?? item.Text, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(10)
            .ToList();

        var metrics = new ShiftHandoverMetrics(planned, actual, good, defect, unresolvedAlarms, pendingMes);
        var summary = BuildAutoSummary(shiftStart, shiftEnd, metrics, orderedAnomalies, analysisNotes);
        return new GeneratedShiftHandoverContent(metrics, summary, orderedAnomalies, orderedItems);
    }

    private static List<ShiftHandoverAnomalyDraft> BuildAlarmAnomalies(
        IReadOnlyList<AlarmIncident> alarms,
        IReadOnlyDictionary<int, Station> stationById,
        List<ShiftHandoverItemDraft> autoItems)
    {
        var anomalies = new List<ShiftHandoverAnomalyDraft>();
        var groups = alarms
            .GroupBy(alarm => new
            {
                alarm.StationId,
                alarm.Key,
                Message = NormalizeMessage(alarm.Message)
            })
            .Select(group => new
            {
                group.Key.StationId,
                group.Key.Key,
                group.Key.Message,
                Count = group.Sum(item => Math.Max(1, item.OccurrenceCount)),
                Severity = group.Max(item => item.Severity),
                Earliest = group.Min(item => item.RaisedAt)
            })
            .OrderByDescending(item => item.Severity)
            .ThenByDescending(item => item.Count)
            .ThenBy(item => item.Earliest)
            .Take(2)
            .ToList();
        foreach (var group in groups)
        {
            Station? station = null;
            if (group.StationId is { } stationId)
            {
                stationById.TryGetValue(stationId, out station);
            }

            var stationCode = station?.Code?.Trim() ?? "";
            var stationPart = station is null
                ? ""
                : string.IsNullOrWhiteSpace(station.Name) ? station.Code : $"{station.Code} {station.Name}";
            var message = group.Message;
            var title = stationCode.Length > 0 && !message.Contains(stationCode, StringComparison.OrdinalIgnoreCase)
                ? $"{stationCode} {message}（{group.Count} 次）"
                : $"{message}（{group.Count} 次）";
            var detail = $"班次内累计 {group.Count} 次，严重度 {group.Severity}，最早发生于 {group.Earliest:HH:mm}"
                         + (stationPart.Length > 0 ? $"，工站 {stationPart}" : "");
            anomalies.Add(new ShiftHandoverAnomalyDraft(
                ShiftHandoverAnomalyKind.Alarm,
                title,
                detail,
                "/alarms",
                "查看报警记录",
                90 + (group.Severity == AlarmSeverity.High ? 5 : 0) + Math.Min(group.Count, 4)));

            var itemText = message.Contains("通信", StringComparison.Ordinal) || message.Contains("网络", StringComparison.Ordinal)
                ? $"检查 {stationCode} 网络连接与通信状态，确认报警已处置"
                : $"处理 {(stationPart.Length > 0 ? stationPart : "产线")} 报警：{message}";
            autoItems.Add(new ShiftHandoverItemDraft(
                itemText,
                "/alarms",
                "查看报警记录",
                $"alarm:{group.StationId}:{group.Key}:{message}"));
        }

        return anomalies;
    }

    private static string BuildAutoSummary(
        DateTime shiftStart,
        DateTime shiftEnd,
        ShiftHandoverMetrics metrics,
        IReadOnlyList<ShiftHandoverAnomalyDraft> anomalies,
        IReadOnlyList<string> notes)
    {
        var label = ShiftHandoverLabels.FormatShiftLabel(shiftStart, shiftEnd);
        var summary = $"{label}：计划产量 {metrics.PlannedQuantity.ToString("N0", CultureInfo.InvariantCulture)}，"
                      + $"实际产量 {metrics.ActualQuantity.ToString("N0", CultureInfo.InvariantCulture)}，"
                      + $"合格数量 {metrics.GoodQuantity.ToString("N0", CultureInfo.InvariantCulture)}，"
                      + $"不良数量 {metrics.DefectQuantity.ToString("N0", CultureInfo.InvariantCulture)}，"
                      + $"合格率 {Percent(metrics.PassRate)}；"
                      + $"未解除报警 {metrics.UnresolvedAlarmCount}，待上传 MES {metrics.PendingMesCount}。";
        if (anomalies.Count > 0)
        {
            var titles = string.Join("；", anomalies.Take(3).Select(item => item.Title));
            summary += $" 重点异常 {anomalies.Count} 项：{titles}。";
        }
        else
        {
            summary += " 本班未发现需要重点交接的异常。";
        }

        if (notes.Count > 0)
        {
            summary += " " + string.Join(" ", notes);
        }

        return summary;
    }

    private static bool Overlaps(WorkOrder order, DateTime shiftStart, DateTime shiftEnd)
    {
        if (order.StartDate is null && order.EndDate is null)
        {
            return order.IsCurrent || order.Status == WorkOrderStatus.InProgress;
        }

        var orderStart = (order.StartDate ?? order.EndDate)!.Value.Date;
        var orderEndExclusive = (order.EndDate ?? order.StartDate)!.Value.Date.AddDays(1);
        return orderStart < shiftEnd && orderEndExclusive > shiftStart;
    }

    private static string NormalizeMessage(string? message)
    {
        var text = message?.Trim() ?? "";
        if (text.Length == 0)
        {
            return "设备报警";
        }

        return text.Length <= 80 ? text : text[..80] + "…";
    }

    private static string BuildTagTitle(string? stationCode, string? tagName)
        => string.Join(" ", new[] { stationCode?.Trim(), tagName?.Trim() }.Where(part => !string.IsNullOrWhiteSpace(part)));

    private static string DescribeFindingGroup(DefectFinding finding) => finding.Dimension switch
    {
        DefectAnalysisDimension.ComponentBatch => $"零部件批次 {finding.GroupLabel}",
        DefectAnalysisDimension.Station => finding.GroupLabel.Contains("工站", StringComparison.Ordinal)
            ? finding.GroupLabel
            : $"{finding.GroupLabel} 工站",
        DefectAnalysisDimension.ProductModel => $"型号 {finding.GroupLabel}",
        DefectAnalysisDimension.WorkOrder => $"工单 {finding.GroupLabel}",
        DefectAnalysisDimension.Shift => $"班次 {finding.GroupLabel}",
        DefectAnalysisDimension.TestEquipment => finding.GroupLabel,
        DefectAnalysisDimension.CalibrationStatus => $"设备校准状态“{finding.GroupLabel}”",
        DefectAnalysisDimension.ProcessParameter => $"工艺参数“{finding.GroupLabel}”",
        DefectAnalysisDimension.ConfigurationRevision => $"配置版本 {finding.GroupLabel}",
        DefectAnalysisDimension.Alarm => finding.GroupLabel,
        DefectAnalysisDimension.CurveFeature => $"曲线特征“{finding.GroupLabel}”",
        _ => finding.GroupLabel
    };

    private static string DefectFollowUpText(DefectFinding finding, string label) => finding.Dimension switch
    {
        DefectAnalysisDimension.ComponentBatch => $"跟踪 {finding.GroupLabel} 批次质量异常单，核对来料尺寸与在制品追溯范围",
        DefectAnalysisDimension.Station or DefectAnalysisDimension.TestEquipment
            or DefectAnalysisDimension.ProcessParameter or DefectAnalysisDimension.CurveFeature =>
            $"复核 {label} 的工艺参数、工装与设备状态",
        _ => $"核查 {label} 不良率偏高线索并记录处理结论"
    };

    private static string QualityIncidentStatusText(QualityIncidentStatus status) => status switch
    {
        QualityIncidentStatus.Open => "待处理",
        QualityIncidentStatus.InProgress => "处理中",
        QualityIncidentStatus.PendingReview => "待复核",
        QualityIncidentStatus.Closed => "已关闭",
        _ => status.ToString()
    };

    private static string Percent(double rate)
        => (rate * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%";
}
