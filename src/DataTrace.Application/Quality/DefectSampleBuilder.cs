using System.Globalization;
using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Quality;

/// <summary>
/// 把原始记录、配置台账、报警和已关闭异常单转成逐条判定记录的维度归属。
/// 所有维度都在这里统一生成，分析器只负责统计比较，不直接读取数据库。
/// </summary>
public static class DefectSampleBuilder
{
    private static readonly (string Name, Func<CurveFeature, double> Selector)[] CurveMetrics =
    [
        ("Peak", feature => feature.Peak),
        ("Mean", feature => feature.Mean),
        ("StdDev", feature => feature.StdDev),
        ("Area", feature => feature.Area),
        ("MaxStep", feature => feature.MaxStep),
        ("Oscillations", feature => feature.Oscillations)
    ];

    public static DefectAnalysisDataset Build(
        DefectCauseAnalysisRequest request,
        DefectCauseAnalysisOptions options,
        DefectAnalysisRawData raw)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(raw);
        options = DefectCauseAnalyzer.Normalize(options);

        DateTime? priorFrom = null;
        DateTime? priorTo = null;
        var span = request.To - request.From;
        if (request.IncludePriorPeriod
            && options.IncludePriorPeriod
            && span > TimeSpan.Zero
            && request.From - span > DateTime.MinValue)
        {
            priorFrom = request.From - span;
            priorTo = request.From;
        }

        var stationFilter = string.IsNullOrWhiteSpace(request.StationCode) ? null : request.StationCode.Trim();
        var recipeFilter = request.RecipeCode is null ? null : request.RecipeCode.Trim();
        var current = BuildPeriod(raw, options, request.From, request.To, includeEnd: true, stationFilter, recipeFilter);
        var prior = priorFrom is { } from && priorTo is { } to
            ? BuildPeriod(raw, options, from, to, includeEnd: false, stationFilter, recipeFilter)
            : [];

        var warnings = raw.Warnings.ToList();
        if (raw.RecordLimitReached && !warnings.Any(item => item.Contains("上限", StringComparison.Ordinal)))
        {
            warnings.Add($"分析读取的记录数达到上限（{options.MaxRecords} 条），结果可能不完整；请缩小时间范围或工站/型号筛选。");
        }

