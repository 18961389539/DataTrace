using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;

namespace DataTrace.Web.Services;

/// <summary>
/// 工站配置发布前检查与影响分析：地址、类型、限值、报警依赖、型号覆盖与地址冲突。
/// 全部使用本地配置与品牌规则，不依赖 PLC 在线连接，离线也可完成检查。
/// </summary>
public static class StationConfigInspector
{
    public static StationInspectionResult Inspect(
        Station station,
        IReadOnlyList<Station> allStations,
        IReadOnlyList<PlcConnection> plcs,
        IReadOnlyList<Recipe> recipes,
        string? occupiedAddressOverride = null,
        int? ignoreStationId = null)
    {
        var target = CloneIfNeeded(station, occupiedAddressOverride);
        var ignoredId = ignoreStationId ?? (station.Id > 0 ? station.Id : null);
        var plc = plcs.FirstOrDefault(item => item.Id == target.PlcConnectionId);
        var core = InspectCore(target, allStations, plcs, recipes, ignoredId);
        var issues = core.Issues;
        if (plc is not null)
        {
            var peers = allStations.Where(item => item.Id != ignoredId).ToList();
            var conflicts = StationAddressConflictScanner.Scan(plc, target, peers);
            issues = issues
                .Concat(conflicts.Select(conflict => new StationConfigIssue(
                    conflict.Severity,
                    "地址冲突",
                    conflict.StationCode,
                    conflict.Message)))
                .ToList();
        }

        return new StationInspectionResult(issues, core.Impact);
    }

    public static StationBlueprint ValidateBlueprint(
        StationBlueprint blueprint,
        PlcConnection? plc,
        IReadOnlyList<Station> existingStations,
        IReadOnlyList<PlcConnection> plcs,
        IReadOnlyList<Recipe> recipes)
    {
        var core = InspectCore(blueprint.Station, existingStations, plcs, recipes, ignoreStationId: null);
        var conflicts = plc is null
            ? (IReadOnlyList<StationAddressConflict>)[]
            : StationAddressConflictScanner.Scan(plc, blueprint.Station, existingStations);
        return blueprint.WithChecks(blueprint.Issues.Concat(core.Issues).ToList(), conflicts);
    }

