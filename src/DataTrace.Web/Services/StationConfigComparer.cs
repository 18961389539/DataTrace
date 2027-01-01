using System.Globalization;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Services;

/// <summary>两个工站（或历史修订中的工站）逐字段比较：基本参数、固定地址、点位、曲线与报警。</summary>
public static class StationConfigComparer
{
    public static IReadOnlyList<StationFieldChange> Compare(
        Station left,
        Station right,
        Func<int, string>? plcNameLookup = null)
    {
        var changes = new List<StationFieldChange>();
        var leftLabel = $"{left.Code} {left.Name}".Trim();
        var rightLabel = $"{right.Code} {right.Name}".Trim();

        void Scalar(string field, object? before, object? after)
        {
            var beforeText = FormatValue(before);
            var afterText = FormatValue(after);
            if (string.Equals(beforeText, afterText, StringComparison.Ordinal))
            {
                return;
            }

            changes.Add(new StationFieldChange("基本参数", "工站", field, beforeText, afterText, StationFieldChange.Modified));
        }

        Scalar("工站编码", left.Code, right.Code);
        Scalar("工站名称", left.Name, right.Name);
        Scalar("产线顺序", left.Sequence, right.Sequence);
        Scalar(
            "所属 PLC",
            plcNameLookup is null ? $"#{left.PlcConnectionId}" : plcNameLookup(left.PlcConnectionId),
            plcNameLookup is null ? $"#{right.PlcConnectionId}" : plcNameLookup(right.PlcConnectionId));
        Scalar("首站", left.IsFirstStation, right.IsFirstStation);
        Scalar("末站", left.IsLastStation, right.IsLastStation);
        Scalar("启用", left.Enabled, right.Enabled);

        Scalar("触发 / 回写地址", left.TriggerAddress, right.TriggerAddress);
        Scalar("触发值", left.TriggerValue, right.TriggerValue);
        Scalar("设备状态地址", left.DeviceStateAddress, right.DeviceStateAddress);
        Scalar("设备状态映射", StationDeviceStateMap.Describe(left.DeviceStateMapJson), StationDeviceStateMap.Describe(right.DeviceStateMapJson));
        Scalar("事件号地址", left.EventIdAddress, right.EventIdAddress);
        Scalar("确认请求地址", left.ConfirmationRequestAddress, right.ConfirmationRequestAddress);
        Scalar("确认回执地址", left.ConfirmationAckAddress, right.ConfirmationAckAddress);
        Scalar("托盘码地址", left.PalletCodeAddress, right.PalletCodeAddress);
        Scalar("托盘码长度", left.PalletCodeLength, right.PalletCodeLength);
        Scalar("托盘码类型", left.PalletCodeDataType, right.PalletCodeDataType);
        Scalar("数据文件路径", left.DataFilePath, right.DataFilePath);
        Scalar("数据文件格式", left.DataFileFormat, right.DataFileFormat);
        Scalar("文件事件标识字段", left.DataFileEventField, right.DataFileEventField);
        Scalar("稳定窗口(ms)", left.DataFileStabilityWindowMs, right.DataFileStabilityWindowMs);
        Scalar("最大文件年龄(ms)", left.DataFileMaxAgeMs, right.DataFileMaxAgeMs);
        Scalar("采集策略", DescribeStrategy(left.AcquisitionStrategyJson), DescribeStrategy(right.AcquisitionStrategyJson));

        ComparePositions(left, right, changes);
        CompareTags(left, right, changes);
        CompareCurves(left, right, changes);
        CompareAlarms(left, right, changes);
        return changes;
    }

    private static string DescribeStrategy(string? json)
        => AcquisitionStrategyConfig.TryParse(json, out var config)
            ? AcquisitionStrategyCatalog.NameOf(config.Kind)
            : "默认（PLC 触发/旧链路）";

    /// <summary>返回一组差异的简要摘要，用于折叠区或提示。</summary>
    public static string Summarize(IReadOnlyList<StationFieldChange> changes)
    {
        if (changes.Count == 0)
        {
            return "两个工站配置一致";
        }

        var added = changes.Count(x => x.Kind == StationFieldChange.Added);
        var removed = changes.Count(x => x.Kind == StationFieldChange.Removed);
        var modified = changes.Count(x => x.Kind == StationFieldChange.Modified);
        var parts = new List<string>();
        if (modified > 0) parts.Add($"修改 {modified} 处");
        if (added > 0) parts.Add($"新增 {added} 处");
        if (removed > 0) parts.Add($"删除 {removed} 处");
        return $"共 {changes.Count} 处差异（{string.Join("，", parts)}）";
    }