        return new DefectAnalysisDataset
        {
            From = request.From,
            To = request.To,
            PriorFrom = priorFrom,
            PriorTo = priorTo,
            Samples = current,
            PriorSamples = prior,
            VerifiedRootCauses = raw.VerifiedRootCauses,
            Warnings = warnings,
            RecordLimitReached = raw.RecordLimitReached
        };
    }

    private static List<DefectSample> BuildPeriod(
        DefectAnalysisRawData raw,
        DefectCauseAnalysisOptions options,
        DateTime from,
        DateTime to,
        bool includeEnd,
        string? stationFilter,
        string? recipeFilter)
    {
        var stationNames = raw.Stations
            .Where(station => !string.IsNullOrWhiteSpace(station.Code))
            .GroupBy(station => station.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Name?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);
        var equipmentByStation = raw.Equipment
            .Where(item => !string.IsNullOrWhiteSpace(item.StationCode))
            .GroupBy(item => item.StationCode.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        var batchesBySerial = raw.GenealogyBindings
            .Where(binding => binding.IsActive
                              && !string.IsNullOrWhiteSpace(binding.ProductSerialNo)
                              && !string.IsNullOrWhiteSpace(binding.ComponentBatchNo))
            .GroupBy(binding => binding.ProductSerialNo.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.Select(binding => binding.ComponentBatchNo.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(batch => batch, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                StringComparer.OrdinalIgnoreCase);

        var drafts = new List<DraftSample>();
        foreach (var row in raw.RecordRows)
        {
            var record = row.Record;
            if (record.Judgement is not (Judgement.Ok or Judgement.Ng))
            {
                continue;
            }

            if (!InRange(record.TriggerTime, from, to, includeEnd)
                || !MatchesFilter(record.StationCode, stationFilter)
                || !MatchesFilter(record.RecipeCode, recipeFilter))
            {
                continue;
            }

            var draft = new DraftSample(row);
            AddBaseMemberships(draft, raw, stationNames, equipmentByStation, batchesBySerial);
            drafts.Add(draft);
        }

        AddBaselineMemberships(drafts, options);
        return drafts.Select(draft => draft.ToSample()).ToList();
    }

    private static bool MatchesFilter(string? value, string? filter)
    {
        if (filter is null)
        {
            return true;
        }

        if (filter.Length == 0)
        {
            return string.IsNullOrWhiteSpace(value);
        }

        return string.Equals(value?.Trim(), filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool InRange(DateTime time, DateTime from, DateTime to, bool includeEnd)
        => includeEnd ? time >= from && time <= to : time >= from && time < to;

    private static void AddBaseMemberships(
        DraftSample draft,
        DefectAnalysisRawData raw,
        IReadOnlyDictionary<string, string> stationNames,
        IReadOnlyDictionary<string, List<TestEquipment>> equipmentByStation,
        IReadOnlyDictionary<string, List<string>> batchesBySerial)
    {
        var record = draft.Record;
        var monthKey = draft.Row.MonthKey;

        if (!string.IsNullOrWhiteSpace(record.StationCode))
        {
            var stationCode = record.StationCode.Trim();
            var stationLabel = stationNames.TryGetValue(stationCode, out var stationName) && !string.IsNullOrWhiteSpace(stationName)
                ? $"{stationCode} {stationName}"
                : stationCode;
            draft.Add(DefectAnalysisDimension.Station, $"station:{stationCode}", stationLabel);
        }

        var recipeCode = record.RecipeCode?.Trim() ?? "";
        draft.Add(
            DefectAnalysisDimension.ProductModel,
            recipeCode.Length == 0 ? "recipe:(none)" : $"recipe:{recipeCode}",
            recipeCode.Length == 0 ? "未指定型号" : recipeCode);

        if (!string.IsNullOrWhiteSpace(record.SerialNo)
            && batchesBySerial.TryGetValue(record.SerialNo.Trim(), out var batches))
        {
            foreach (var batch in batches)
            {
                draft.Add(DefectAnalysisDimension.ComponentBatch, $"batch:{batch}", batch);
            }
        }

        if (!string.IsNullOrWhiteSpace(record.WorkOrderCodeSnapshot))
        {
            var code = record.WorkOrderCodeSnapshot.Trim();
            draft.Add(DefectAnalysisDimension.WorkOrder, $"workorder:{code}", code);
        }
        else if (record.WorkOrderId is > 0)
        {
            draft.Add(DefectAnalysisDimension.WorkOrder, $"workorder-id:{record.WorkOrderId}", $"#{record.WorkOrderId}");
        }

        if (!string.IsNullOrWhiteSpace(record.ShiftCode))
        {
            var code = record.ShiftCode.Trim();
            draft.Add(DefectAnalysisDimension.Shift, $"shift:{code}", FormatShiftLabel(code));
        }

        List<TestEquipment> equipment = [];
        if (!string.IsNullOrWhiteSpace(record.StationCode)
            && equipmentByStation.TryGetValue(record.StationCode.Trim(), out var stationEquipment))
        {
            equipment = stationEquipment;
        }

        foreach (var item in equipment)
        {
            var key = !string.IsNullOrWhiteSpace(item.Code) ? item.Code.Trim() : item.Name?.Trim() ?? "";
            if (key.Length == 0)
            {
                continue;
            }

            var label = BuildEquipmentLabel(item);
            draft.Add(DefectAnalysisDimension.TestEquipment, $"equipment:{key}", label);
        }

        if (equipment.Count > 0)
        {
            var asOf = record.CompleteTime == default || record.CompleteTime < record.TriggerTime
                ? record.TriggerTime
                : record.CompleteTime;
            var worst = equipment
                .Select(item => ProductTraceAnalyzer.EvaluateCalibration(item, asOf).Status)
                .OrderByDescending(CalibrationSeverity)
                .First();
            draft.Add(
                DefectAnalysisDimension.CalibrationStatus,
                $"calibration:{worst}",
                CalibrationStatusLabel(worst));
        }

        if (record.ConfigurationRevisionId is > 0)
        {
            draft.Add(
                DefectAnalysisDimension.ConfigurationRevision,
                $"config-revision:{record.ConfigurationRevisionId}",
                $"修订 #{record.ConfigurationRevisionId}");
        }

        foreach (var tag in record.TagValues)
        {
            AddParameterMembership(draft, tag);
        }

        foreach (var curve in record.Curves)
        {
            var curveKey = CurveKey(curve);
            foreach (var feature in curve.Features)
            {
                if (string.IsNullOrWhiteSpace(feature.SeriesName))
                {
                    continue;
                }

                if (feature.DeviationVerdict is CurveTemplateVerdict.Abnormal or CurveTemplateVerdict.Suspicious)
                {
                    var series = feature.SeriesName.Trim();
                    var text = feature.DeviationVerdict == CurveTemplateVerdict.Abnormal ? "波形异常偏离" : "波形疑似偏离";
                    draft.Add(
                        DefectAnalysisDimension.CurveFeature,
                        $"curve:{curveKey}|{series}|deviation:{(int)feature.DeviationVerdict}",
                        $"{curveKey}/{series} {text}");
                }
            }
        }

        foreach (var alarm in raw.Alarms)
        {
            if (!AlarmMatches(alarm, record, monthKey))
            {
                continue;
            }

            var key = !string.IsNullOrWhiteSpace(alarm.Key)
                ? alarm.Key.Trim()
                : (!string.IsNullOrWhiteSpace(alarm.Message) ? alarm.Message.Trim() : $"#{alarm.Id}");
            var message = string.IsNullOrWhiteSpace(alarm.Message) ? key : alarm.Message.Trim();
            draft.Add(DefectAnalysisDimension.Alarm, $"alarm:{key}", $"报警：{Truncate(message, 48)}");
        }
    }

    private static void AddParameterMembership(DraftSample draft, TagValue tag)
    {
        if (tag.NumericValue is not { } value || double.IsNaN(value) || double.IsInfinity(value))
        {
            return;
        }

        var name = tag.TagName?.Trim() ?? "";
        if (name.Length == 0)
        {
            return;
        }

        if (tag.IsOutOfLimit)
        {
            var status = tag.UpperLimit is { } upper && value > upper
                ? "超上限"
                : tag.LowerLimit is { } lower && value < lower
                    ? "超下限"
                    : "超限";
            draft.Add(DefectAnalysisDimension.ProcessParameter, $"param:{name}|out:{status}", $"{name} {status}");
            return;
        }

        if (tag.IsWarning)
        {
            var status = tag.WarningUpperLimit is { } upper && value > upper
                ? "预警偏高"
                : tag.WarningLowerLimit is { } lower && value < lower
                    ? "预警偏低"
                    : "预警";
            draft.Add(DefectAnalysisDimension.ProcessParameter, $"param:{name}|warning:{status}", $"{name} {status}");
        }
    }

    private static void AddBaselineMemberships(List<DraftSample> drafts, DefectCauseAnalysisOptions options)
    {
        var okDrafts = drafts.Where(draft => draft.Record.Judgement == Judgement.Ok).ToList();

        // 数值工艺参数：仅用 OK 样本中未超限、未预警且质量为正常的读数建立正常基线。
        var tagValues = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        foreach (var draft in okDrafts)
        {
            foreach (var tag in draft.Record.TagValues)
            {
                if (tag.NumericValue is not { } value
                    || double.IsNaN(value)
                    || double.IsInfinity(value)
                    || tag.IsOutOfLimit
                    || tag.IsWarning
                    || tag.Quality != Domain.Enums.DataQuality.Normal
                    || string.IsNullOrWhiteSpace(tag.TagName))
                {
                    continue;
                }

                var name = tag.TagName.Trim();
                if (!tagValues.TryGetValue(name, out var values))
                {
                    values = [];
                    tagValues[name] = values;
                }

                values.Add(value);
            }
        }

        var tagBaselines = new Dictionary<string, Baseline>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in tagValues)
        {
            if (ComputeBaseline(values, options.MinBaselineSampleSize) is { } baseline)
            {
                tagBaselines[name] = baseline;
            }
        }

        if (tagBaselines.Count > 0)
        {
            foreach (var draft in drafts)
            {
                foreach (var tag in draft.Record.TagValues)
                {
                    if (tag.NumericValue is not { } value
                        || double.IsNaN(value)
                        || double.IsInfinity(value)
                        || tag.IsOutOfLimit
                        || tag.IsWarning
                        || tag.Quality != Domain.Enums.DataQuality.Normal
                        || string.IsNullOrWhiteSpace(tag.TagName))
                    {
                        continue;
                    }

                    var name = tag.TagName.Trim();
                    if (!tagBaselines.TryGetValue(name, out var baseline))
                    {
                        continue;
                    }

                    if (value > baseline.Mean + options.ParameterBaselineSigma * baseline.Std)
                    {
                        draft.Add(
                            DefectAnalysisDimension.ProcessParameter,
                            $"param:{name}|above-normal",
                            $"{name} 高于正常基线");
                    }
                    else if (value < baseline.Mean - options.ParameterBaselineSigma * baseline.Std)
                    {
                        draft.Add(
                            DefectAnalysisDimension.ProcessParameter,
                            $"param:{name}|below-normal",
                            $"{name} 低于正常基线");
                    }
                }
            }
        }

        // 曲线特征：用 OK 样本的同一曲线/序列/指标建立基线，再比较全部样本的偏离。
        var featureValues = new Dictionary<(string Curve, string Series, string Metric), List<double>>();
        foreach (var draft in okDrafts)
        {
            foreach (var curve in draft.Record.Curves)
            {
                var curveKey = CurveKey(curve);
                foreach (var feature in curve.Features)
                {
                    if (string.IsNullOrWhiteSpace(feature.SeriesName))
                    {
                        continue;
                    }

                    var series = feature.SeriesName.Trim();
                    foreach (var (metric, selector) in CurveMetrics)
                    {
                        var value = selector(feature);
                        if (double.IsNaN(value) || double.IsInfinity(value))
                        {
                            continue;
                        }

                        var key = (curveKey, series, metric);
                        if (!featureValues.TryGetValue(key, out var values))
                        {
                            values = [];
                            featureValues[key] = values;
                        }

                        values.Add(value);
                    }
                }
            }
        }

        var featureBaselines = new Dictionary<(string Curve, string Series, string Metric), Baseline>();
        foreach (var (key, values) in featureValues)
        {
            if (ComputeBaseline(values, options.MinBaselineSampleSize) is { } baseline)
            {
                featureBaselines[key] = baseline;
            }
        }

        if (featureBaselines.Count == 0)
        {
            return;
        }

        foreach (var draft in drafts)
        {
            foreach (var curve in draft.Record.Curves)
            {
                var curveKey = CurveKey(curve);
                foreach (var feature in curve.Features)
                {
                    if (string.IsNullOrWhiteSpace(feature.SeriesName))
                    {
                        continue;
                    }

                    var series = feature.SeriesName.Trim();
                    foreach (var (metric, selector) in CurveMetrics)
                    {
                        var key = (curveKey, series, metric);
                        if (!featureBaselines.TryGetValue(key, out var baseline))
                        {
                            continue;
                        }

                        var value = selector(feature);
                        if (double.IsNaN(value) || double.IsInfinity(value))
                        {
                            continue;
                        }

                        if (value > baseline.Mean + options.CurveBaselineSigma * baseline.Std)
                        {
                            draft.Add(
                                DefectAnalysisDimension.CurveFeature,
                                $"curve:{curveKey}|{series}|{metric}:high",
                                $"{curveKey}/{series} {metric} 偏高");
                        }
                        else if (value < baseline.Mean - options.CurveBaselineSigma * baseline.Std)
                        {
                            draft.Add(
                                DefectAnalysisDimension.CurveFeature,
                                $"curve:{curveKey}|{series}|{metric}:low",
                                $"{curveKey}/{series} {metric} 偏低");
                        }
                    }
                }
            }
        }
    }

    private static Baseline? ComputeBaseline(IReadOnlyList<double> values, int minSamples)
    {
        if (values.Count < minSamples)
        {
            return null;
        }

        var mean = values.Average();
        var variance = values.Sum(value => (value - mean) * (value - mean)) / values.Count;
        var std = Math.Sqrt(variance);
        return std <= 1e-9 ? null : new Baseline(mean, std);
    }

    private static bool AlarmMatches(AlarmIncident alarm, CollectRecord record, string monthKey)
    {
        if (alarm.CollectRecordId is { } linkedId
            && linkedId == record.Id
            && (string.IsNullOrWhiteSpace(alarm.CollectRecordMonthKey)
                || string.Equals(alarm.CollectRecordMonthKey.Trim(), monthKey, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(alarm.RecipeCode)
            && !string.Equals(alarm.RecipeCode.Trim(), record.RecipeCode, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (alarm.StationId is { } stationId && stationId != record.StationId)
        {
            return false;
        }

        var recordStart = record.TriggerTime;
        var recordEnd = record.CompleteTime == default || record.CompleteTime < recordStart
            ? recordStart
            : record.CompleteTime;
        var alarmStart = alarm.RaisedAt;
        var alarmEnd = alarm.ClearedAt ?? alarm.ClosedAt ?? alarm.LastOccurredAt ?? alarmStart;
        if (alarmEnd < alarmStart)
        {
            alarmEnd = alarmStart;
        }

        const int toleranceMinutes = 5;
        return alarmStart <= recordEnd.AddMinutes(toleranceMinutes)
               && alarmEnd >= recordStart.AddMinutes(-toleranceMinutes);
    }

    private static int CalibrationSeverity(EquipmentCalibrationStatus status) => status switch
    {
        EquipmentCalibrationStatus.Expired => 3,
        EquipmentCalibrationStatus.ExpiringSoon => 2,
        EquipmentCalibrationStatus.NotCalibrated => 1,
        _ => 0
    };

    private static string CalibrationStatusLabel(EquipmentCalibrationStatus status) => status switch
    {
        EquipmentCalibrationStatus.Expired => "校准已过期",
        EquipmentCalibrationStatus.ExpiringSoon => "校准即将到期",
        EquipmentCalibrationStatus.Valid => "校准有效",
        _ => "未校准"
    };

    private static string BuildEquipmentLabel(TestEquipment equipment)
    {
        var station = equipment.StationCode?.Trim() ?? "";
        var name = equipment.Name?.Trim() ?? "";
        if (name.Length == 0)
        {
            name = equipment.Code?.Trim() ?? "";
        }

        if (station.Length == 0)
        {
            return name;
        }

        if (name.Length == 0)
        {
            return station;
        }

        return name.StartsWith(station, StringComparison.OrdinalIgnoreCase) ? name : $"{station} {name}";
    }

    private static string CurveKey(CurveRecord curve)
    {
        if (!string.IsNullOrWhiteSpace(curve.CurveCode))
        {
            return curve.CurveCode.Trim();
        }

        if (!string.IsNullOrWhiteSpace(curve.CurveName))
        {
            return curve.CurveName.Trim();
        }

        return $"曲线#{curve.CurveDefinitionId}";
    }

    private static string FormatShiftLabel(string code)
    {
        if (code.Length == 13
            && code[8] == '-'
            && DateTime.TryParseExact(code, "yyyyMMdd-HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
        {
            return $"{start:yyyy-MM-dd HH:mm} 班";
        }

        return code;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "…";

    private sealed record Baseline(double Mean, double Std);

    private sealed class DraftSample(ConfigurationBacktestRecordRow row)
    {
        private readonly HashSet<(DefectAnalysisDimension Dimension, string Value)> _seen = [];

        public ConfigurationBacktestRecordRow Row { get; } = row;
        public CollectRecord Record => Row.Record;
        public List<DefectGroupMembership> Memberships { get; } = [];

        public void Add(DefectAnalysisDimension dimension, string value, string label)
        {
            if (_seen.Add((dimension, value)))
            {
                Memberships.Add(new DefectGroupMembership(dimension, value, label));
            }
        }

        public DefectSample ToSample()
        {
            var record = Record;
            return new DefectSample(
                $"{Row.MonthKey}:{record.Id}",
                Row.MonthKey,
                record.PalletSessionId,
                record.Id,
                record.SerialNo,
                record.StationId,
                record.StationCode,
                record.RecipeCode,
                record.TriggerTime,
                record.CompleteTime,
                record.Judgement,
                Memberships.ToList(),
                new DefectRawRecordLink(
                    Row.MonthKey,
                    record.Id,
                    record.SerialNo,
                    record.StationCode,
                    record.TriggerTime,
                    record.Judgement));
        }
    }
}