    public static IReadOnlyList<StationBlueprint> ValidateBatch(
        IReadOnlyList<StationBlueprint> blueprints,
        PlcConnection? plc,
        IReadOnlyList<Station> existingStations,
        IReadOnlyList<PlcConnection> plcs,
        IReadOnlyList<Recipe> recipes)
    {
        var conflicts = plc is null
            ? (IReadOnlyList<StationAddressConflict>)[]
            : StationAddressConflictScanner.ScanBatch(
                plc,
                blueprints.Select(item => item.Station).ToList(),
                existingStations);
        var duplicateCodes = blueprints
            .GroupBy(item => item.Station.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<StationBlueprint>(blueprints.Count);
        foreach (var blueprint in blueprints)
        {
            var core = InspectCore(blueprint.Station, existingStations, plcs, recipes, ignoreStationId: null);
            var issues = blueprint.Issues.Concat(core.Issues).ToList();
            if (duplicateCodes.Contains(blueprint.Station.Code.Trim()))
            {
                issues.Add(new StationConfigIssue(
                    StationIssueSeverity.Error,
                    "基本参数",
                    blueprint.Station.Code,
                    $"本批次内工站编码 {blueprint.Station.Code.Trim()} 重复"));
            }

            var ownConflicts = conflicts
                .Where(conflict => string.Equals(conflict.StationCode, blueprint.Station.Code, StringComparison.OrdinalIgnoreCase))
                .ToList();
            result.Add(blueprint.WithChecks(issues, ownConflicts));
        }

        return result;
    }

    private static (IReadOnlyList<StationConfigIssue> Issues, StationImpactAnalysis Impact) InspectCore(
        Station station,
        IReadOnlyList<Station> allStations,
        IReadOnlyList<PlcConnection> plcs,
        IReadOnlyList<Recipe> recipes,
        int? ignoreStationId)
    {
        var issues = new List<StationConfigIssue>();
        var code = string.IsNullOrWhiteSpace(station.Code) ? "(未命名)" : station.Code.Trim();
        void Add(string severity, string category, string message)
            => issues.Add(new StationConfigIssue(severity, category, code, message));
        void Error(string category, string message) => Add(StationIssueSeverity.Error, category, message);
        void Warning(string category, string message) => Add(StationIssueSeverity.Warning, category, message);
        void Info(string category, string message) => Add(StationIssueSeverity.Info, category, message);

        if (string.IsNullOrWhiteSpace(station.Code))
        {
            Error("基本参数", "工站编码不能为空");
        }

        if (string.IsNullOrWhiteSpace(station.Name))
        {
            Error("基本参数", "工站名称不能为空");
        }

        var peers = allStations.Where(item => item.Id != ignoreStationId).ToList();

        if (!string.IsNullOrWhiteSpace(station.Code)
            && peers.Any(item => string.Equals(item.Code.Trim(), station.Code.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            Error("基本参数", $"工站编码 {station.Code.Trim()} 已被其他工站占用");
        }

        if (peers.Any(item => item.Sequence == station.Sequence))
        {
            Error("基本参数", $"产线顺序 {station.Sequence} 已被其他工站占用，必须互不相同");
        }

        if (station.IsFirstStation && peers.Any(item => item.IsFirstStation))
        {
            Error("线体角色", "只能配置一台首站，当前已有其他首站");
        }

        if (station.IsLastStation && peers.Any(item => item.IsLastStation))
        {
            Error("线体角色", "只能配置一台末站，当前已有其他末站");
        }

        var needsPlcTrigger = AcquisitionStrategyConfig.RequiresPlcTrigger(station);
        if (needsPlcTrigger && StationConfigLimits.TriggerValueError(station.TriggerValue) is { } triggerError)
        {
            Error("基本参数", triggerError);
        }

        if (!string.IsNullOrWhiteSpace(station.AcquisitionStrategyJson)
            && !AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var parsedStrategyForError))
        {
            Error("采集策略", "采集策略 JSON 格式无效，请重新选择采集策略并保存");
        }
        else if (AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var strategyConfig))
        {
            foreach (var strategyError in strategyConfig.Validate(station))
            {
                Error("采集策略", strategyError);
            }

            if (strategyConfig.Kind == AcquisitionStrategyKind.MultiDeviceJoint)
            {
                foreach (var linked in strategyConfig.LinkedDevices)
                {
                    if (linked.StationId > 0 && peers.All(item => item.Id != linked.StationId))
                    {
                        Error("采集策略", $"多设备联合采集引用了不存在的关联工站 #{linked.StationId}");
                    }
                }
            }
        }

        if (StationConfigLimits.PalletCodeLengthError(station.PalletCodeLength) is { } palletError)
        {
            Error("基本参数", palletError);
        }

        var plc = plcs.FirstOrDefault(item => item.Id == station.PlcConnectionId);
        if (plc is null)
        {
            Error("PLC 依赖", "所属 PLC 连接不存在，请先选择或创建 PLC 连接");
        }
        else
        {
            if (!plc.Enabled)
            {
                Info("PLC 依赖", $"所属 PLC「{plc.Name}」当前停用，配置将保存为离线工程配置，不参与采集");
            }

            if (needsPlcTrigger && DeviceEventProtocol.ConfigurationError(station, plc.Brand) is { } eventError)
            {
                Error("握手协议", eventError);
            }

            foreach (var error in StationAcquisitionContract.ValidateForSave(station, plc, validateTrigger: needsPlcTrigger))
            {
                Error("地址/类型", error);
            }
        }

        var duplicateTagNames = station.Tags
            .GroupBy(tag => tag.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        foreach (var name in duplicateTagNames)
        {
            Error("点位", $"点位名称「{name}」重复，同一工站内必须唯一");
        }

        foreach (var tag in station.Tags)
        {
            if (TagLimits.From(tag).ConsistencyError() is { } limitError)
            {
                Error("限值", $"点位「{tag.Name}」限值矛盾：{limitError}");
            }

            if (tag.DataType == PlcDataType.String && tag.Length <= 0)
            {
                Error("点位", $"点位「{tag.Name}」为字符串类型但长度必须大于 0");
            }

            if (tag.Enabled && tag.Source == TagDataSource.Plc && string.IsNullOrWhiteSpace(tag.Address))
            {
                Error("点位", $"点位「{tag.Name}」启用了 PLC 来源但未填写地址");
            }

            if (tag.Enabled && tag.Source == TagDataSource.Computed && string.IsNullOrWhiteSpace(tag.Expression))
            {
                Error("点位", $"计算点位「{tag.Name}」未填写数学表达式");
            }

            if (TagCalibration.ValidateJson(tag.CalibrationJson) is { } calibrationError)
            {
                Error("点位", $"点位「{tag.Name}」多点标定配置非法：{calibrationError}");
            }

            if (InvalidValueRules.ValidateSpec(tag.InvalidValues) is { } invalidError)
            {
                Error("点位", $"点位「{tag.Name}」无效值规则非法：{invalidError}");
            }

            if (!DecimalPrecision.IsValid(tag.RawPrecision) || !DecimalPrecision.IsValid(tag.StoragePrecision)
                || !DecimalPrecision.IsValid(tag.DisplayPrecision))
            {
                Error("点位", $"点位「{tag.Name}」小数精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
            }
        }

        var calculationPlan = CalculatedTagGraph.Build(station.Tags.ToList());
        foreach (var issue in calculationPlan.Issues)
        {
            Error("计算点位", $"{issue.TagName}：{issue.Message}");
        }

        var fileSourceTags = station.Tags.Where(tag => tag.Source == TagDataSource.JsonFile).ToList();
        if (fileSourceTags.Count > 0 && string.IsNullOrWhiteSpace(station.DataFilePath))
        {
            Error("依赖", $"存在 {fileSourceTags.Count} 个文件源点位，但未填写数据文件路径");
        }

        var duplicateCurveCodes = station.Curves
            .GroupBy(curve => curve.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        foreach (var curveCode in duplicateCurveCodes)
        {
            Error("曲线", $"曲线编码「{curveCode}」重复");
        }

        foreach (var curve in station.Curves)
        {
            if (StationConfigLimits.PointCountError(curve.PointCount) is { } pointError)
            {
                Error("曲线", $"曲线「{curve.Code}」：{pointError}");
            }

            if (curve.Series.Count(series => series.Role == SeriesRole.X) > 1
                || curve.Series.Count(series => series.Role == SeriesRole.Y) > 1)
            {
                Error("曲线", $"曲线「{curve.Code}」的 X/Y 序列角色各最多一个");
            }

            var seriesNames = curve.Series
                .Select(series => series.Name.Trim())
                .Where(name => name.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var criterion in curve.Criteria.Where(item => item.Enabled && !string.IsNullOrWhiteSpace(item.SeriesName)))
            {
                if (!seriesNames.Contains(criterion.SeriesName.Trim()))
                {
                    Warning("曲线", $"曲线「{curve.Code}」的判据引用了不存在的序列「{criterion.SeriesName}」");
                }
            }
        }

        var duplicateAlarmNames = station.Alarms
            .GroupBy(alarm => alarm.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        foreach (var alarmName in duplicateAlarmNames)
        {
            Error("报警", $"报警名称「{alarmName}」重复");
        }

        var tagIds = station.Tags.Where(tag => tag.Id > 0).Select(tag => tag.Id).ToHashSet();
        var tagNames = station.Tags.Select(tag => tag.Name).ToList();
        foreach (var alarm in station.Alarms)
        {
            if (alarm.Name.Trim().Length == 0)
            {
                Error("报警", "报警名称不能为空");
            }

            if (!string.IsNullOrWhiteSpace(alarm.PlcAddress))
            {
                if (plc is not null && !PlcAddressValidator.TryValidateBitOrWord(plc.Brand, alarm.PlcAddress, out _, out var alarmAddrErr))
                {
                    Error("报警", $"报警「{alarm.Name}」的 PLC 地址「{alarm.PlcAddress}」无效：{alarmAddrErr}");
                }
            }
            else if (alarm.TagDefinitionId is > 0)
            {
                if (!tagIds.Contains(alarm.TagDefinitionId.Value))
                {
                    Error("报警", $"报警「{alarm.Name}」关联的点位不存在");
                }

                if (alarm.Limit is null)
                {
                    Error("报警", $"报警「{alarm.Name}」关联了点位但未填写阈值");
                }
            }
        }

        var tagById = station.Tags.Where(tag => tag.Id > 0)
            .GroupBy(tag => tag.Id)
            .ToDictionary(group => group.Key, group => group.First());
        var overrideRecipes = new List<string>();
        foreach (var recipe in recipes)
        {
            var recipeHasOverride = false;
            foreach (var limit in recipe.Limits)
            {
                if (!tagById.TryGetValue(limit.TagId, out var tag))
                {
                    continue;
                }

                recipeHasOverride = true;
                var effective = TagLimits.From(tag).Override(TagLimits.From(limit));
                if (effective.ConsistencyError() is { } overrideError)
                {
                    Error("配方覆盖", $"型号「{recipe.Code}」覆盖点位「{tag.Name}」后限值矛盾：{overrideError}");
                }
            }

            if (recipeHasOverride)
            {
                overrideRecipes.Add(recipe.Code);
            }
        }

        var reportScopes = new List<string>
        {
            $"产量 / 良率 / 节拍 / 停线报表（工站 {code}）"
        };
        var measurementCount = station.Tags.Count(tag => tag.Purpose == TagPurpose.QualityMeasurement);
        if (measurementCount > 0)
        {
            reportScopes.Add($"SPC 趋势与控制限（{measurementCount} 个连续测量点位）");
        }

        reportScopes.Add($"质量追溯与明细导出（工站 {code} 的点位、判定与报警记录）");
        if (station.Curves.Count > 0)
        {
            reportScopes.Add($"曲线波形与基线判定（{station.Curves.Count} 条曲线）");
        }

        if (overrideRecipes.Count > 0)
        {
            reportScopes.Add($"型号配方判定（{string.Join("、", overrideRecipes)}）");
        }

        var impact = new StationImpactAnalysis(
            code,
            tagNames,
            overrideRecipes,
            reportScopes,
            fileSourceTags.Count > 0,
            station.Curves.Count > 0);
        return (issues, impact);
    }

    private static Station CloneIfNeeded(Station station, string? occupiedAddressOverride)
    {
        if (occupiedAddressOverride is null)
        {
            return station;
        }

        var clone = ConfigChangeSummary.CloneEntity(station);
        var position = clone.Positions.FirstOrDefault(item => item.Index == 1);
        if (position is null)
        {
            position = new ProductPositionDefinition { Index = 1, Name = "产品" };
            clone.Positions.Add(position);
        }

        position.OccupiedAddress = occupiedAddressOverride.Trim();
        return clone;
    }
}
