using System.Globalization;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Traceability;

/// <summary>
/// 产品档案首屏摘要：先回答“最终结论是什么、哪一站出了什么问题、实际值与超限多少、返工与 MES 状态、下一步看哪里”，
/// 下方再逐段展开完整档案。所有字段均从数字档案聚合结果按固定口径推导，不修改底层数据。
/// </summary>
public sealed record ProductDossierSummary(
    Judgement FinalJudgement,
    string FinalConclusionText,
    string FinalConclusionBadge,
    string FirstAbnormalStationCode,
    string FirstAbnormalStationName,
    string FirstAbnormalStationText,
    string AbnormalReason,
    string ActualValueText,
    string LimitLabel,
    string LimitValueText,
    string ExceedRatioText,
    string ReworkStatusText,
    string MesStatusText,
    string SuggestedActionText,
    string SuggestedActionHref,
    string? AbnormalMonthKey = null,
    long? AbnormalRecordId = null);

public static class ProductDossierSummaryBuilder
{
    private const string CurvesAnchor = "dossier-curves";
    private const string MeasurementsAnchor = "dossier-measurements";
    private const string HistoryAnchor = "dossier-history";
    private const string AlarmsAnchor = "dossier-alarms";

    public static ProductDossierSummary Build(ProductDigitalDossier dossier)
    {
        ArgumentNullException.ThrowIfNull(dossier);

        var final = dossier.BasicInfo.Judgement.Final;
        var history = dossier.StationHistory
            .OrderBy(item => item.TriggerTime)
            .ThenBy(item => item.Sequence)
            .ThenBy(item => item.RecordId)
            .ToList();
        var firstAbnormal = history.FirstOrDefault(IsAbnormalStation);

        var measurement = FindViolatingMeasurement(dossier, firstAbnormal);
        // 某些历史档案只有测量值明细、工站履历为空或缺少判定：仍把首次异常定位到该测量所属工站。
        var stationCode = firstAbnormal?.StationCode ?? measurement?.StationCode ?? "";
        var stationName = firstAbnormal?.StationName ?? measurement?.StationName ?? "";
        var direction = ResolveDirection(measurement);
        var (actualText, limitLabel, limitText, ratioText) = DescribeMeasurement(measurement, direction);
        var reason = ResolveAbnormalReason(dossier, firstAbnormal, measurement, direction);
        var rework = ResolveReworkStatus(dossier, final);
        var mes = ResolveMesStatus(dossier.MesUploads);
        var (actionText, actionHref) = ResolveSuggestedAction(dossier, firstAbnormal, measurement, final);

        return new ProductDossierSummary(
            final,
            JudgementText(final),
            JudgementBadge(final),
            stationCode,
            stationName,
            string.IsNullOrWhiteSpace(stationCode) && string.IsNullOrWhiteSpace(stationName)
                ? "—"
                : JoinNonEmpty(stationCode, stationName),
            reason,
            actualText,
            limitLabel,
            limitText,
            ratioText,
            rework,
            mes,
            actionText,
            actionHref,
            firstAbnormal?.MonthKey ?? measurement?.MonthKey,
            firstAbnormal?.RecordId ?? measurement?.RecordId);
    }

    private static bool IsAbnormalStation(ProductStationHistoryItem item)
        => item.Judgement == Judgement.Ng
           || item.OutOfLimitCount > 0
           || item.ResultCode != ResultCodes.Success;