    private static void ComparePositions(Station left, Station right, List<StationFieldChange> changes)
    {
        var leftPositions = left.Positions.ToDictionary(x => x.Index);
        var rightPositions = right.Positions.ToDictionary(x => x.Index);
        foreach (var index in leftPositions.Keys.Union(rightPositions.Keys).OrderBy(x => x))
        {
            leftPositions.TryGetValue(index, out var before);
            rightPositions.TryGetValue(index, out var after);
            var target = $"工位 {index}";
            if (before is null)
            {
                changes.Add(new StationFieldChange(
                    "产品位", target, "整体", "—",
                    $"新增（有料地址 {FormatValue(after!.OccupiedAddress)}）", StationFieldChange.Added));
                continue;
            }

            if (after is null)
            {
                changes.Add(new StationFieldChange(
                    "产品位", target, "整体", $"存在（有料地址 {FormatValue(before.OccupiedAddress)}）", "—",
                    StationFieldChange.Removed));
                continue;
            }

            AddIfChanged(changes, "产品位", target, "名称", before.Name, after.Name);
            AddIfChanged(changes, "产品位", target, "有料地址", before.OccupiedAddress, after.OccupiedAddress);
        }
    }

    private static void CompareTags(Station left, Station right, List<StationFieldChange> changes)
    {
        var leftTags = KeyedByName(left.Tags);
        var rightTags = KeyedByName(right.Tags);
        foreach (var key in leftTags.Keys.Union(rightTags.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            leftTags.TryGetValue(key, out var before);
            rightTags.TryGetValue(key, out var after);
            var target = $"点位「{(before ?? after)!.Name}」";
            if (before is null)
            {
                changes.Add(new StationFieldChange(
                    "点位", target, "整体", "—",
                    $"新增（{FormatValue(after!.Address)} / {after.DataType}）", StationFieldChange.Added));
                continue;
            }

            if (after is null)
            {
                changes.Add(new StationFieldChange(
                    "点位", target, "整体", $"存在（{FormatValue(before.Address)} / {before.DataType}）", "—",
                    StationFieldChange.Removed));
                continue;
            }

            AddIfChanged(changes, "点位", target, "名称", before.Name, after.Name);
            AddIfChanged(changes, "点位", target, "地址", before.Address, after.Address);
            AddIfChanged(changes, "点位", target, "数据类型", before.DataType, after.DataType);
            AddIfChanged(changes, "点位", target, "长度", before.Length, after.Length);
            AddIfChanged(changes, "点位", target, "倍率", before.Scale, after.Scale);
            AddIfChanged(changes, "点位", target, "偏置", before.Offset, after.Offset);
            AddIfChanged(changes, "点位", target, "单位", before.Unit, after.Unit);
            AddIfChanged(changes, "点位", target, "用途", before.Purpose, after.Purpose);
            AddIfChanged(changes, "点位", target, "规格下限", before.LowerLimit, after.LowerLimit);
            AddIfChanged(changes, "点位", target, "规格上限", before.UpperLimit, after.UpperLimit);
            AddIfChanged(changes, "点位", target, "预警下限", before.WarningLowerLimit, after.WarningLowerLimit);
            AddIfChanged(changes, "点位", target, "预警上限", before.WarningUpperLimit, after.WarningUpperLimit);
            AddIfChanged(changes, "点位", target, "目标值", before.TargetValue, after.TargetValue);
            AddIfChanged(changes, "点位", target, "判定模式", before.EvaluationMode, after.EvaluationMode);
            AddIfChanged(changes, "点位", target, "指定值", before.MatchValue, after.MatchValue);
            AddIfChanged(changes, "点位", target, "允许/禁止集合", before.MatchSetJson, after.MatchSetJson);
            AddIfChanged(changes, "点位", target, "状态码映射", before.StatusCodeMapJson, after.StatusCodeMapJson);
            AddIfChanged(changes, "点位", target, "必填", before.IsRequired, after.IsRequired);
            AddIfChanged(changes, "点位", target, "启用", before.Enabled, after.Enabled);
            AddIfChanged(changes, "点位", target, "来源", before.Source, after.Source);
            AddIfChanged(changes, "点位", target, "SPC 规则", before.SpcRuleMask, after.SpcRuleMask);
            AddIfChanged(changes, "点位", target, "控制中心线", before.ControlCenterLine, after.ControlCenterLine);
            AddIfChanged(changes, "点位", target, "控制上限", before.ControlUpperLimit, after.ControlUpperLimit);
            AddIfChanged(changes, "点位", target, "控制下限", before.ControlLowerLimit, after.ControlLowerLimit);
        }
    }

    private static void CompareCurves(Station left, Station right, List<StationFieldChange> changes)
    {
        var leftCurves = KeyedBy(left.Curves, x => x.Code.Trim().ToUpperInvariant(), x => x.Code);
        var rightCurves = KeyedBy(right.Curves, x => x.Code.Trim().ToUpperInvariant(), x => x.Code);
        foreach (var key in leftCurves.Keys.Union(rightCurves.Keys, StringComparer.Ordinal)
                     .OrderBy(x => x, StringComparer.Ordinal))
        {
            leftCurves.TryGetValue(key, out var before);
            rightCurves.TryGetValue(key, out var after);
            var target = $"曲线「{(before ?? after)!.Code}」";
            if (before is null)
            {
                changes.Add(new StationFieldChange(
                    "曲线", target, "整体", "—", $"新增（{after!.PointCount} 点 / {after.Series.Count} 序列）",
                    StationFieldChange.Added));
                continue;
            }

            if (after is null)
            {
                changes.Add(new StationFieldChange(
                    "曲线", target, "整体", $"存在（{before.PointCount} 点 / {before.Series.Count} 序列）", "—",
                    StationFieldChange.Removed));
                continue;
            }

            AddIfChanged(changes, "曲线", target, "编码", before.Code, after.Code);
            AddIfChanged(changes, "曲线", target, "名称", before.Name, after.Name);
            AddIfChanged(changes, "曲线", target, "点数", before.PointCount, after.PointCount);
            AddIfChanged(changes, "曲线", target, "产品位索引", before.PositionIndex, after.PositionIndex);
            AddIfChanged(changes, "曲线", target, "启用", before.Enabled, after.Enabled);

            var leftSeries = KeyedBy(before.Series, x => IndividualKey(x.Role.ToString(), x.Name), x => $"{x.Role} {x.Name}");
            var rightSeries = KeyedBy(after.Series, x => IndividualKey(x.Role.ToString(), x.Name), x => $"{x.Role} {x.Name}");
            foreach (var seriesKey in leftSeries.Keys.Union(rightSeries.Keys, StringComparer.Ordinal)
                         .OrderBy(x => x, StringComparer.Ordinal))
            {
                leftSeries.TryGetValue(seriesKey, out var leftValue);
                rightSeries.TryGetValue(seriesKey, out var rightValue);
                var seriesTarget = $"{target} / 序列「{(leftValue ?? rightValue)!.Name}」";
                if (leftValue is null)
                {
                    changes.Add(new StationFieldChange(
                        "曲线", seriesTarget, "整体", "—",
                        $"新增（{FormatValue(rightValue!.StartAddress)} / {rightValue.DataType}）",
                        StationFieldChange.Added));
                    continue;
                }

                if (rightValue is null)
                {
                    changes.Add(new StationFieldChange(
                        "曲线", seriesTarget, "整体",
                        $"存在（{FormatValue(leftValue.StartAddress)} / {leftValue.DataType}）", "—",
                        StationFieldChange.Removed));
                    continue;
                }

                AddIfChanged(changes, "曲线", seriesTarget, "名称", leftValue.Name, rightValue.Name);
                AddIfChanged(changes, "曲线", seriesTarget, "起始地址", leftValue.StartAddress, rightValue.StartAddress);
                AddIfChanged(changes, "曲线", seriesTarget, "数据类型", leftValue.DataType, rightValue.DataType);
                AddIfChanged(changes, "曲线", seriesTarget, "步长(字)", leftValue.StrideWords, rightValue.StrideWords);
                AddIfChanged(changes, "曲线", seriesTarget, "倍率", leftValue.Scale, rightValue.Scale);
                AddIfChanged(changes, "曲线", seriesTarget, "偏置", leftValue.Offset, rightValue.Offset);
                AddIfChanged(changes, "曲线", seriesTarget, "单位", leftValue.Unit, rightValue.Unit);
            }

            var leftCriteria = before.Criteria.ToList();
            var rightCriteria = after.Criteria.ToList();
            for (var index = 0; index < Math.Max(leftCriteria.Count, rightCriteria.Count); index++)
            {
                var leftCriterion = index < leftCriteria.Count ? leftCriteria[index] : null;
                var rightCriterion = index < rightCriteria.Count ? rightCriteria[index] : null;
                var criterionTarget = $"{target} / 判据 {index + 1}";
                if (leftCriterion is null)
                {
                    changes.Add(new StationFieldChange(
                        "曲线", criterionTarget, "整体", "—", "新增判据", StationFieldChange.Added));
                    continue;
                }

                if (rightCriterion is null)
                {
                    changes.Add(new StationFieldChange(
                        "曲线", criterionTarget, "整体", "存在判据", "—", StationFieldChange.Removed));
                    continue;
                }

                AddIfChanged(changes, "曲线", criterionTarget, "序列名", leftCriterion.SeriesName, rightCriterion.SeriesName);
                AddIfChanged(changes, "曲线", criterionTarget, "启用", leftCriterion.Enabled, rightCriterion.Enabled);
                AddIfChanged(changes, "曲线", criterionTarget, "峰值下限", leftCriterion.PeakMin, rightCriterion.PeakMin);
                AddIfChanged(changes, "曲线", criterionTarget, "峰值上限", leftCriterion.PeakMax, rightCriterion.PeakMax);
                AddIfChanged(changes, "曲线", criterionTarget, "均值下限", leftCriterion.MeanMin, rightCriterion.MeanMin);
                AddIfChanged(changes, "曲线", criterionTarget, "均值上限", leftCriterion.MeanMax, rightCriterion.MeanMax);
                AddIfChanged(changes, "曲线", criterionTarget, "面积下限", leftCriterion.AreaMin, rightCriterion.AreaMin);
                AddIfChanged(changes, "曲线", criterionTarget, "面积上限", leftCriterion.AreaMax, rightCriterion.AreaMax);
                AddIfChanged(changes, "曲线", criterionTarget, "上升斜率下限", leftCriterion.RiseSlopeMin, rightCriterion.RiseSlopeMin);
                AddIfChanged(changes, "曲线", criterionTarget, "上升斜率上限", leftCriterion.RiseSlopeMax, rightCriterion.RiseSlopeMax);
                AddIfChanged(changes, "曲线", criterionTarget, "保压斜率下限", leftCriterion.HoldSlopeMin, rightCriterion.HoldSlopeMin);
                AddIfChanged(changes, "曲线", criterionTarget, "保压斜率上限", leftCriterion.HoldSlopeMax, rightCriterion.HoldSlopeMax);
                AddIfChanged(changes, "曲线", criterionTarget, "回落比例上限", leftCriterion.FallRatioMax, rightCriterion.FallRatioMax);
                AddIfChanged(changes, "曲线", criterionTarget, "最大跳变上限", leftCriterion.MaxStepMax, rightCriterion.MaxStepMax);
                AddIfChanged(changes, "曲线", criterionTarget, "标准差上限", leftCriterion.StdDevMax, rightCriterion.StdDevMax);
                AddIfChanged(changes, "曲线", criterionTarget, "振荡次数上限", leftCriterion.OscillationMax, rightCriterion.OscillationMax);
            }
        }
    }

    private static void CompareAlarms(Station left, Station right, List<StationFieldChange> changes)
    {
        var leftTags = left.Tags.Where(x => x.Id > 0)
            .GroupBy(x => x.Id)
            .ToDictionary(group => group.Key, group => group.First().Name);
        var rightTags = right.Tags.Where(x => x.Id > 0)
            .GroupBy(x => x.Id)
            .ToDictionary(group => group.Key, group => group.First().Name);
        var leftAlarms = KeyedByName(left.Alarms);
        var rightAlarms = KeyedByName(right.Alarms);
        foreach (var key in leftAlarms.Keys.Union(rightAlarms.Keys, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            leftAlarms.TryGetValue(key, out var before);
            rightAlarms.TryGetValue(key, out var after);
            var target = $"报警「{(before ?? after)!.Name}」";
            if (before is null)
            {
                changes.Add(new StationFieldChange(
                    "报警", target, "整体", "—",
                    $"新增（{DescribeAlarmSummary(after!, rightTags)}）",
                    StationFieldChange.Added));
                continue;
            }

            if (after is null)
            {
                changes.Add(new StationFieldChange(
                    "报警", target, "整体",
                    $"存在（{DescribeAlarmSummary(before, leftTags)}）", "—",
                    StationFieldChange.Removed));
                continue;
            }

            AddIfChanged(changes, "报警", target, "名称", before.Name, after.Name);
            AddIfChanged(changes, "报警", target, "启用", before.Enabled, after.Enabled);
            AddIfChanged(changes, "报警", target, "PLC 地址", before.PlcAddress, after.PlcAddress);
            AddIfChanged(changes, "报警", target, "触发电平", before.TriggerWhenTrue ? "True" : "False", after.TriggerWhenTrue ? "True" : "False");
            AddIfChanged(changes, "报警", target, "严重级别", before.Severity, after.Severity);
            AddIfChanged(
                changes, "报警", target, "关联点位",
                before.TagDefinitionId is { } leftTagId && leftTags.TryGetValue(leftTagId, out var leftTagName)
                    ? leftTagName
                    : before.TagDefinitionId is null ? "—" : $"#{before.TagDefinitionId}",
                after.TagDefinitionId is { } rightTagId && rightTags.TryGetValue(rightTagId, out var rightTagName)
                    ? rightTagName
                    : after.TagDefinitionId is null ? "—" : $"#{after.TagDefinitionId}");
            AddIfChanged(changes, "报警", target, "比较", before.Compare, after.Compare);
            AddIfChanged(changes, "报警", target, "阈值", before.Limit, after.Limit);
            AddIfChanged(changes, "报警", target, "采样周期(ms)", before.SampleIntervalMs, after.SampleIntervalMs);
            AddIfChanged(changes, "报警", target, "备注", before.Remark, after.Remark);
        }
    }

    private static string DescribeAlarmSummary(StationAlarmDefinition alarm, IReadOnlyDictionary<int, string> tagNames)
    {
        var severity = alarm.Severity switch
        {
            AlarmSeverity.Critical => "紧急",
            AlarmSeverity.High => "高",
            _ => "提示"
        };
        if (!string.IsNullOrWhiteSpace(alarm.PlcAddress))
        {
            var level = alarm.TriggerWhenTrue ? "True" : "False";
            return $"PLC {alarm.PlcAddress.Trim()} = {level} · {severity}";
        }

        var tagPrefix = alarm.TagDefinitionId is { } tagId && tagNames.TryGetValue(tagId, out var name)
            ? $"点位 {name} "
            : "";
        return $"{tagPrefix}{(alarm.Compare == StationAlarmCompare.Above ? "高于" : "低于")} {FormatValue(alarm.Limit)} · {severity}";
    }

    private static void AddIfChanged(
        List<StationFieldChange> changes,
        string category,
        string target,
        string field,
        object? before,
        object? after)
    {
        var beforeText = FormatValue(before);
        var afterText = FormatValue(after);
        if (string.Equals(beforeText, afterText, StringComparison.Ordinal))
        {
            return;
        }

        changes.Add(new StationFieldChange(category, target, field, beforeText, afterText, StationFieldChange.Modified));
    }

    private static string FormatValue(object? value) => value switch
    {
        null => "—",
        bool flag => flag ? "是" : "否",
        double number => number.ToString("0.######", CultureInfo.InvariantCulture),
        float number => number.ToString("0.######", CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        string text when text.Length == 0 => "—",
        _ => value.ToString() ?? "—"
    };

    private static Dictionary<string, T> KeyedByName<T>(IEnumerable<T> items) where T : notnull
        => KeyedBy(items, x => NameOf(x), x => NameOf(x));

    private static string NameOf(object item) => item switch
    {
        TagDefinition tag => tag.Name.Trim(),
        StationAlarmDefinition alarm => alarm.Name.Trim(),
        _ => ""
    };

    private static Dictionary<string, T> KeyedBy<T>(
        IEnumerable<T> items,
        Func<T, string> keySelector,
        Func<T, string> displaySelector)
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var baseKey = keySelector(item);
            if (string.IsNullOrWhiteSpace(baseKey))
            {
                baseKey = "未命名";
            }

            var key = baseKey;
            var suffix = 2;
            while (result.ContainsKey(key))
            {
                key = $"{baseKey}#{displaySelector(item)}#{suffix++}";
            }

            result[key] = item;
        }

        return result;
    }

    private static string IndividualKey(string prefix, string name)
        => $"{prefix}:{name.Trim().ToUpperInvariant()}";
}
