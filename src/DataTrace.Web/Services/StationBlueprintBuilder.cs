using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

/// <summary>
/// 工站复制、批量创建与地址偏移规划：所有操作都基于一份深拷贝候选，不改动源工站与在线配置。
/// </summary>
public static class StationBlueprintBuilder
{
    public const int MaxBatchCount = 20;

    public static StationBlueprint CloneForCopy(
        Station source,
        PlcConnection targetPlc,
        string newCode,
        string newName,
        int sequence,
        int addressOffset,
        bool resetLineRoles = true)
    {
        var clone = ConfigChangeSummary.CloneEntity(source);
        var changes = new List<StationAddressChange>();
        var issues = new List<StationConfigIssue>();
        var alarmLinks = new List<StationAlarmTagLink>();
        var sourceTagsById = source.Tags.Where(tag => tag.Id > 0).ToDictionary(tag => tag.Id);
        var displayCode = string.IsNullOrWhiteSpace(newCode) ? source.Code : newCode.Trim();

        clone.Id = 0;
        clone.PlcConnectionId = targetPlc.Id;
        clone.PlcConnection = null;
        clone.Code = newCode.Trim();
        clone.Name = newName.Trim();
        clone.Sequence = sequence;
        if (resetLineRoles)
        {
            clone.IsFirstStation = false;
            clone.IsLastStation = false;
        }

        foreach (var position in clone.Positions)
        {
            position.Id = 0;
            position.StationId = 0;
            position.Station = null;
            ShiftAddress(
                "工位", position.Name, position.OccupiedAddress, PlcDataType.Int16, 0, 1,
                targetPlc.Brand, addressOffset, displayCode, changes, issues,
                value => position.OccupiedAddress = value);
        }

        ShiftAddress(
            "工站", "触发 / 回写地址", clone.TriggerAddress, PlcDataType.Int16, 0, 1,
            targetPlc.Brand, addressOffset, displayCode, changes, issues,
            value => clone.TriggerAddress = value);
        ShiftAddress(
            "工站", "设备状态地址", clone.DeviceStateAddress, PlcDataType.Int16, 0, 1,
            targetPlc.Brand, addressOffset, displayCode, changes, issues,
            value => clone.DeviceStateAddress = value);
        ShiftAddress(
            "工站", "事件号地址", clone.EventIdAddress, PlcDataType.Int16, 0, 4,
            targetPlc.Brand, addressOffset, displayCode, changes, issues,
            value => clone.EventIdAddress = value);
        ShiftAddress(
            "工站", "确认请求地址", clone.ConfirmationRequestAddress, PlcDataType.Int16, 0, 5,
            targetPlc.Brand, addressOffset, displayCode, changes, issues,
            value => clone.ConfirmationRequestAddress = value);
        ShiftAddress(
            "工站", "确认回执地址", clone.ConfirmationAckAddress, PlcDataType.Int16, 0, 5,
            targetPlc.Brand, addressOffset, displayCode, changes, issues,
            value => clone.ConfirmationAckAddress = value);
        ShiftAddress(
            "工站", "托盘码地址", clone.PalletCodeAddress, clone.PalletCodeDataType, clone.PalletCodeLength, 0,
            targetPlc.Brand, addressOffset, displayCode, changes, issues,
            value => clone.PalletCodeAddress = value);

        foreach (var tag in clone.Tags)
        {
            tag.Id = 0;
            tag.StationId = 0;
            tag.Station = null;
            if (tag.Source != TagDataSource.Plc)
            {
                continue;
            }

            ShiftAddress(
                "点位", tag.Name, tag.Address, tag.DataType, tag.Length, 0,
                targetPlc.Brand, addressOffset, displayCode, changes, issues,
                value => tag.Address = value);
        }

        if (clone.Tags.Any(tag => tag.Source == TagDataSource.JsonFile) && !string.IsNullOrWhiteSpace(clone.DataFilePath))
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Warning,
                "依赖",
                displayCode,
                $"复制后的文件源点位仍指向原数据文件路径「{clone.DataFilePath}」，请按新工站的实际输出路径修改"));
        }

        foreach (var curve in clone.Curves)
        {
            curve.Id = 0;
            curve.StationId = 0;
            curve.Station = null;
            foreach (var series in curve.Series)
            {
                series.Id = 0;
                series.CurveDefinitionId = 0;
                series.CurveDefinition = null;
                ShiftAddress(
                    $"曲线 {curve.Code}", $"{RoleText(series.Role)} 序列「{series.Name}」", series.StartAddress,
                    series.DataType, series.DataType == PlcDataType.String ? 1 : 0, 0,
                    targetPlc.Brand, addressOffset, displayCode, changes, issues,
                    value => series.StartAddress = value);
            }

            foreach (var criterion in curve.Criteria)
            {
                criterion.Id = 0;
                criterion.CurveDefinitionId = 0;
                criterion.CurveDefinition = null;
            }
        }

        foreach (var alarm in clone.Alarms)
        {
            alarm.Id = 0;
            alarm.StationId = 0;
            alarm.Station = null;
            if (!string.IsNullOrWhiteSpace(alarm.PlcAddress))
            {
                if (PlcAddressValidator.TryValidateBitOrWord(targetPlc.Brand, alarm.PlcAddress, out var alarmAddr, out _))
                {
                    if (!alarmAddr.IsBit)
                    {
                        ShiftAddress(
                            "报警", alarm.Name, alarm.PlcAddress, PlcDataType.Int16, 0, 1,
                            targetPlc.Brand, addressOffset, displayCode, changes, issues,
                            value => alarm.PlcAddress = value);
                    }
                    else if (addressOffset != 0)
                    {
                        ShiftBitAlarmAddress(
                            alarm, alarmAddr, targetPlc.Brand, addressOffset, displayCode, changes, issues);
                    }
                }
                else if (addressOffset != 0)
                {
                    issues.Add(new StationConfigIssue(
                        StationIssueSeverity.Warning,
                        "依赖",
                        displayCode,
                        $"报警「{alarm.Name}」的地址「{alarm.PlcAddress}」无法自动偏移，请确认新工站对应的报警地址"));
                }
            }

            if (alarm.TagDefinitionId is { } tagId && sourceTagsById.TryGetValue(tagId, out var linked))
            {
                alarmLinks.Add(new StationAlarmTagLink(alarm, linked.Name));
            }
            else if (alarm.TagDefinitionId is > 0)
            {
                issues.Add(new StationConfigIssue(
                    StationIssueSeverity.Warning,
                    "依赖",
                    displayCode,
                    $"报警「{alarm.Name}」关联的点位已不存在，复制后需重新选择关联点位"));
            }

            alarm.TagDefinitionId = 0;
        }

        return new StationBlueprint
        {
            Station = clone,
            AlarmTagLinks = alarmLinks,
            AddressChanges = changes,
            Issues = issues
        };
    }

    public static IReadOnlyList<StationBatchItem> BuildBatch(
        Station source,
        PlcConnection targetPlc,
        StationBatchOptions options,
        out IReadOnlyList<StationConfigIssue> optionIssues)
    {
        var issues = new List<StationConfigIssue>();
        var items = new List<StationBatchItem>();

        if (options.Count is < 1 or > MaxBatchCount)
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "批量参数",
                "批量创建",
                $"批量数量必须在 1～{MaxBatchCount} 之间"));
            optionIssues = issues;
            return items;
        }

        if (string.IsNullOrWhiteSpace(options.CodePrefix))
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "批量参数",
                "批量创建",
                "编码前缀不能为空"));
        }

        if (options.NumberPadding is < 1 or > 6)
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "批量参数",
                "批量创建",
                "编号位数必须在 1～6 之间"));
        }

        if (options.NumberStep == 0)
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "批量参数",
                "批量创建",
                "编号步长不能为 0，否则生成的工站编码会重复"));
        }

        if (options.SequenceStep <= 0)
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "批量参数",
                "批量创建",
                "产线顺序步长必须大于 0"));
        }

        if (issues.Count > 0)
        {
            optionIssues = issues;
            return items;
        }

        var padding = Math.Clamp(options.NumberPadding, 1, 6);
        for (var index = 0; index < options.Count; index++)
        {
            var number = options.StartNumber + index * options.NumberStep;
            var numberText = number.ToString($"D{padding}");
            var code = $"{options.CodePrefix.Trim()}{numberText}";
            var name = $"{options.NamePrefix.Trim()}{number}";
            var sequence = options.StartSequence + index * options.SequenceStep;
            var offset = options.StartAddressOffset + index * options.AddressOffsetStep;
            var blueprint = CloneForCopy(
                source,
                targetPlc,
                code,
                name,
                sequence,
                offset,
                options.ResetLineRoles);
            items.Add(new StationBatchItem(code, name, sequence, offset, blueprint));
        }

        optionIssues = issues;
        return items;
    }

    /// <summary>
    /// 用“字偏移”生成模板地址：先按品牌默认地址得到基准点，再按数据类型格式化并叠加基准偏移。
    /// </summary>
    public static string RelativeAddress(
        PlcBrand brand,
        int baseOffset,
        int relativeOffset,
        PlcDataType dataType,
        int stringLength,
        out string? error)
    {
        var seed = PlcAddressDefaults.Word(brand, relativeOffset);
        if (!PlcAddressOffsetter.TryOffset(
                brand, seed, dataType, stringLength, baseOffset, out var shifted, out error))
        {
            return seed;
        }

        return shifted;
    }

    public static string RoleText(SeriesRole role) => role == SeriesRole.Y ? "Y" : "X";

    private static void ShiftAddress(
        string scope,
        string field,
        string? before,
        PlcDataType dataType,
        int stringLength,
        int wordCount,
        PlcBrand brand,
        int delta,
        string stationCode,
        List<StationAddressChange> changes,
        List<StationConfigIssue> issues,
        Action<string> assign)
    {
        var text = before?.Trim() ?? "";
        if (text.Length == 0)
        {
            return;
        }

        if (!PlcAddressOffsetter.TryOffset(
                brand, text, dataType, stringLength, delta, out var shifted, out var error, wordCount))
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "地址偏移",
                stationCode,
                $"{scope}「{field}」：{error}"));
            return;
        }

        assign(shifted);
        if (!string.Equals(text, shifted, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(new StationAddressChange(scope, field, text, shifted));
        }
    }

    private static void ShiftBitAlarmAddress(
        StationAlarmDefinition alarm,
        PlcAddress parsed,
        PlcBrand brand,
        int delta,
        string stationCode,
        List<StationAddressChange> changes,
        List<StationConfigIssue> issues)
    {
        var original = alarm.PlcAddress!.Trim();
        var range = PlcAddressRanges.For(brand, parsed.Area);
        // 纯位区（如三菱 M10、基恩士 MR100、Modbus 0x00010）不按字偏移量自动平移，避免误跨区或撞位。
        if (range is { IsBitArea: true } && parsed.OffsetUnit == OffsetUnit.Word && !original.Contains('.'))
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Warning,
                "依赖",
                stationCode,
                $"报警「{alarm.Name}」使用了独立位地址「{original}」，复制时未自动偏移，请确认新工站对应的报警位地址"));
            return;
        }

        var newOffset = (long)parsed.Offset + delta;
        if (newOffset < 0 || newOffset > int.MaxValue)
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "地址偏移",
                stationCode,
                $"报警「{alarm.Name}」的位地址「{original}」偏移 {delta:+#;-#;0} 后超出范围"));
            return;
        }

        string shifted;
        if (brand == PlcBrand.SiemensS7)
        {
            shifted = parsed.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
                ? $"{parsed.Area}.DBX{newOffset}.{parsed.BitIndex}"
                : $"{parsed.Area}{newOffset}.{parsed.BitIndex}";
        }
        else
        {
            var dotIdx = original.IndexOf('.');
            var head = dotIdx > 0 ? original[..dotIdx] : original;
            var prefixLen = 0;
            while (prefixLen < head.Length && char.IsLetter(head[prefixLen])) prefixLen++;
            var prefix = prefixLen > 0 ? head[..prefixLen].ToUpperInvariant() : parsed.Area;
            var hex = brand == PlcBrand.MitsubishiMc3E && parsed.Area is "W" or "SW";
            var offText = hex ? ((int)newOffset).ToString("X") : newOffset.ToString();
            var bitText = hex ? parsed.BitIndex.ToString("X") : parsed.BitIndex.ToString();
            shifted = $"{prefix}{offText}.{bitText}";
        }

        if (!PlcAddressValidator.TryValidateBitOrWord(brand, shifted, out _, out var err))
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "地址偏移",
                stationCode,
                $"报警「{alarm.Name}」偏移后无效：{err}"));
            return;
        }

        alarm.PlcAddress = shifted;
        if (!string.Equals(original, shifted, StringComparison.OrdinalIgnoreCase))
        {
            changes.Add(new StationAddressChange("报警", alarm.Name, original, shifted));
        }
    }
}