    private static ProductMeasurementItem? FindViolatingMeasurement(
        ProductDigitalDossier dossier,
        ProductStationHistoryItem? firstAbnormal)
    {
        if (firstAbnormal is not null)
        {
            var onAbnormalStation = dossier.Measurements
                .Where(item => item.IsOutOfLimit
                               && string.Equals(item.MonthKey, firstAbnormal.MonthKey, StringComparison.Ordinal)
                               && item.RecordId == firstAbnormal.RecordId)
                .OrderByDescending(item => item.NumericValue is not null)
                .ThenBy(item => item.TagName, StringComparer.Ordinal)
                .FirstOrDefault();
            if (onAbnormalStation is not null)
            {
                return onAbnormalStation;
            }
        }

        return dossier.Measurements
            .Where(item => item.IsOutOfLimit)
            .OrderBy(item => item.TriggerTime)
            .ThenByDescending(item => item.NumericValue is not null)
            .ThenBy(item => item.TagName, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static LimitDirection ResolveDirection(ProductMeasurementItem? measurement)
    {
        if (measurement?.NumericValue is not { } value || !measurement.IsOutOfLimit)
        {
            return LimitDirection.None;
        }

        if (measurement.UpperLimit is { } upper && value > upper)
        {
            return LimitDirection.AboveUpper;
        }

        if (measurement.LowerLimit is { } lower && value < lower)
        {
            return LimitDirection.BelowLower;
        }

        if (measurement.UpperLimit is not null && measurement.LowerLimit is null)
        {
            return LimitDirection.AboveUpper;
        }

        if (measurement.LowerLimit is not null && measurement.UpperLimit is null)
        {
            return LimitDirection.BelowLower;
        }

        return LimitDirection.None;
    }

    private static (string Actual, string LimitLabel, string LimitValue, string Ratio) DescribeMeasurement(
        ProductMeasurementItem? measurement,
        LimitDirection direction)
    {
        if (measurement is null)
        {
            return ("—", "规格上限", "—", "—");
        }

        var actual = FormatMeasurementValue(measurement.NumericValue, measurement.TextValue, measurement.Unit);
        if (direction == LimitDirection.AboveUpper && measurement.UpperLimit is { } upper)
        {
            return (actual, "规格上限", FormatNumber(upper, measurement.Unit),
                FormatExceedRatio(measurement.NumericValue, upper, below: false));
        }

        if (direction == LimitDirection.BelowLower && measurement.LowerLimit is { } lower)
        {
            return (actual, "规格下限", FormatNumber(lower, measurement.Unit),
                FormatExceedRatio(measurement.NumericValue, lower, below: true));
        }

        var limit = measurement.LimitText;
        if (limit != "—" && !string.IsNullOrWhiteSpace(measurement.Unit))
        {
            limit = $"{limit} {measurement.Unit.Trim()}";
        }

        return (actual, "规格范围", limit, "—");
    }

    private static string FormatMeasurementValue(double? value, string? textValue, string? unit)
    {
        if (value is { } numeric)
        {
            return FormatNumber(numeric, unit);
        }

        return string.IsNullOrWhiteSpace(textValue) ? "—" : textValue.Trim();
    }

    private static string FormatNumber(double value, string? unit)
    {
        var number = value.ToString("0.00##", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(unit) ? number : $"{number} {unit.Trim()}";
    }

    private static string FormatExceedRatio(double? value, double limit, bool below)
    {
        if (value is not { } numeric || limit == 0)
        {
            return "—";
        }

        var delta = below ? limit - numeric : numeric - limit;
        if (delta <= 0)
        {
            return "—";
        }

        var ratio = delta / Math.Abs(limit) * 100d;
        return $"{ratio.ToString("0.0#", CultureInfo.InvariantCulture)}%";
    }

    private static string ResolveAbnormalReason(
        ProductDigitalDossier dossier,
        ProductStationHistoryItem? firstAbnormal,
        ProductMeasurementItem? measurement,
        LimitDirection direction)
    {
        if (measurement is not null)
        {
            var station = !string.IsNullOrWhiteSpace(measurement.StationName)
                ? measurement.StationName.Trim()
                : firstAbnormal?.StationName?.Trim() ?? "";
            var tag = string.IsNullOrWhiteSpace(measurement.TagName) ? "测量值" : measurement.TagName.Trim();
            var suffix = direction switch
            {
                LimitDirection.AboveUpper => "超过上限",
                LimitDirection.BelowLower => "低于下限",
                _ => "超出规格限"
            };
            return $"{station}{tag}{suffix}";
        }

        if (firstAbnormal is not null)
        {
            if (!string.IsNullOrWhiteSpace(firstAbnormal.ErrorMessage))
            {
                return firstAbnormal.ErrorMessage.Trim();
            }

            if (!string.IsNullOrWhiteSpace(firstAbnormal.ResultText))
            {
                return $"{JoinNonEmpty(firstAbnormal.StationCode, firstAbnormal.StationName)}：{firstAbnormal.ResultText.Trim()}";
            }
        }

        var anomaly = dossier.Anomalies.FirstOrDefault();
        if (anomaly is not null && !string.IsNullOrWhiteSpace(anomaly.Description))
        {
            return anomaly.Description.Trim();
        }

        var incident = dossier.QualityIncidents.FirstOrDefault();
        if (incident is not null && !string.IsNullOrWhiteSpace(incident.Title))
        {
            return incident.Title.Trim();
        }

        var alarm = dossier.Alarms.FirstOrDefault();
        if (alarm is not null && !string.IsNullOrWhiteSpace(alarm.Message))
        {
            return alarm.Message.Trim();
        }

        if (dossier.BasicInfo.Judgement.Final == Judgement.Ng)
        {
            return "最终判定 NG（暂无超限点位明细）";
        }

        return "无异常";
    }

    private static string ResolveReworkStatus(ProductDigitalDossier dossier, Judgement final)
    {
        var records = dossier.ReworkRecords
            .OrderByDescending(item => item.OccurredAt)
            .ThenByDescending(item => item.Id)
            .ToList();
        var pending = records.FirstOrDefault(item => item.Result == ProductReworkResult.Pending);
        if (pending is not null)
        {
            return pending.Kind == ProductReworkKind.Retest ? "待复测" : "待返工";
        }

        if (records.Count == 0)
        {
            return final switch
            {
                Judgement.Ng => "待返工",
                Judgement.Ok => "无需返工",
                _ => "未判定"
            };
        }

        var latest = records[0];
        if (latest.Result == ProductReworkResult.Ok)
        {
            return latest.Kind == ProductReworkKind.Retest ? "复测完成" : "返工完成";
        }

        if (latest.Result == ProductReworkResult.Ng)
        {
            return latest.Kind == ProductReworkKind.Retest ? "复测不合格" : "返工不合格";
        }

        return "处理中";
    }

    private static string ResolveMesStatus(IReadOnlyList<MesUploadItem> uploads)
    {
        if (uploads.Count == 0)
        {
            return "未上传";
        }

        var statuses = uploads.Select(item => item.Status).ToList();
        if (statuses.Contains(MesOutboxStatus.Booked))
        {
            var allSettled = statuses.All(status => status is MesOutboxStatus.Booked or MesOutboxStatus.Sent or MesOutboxStatus.ManuallyResolved);
            return allSettled ? "已入账" : "部分已入账";
        }

        if (statuses.Any(status => status is MesOutboxStatus.DeadLetter or MesOutboxStatus.BusinessRejected))
        {
            return "上传失败";
        }

        if (statuses.Contains(MesOutboxStatus.ManualReview))
        {
            return "待人工核对";
        }

        if (statuses.Contains(MesOutboxStatus.RetryWaiting))
        {
            return "待重试";
        }

        if (statuses.Any(status => status is MesOutboxStatus.Pending or MesOutboxStatus.Sending or MesOutboxStatus.Accepted))
        {
            return "上传中";
        }

        if (statuses.Contains(MesOutboxStatus.Sent))
        {
            return "已上传";
        }

        return statuses.All(status => status == MesOutboxStatus.ManuallyResolved)
            ? "已人工处理"
            : "未上传";
    }

    private static (string Text, string Href) ResolveSuggestedAction(
        ProductDigitalDossier dossier,
        ProductStationHistoryItem? firstAbnormal,
        ProductMeasurementItem? measurement,
        Judgement final)
    {
        var recordMonth = firstAbnormal?.MonthKey ?? measurement?.MonthKey;
        var recordId = firstAbnormal?.RecordId ?? measurement?.RecordId;
        var hasCurve = recordMonth is not null && recordId is not null
                       && dossier.Curves.Any(curve => string.Equals(curve.MonthKey, recordMonth, StringComparison.Ordinal)
                                                       && curve.RecordId == recordId.Value);
        if (hasCurve && (firstAbnormal is not null || measurement is not null))
        {
            return ("查看异常曲线", $"#{CurvesAnchor}");
        }

        if (measurement is not null)
        {
            return ("查看原始测量数据", $"#{MeasurementsAnchor}");
        }

        if (firstAbnormal is not null || final == Judgement.Ng)
        {
            return ("查看工站履历", $"#{HistoryAnchor}");
        }

        if (dossier.Alarms.Count > 0)
        {
            return ("查看关联报警", $"#{AlarmsAnchor}");
        }

        return ("查看工站履历", $"#{HistoryAnchor}");
    }

    private static string JudgementText(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "OK",
        Judgement.Ng => "NG",
        _ => "未判定"
    };

    private static string JudgementBadge(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "🟢 OK",
        Judgement.Ng => "🔴 NG",
        _ => "⚪ 未判定"
    };

    private static string JoinNonEmpty(params string?[] parts)
        => string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));

    private enum LimitDirection
    {
        None,
        AboveUpper,
        BelowLower
    }
}
