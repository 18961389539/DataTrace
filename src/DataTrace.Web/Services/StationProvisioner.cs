using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Services;

public sealed record StationProvisionResult(
    bool Created,
    bool SubmittedForReview,
    long? ReviewId,
    IReadOnlyList<string> StationCodes,
    string Message);

public sealed record ProjectStationSummary(
    string Code,
    string Name,
    int Sequence,
    string TriggerAddress,
    string PalletCodeAddress,
    int TagCount,
    int CurveCount,
    int AlarmCount);

public sealed record ProjectProvisionReport(
    string ProjectName,
    string EquipmentTemplate,
    string PlcName,
    PlcBrand PlcBrand,
    string PlcEndpoint,
    bool PlcEnabled,
    IReadOnlyList<ProjectStationSummary> Stations,
    int TotalTags,
    int TotalCurves,
    int TotalAlarms,
    string Actor,
    DateTime GeneratedAt,
    string PublishOutcome)
{
    public string ToMarkdown()
    {
        var lines = new List<string>
        {
            $"# 采集项目配置报告：{ProjectName}",
            "",
            $"- 生成时间：{GeneratedAt:yyyy-MM-dd HH:mm:ss}",
            $"- 操作人：{Actor}",
            $"- 设备模板：{EquipmentTemplate}",
            $"- 发布结果：{PublishOutcome}",
            $"- PLC 连接：{PlcName}（{PlcBrand} · {PlcEndpoint} · {(PlcEnabled ? "启用" : "停用/离线")}）",
            $"- 合计：工站 {Stations.Count} 个、点位 {TotalTags} 个、曲线 {TotalCurves} 条、报警 {TotalAlarms} 条",
            "",
            "## 工站明细",
            "| 编码 | 名称 | 顺序 | 触发地址 | 托盘码地址 | 点位数 | 曲线数 | 报警数 |",
            "| --- | --- | ---: | --- | --- | ---: | ---: | ---: |"
        };
        foreach (var s in Stations)
        {
            lines.Add($"| {s.Code} | {s.Name} | {s.Sequence} | {s.TriggerAddress} | {s.PalletCodeAddress} | {s.TagCount} | {s.CurveCount} | {s.AlarmCount} |");
        }

        return string.Join(Environment.NewLine, lines);
    }
}

public sealed record ProjectProvisionResult(
    StationProvisionResult Provision,
    int PlcConnectionId,
    IReadOnlyList<int> StationIds,
    ProjectProvisionReport Report);

/// <summary>
/// 把复制/模板/批量创建的工站候选写入配置。优先直接保存并回填主键供后续子实体使用；
/// 若系统启用了双审，则一次提交包含全部候选与离线 PLC 的审核草稿，避免半成品。
/// </summary>
public static class StationProvisioner
{
    public static async Task<ProjectProvisionResult> ProvisionProjectAsync(
        string projectName,
        string equipmentTemplateName,
        PlcConnection plc,
        IReadOnlyList<StationBlueprint> blueprints,
        string actor,
        string reason,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        var plcArg = plc.Id == 0 ? plc : null;
        var provision = await CreateAsync(
                blueprints,
                plcArg,
                actor,
                reason,
                repository,
                changes,
                cancellationToken)
            .ConfigureAwait(false);

        var report = BuildProjectReport(
            projectName,
            equipmentTemplateName,
            plc,
            blueprints,
            actor,
            provision.Message);

        var stationIds = blueprints
            .Select(bp => bp.Station.Id)
            .Where(id => id > 0)
            .ToList();

        return new ProjectProvisionResult(provision, plc.Id, stationIds, report);
    }

    public static ProjectProvisionReport BuildProjectReport(
        string projectName,
        string equipmentTemplateName,
        PlcConnection plc,
        IReadOnlyList<StationBlueprint> blueprints,
        string actor,
        string publishOutcome)
    {
        var summaries = blueprints.Select(bp => new ProjectStationSummary(
            bp.Station.Code,
            bp.Station.Name,
            bp.Station.Sequence,
            bp.Station.TriggerAddress,
            bp.Station.PalletCodeAddress,
            bp.Station.Tags.Count,
            bp.Station.Curves.Count,
            bp.Station.Alarms.Count)).ToList();

        return new ProjectProvisionReport(
            ProjectName: string.IsNullOrWhiteSpace(projectName) ? "新建采集项目" : projectName.Trim(),
            EquipmentTemplate: equipmentTemplateName,
            PlcName: string.IsNullOrWhiteSpace(plc.Name) ? "默认 PLC" : plc.Name.Trim(),
            PlcBrand: plc.Brand,
            PlcEndpoint: $"{plc.Host}:{plc.Port}",
            PlcEnabled: plc.Enabled,
            Stations: summaries,
            TotalTags: summaries.Sum(s => s.TagCount),
            TotalCurves: summaries.Sum(s => s.CurveCount),
            TotalAlarms: summaries.Sum(s => s.AlarmCount),
            Actor: actor,
            GeneratedAt: DateTime.Now,
            PublishOutcome: publishOutcome);
    }
    public static async Task<StationProvisionResult> CreateAsync(
        IReadOnlyList<StationBlueprint> blueprints,
        PlcConnection? offlinePlc,
        string actor,
        string reason,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        if (blueprints.Count == 0)
        {
            throw new InvalidOperationException("没有可创建的工站");
        }

        foreach (var blueprint in blueprints)
        {
            var blockingIssue = blueprint.Issues.FirstOrDefault(issue => issue.IsError);
            var blockingConflict = blueprint.Conflicts.FirstOrDefault(conflict => conflict.Blocking);
            if (blockingIssue is not null || blockingConflict is not null)
            {
                var message = blockingIssue?.Message ?? blockingConflict!.Message;
                throw new InvalidOperationException($"配置检查未通过，无法创建：{message}");
            }
        }

        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var committed = false;
        try
        {
            if (offlinePlc is not null && offlinePlc.Id == 0)
            {
                offlinePlc.Name = string.IsNullOrWhiteSpace(offlinePlc.Name) ? "离线配置 PLC" : offlinePlc.Name.Trim();
                var version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                var plcNote = offlinePlc.Enabled
                    ? $"新建 PLC 连接（{offlinePlc.Brand}，{offlinePlc.Host}:{offlinePlc.Port}）"
                    : $"离线占位 PLC（{offlinePlc.Brand}，停用）";
                await changes.SavePlcConnectionAsync(
                        offlinePlc,
                        Audit(actor, "Create", "PlcConnection", offlinePlc.Name, plcNote, reason, version),
                        cancellationToken)
                    .ConfigureAwait(false);
                committed = true;
                foreach (var blueprint in blueprints)
                {
                    blueprint.Station.PlcConnectionId = offlinePlc.Id;
                }
            }

            foreach (var blueprint in blueprints)
            {
                await SaveBlueprintAsync(blueprint, actor, reason, repository, changes, cancellationToken)
                    .ConfigureAwait(false);
                committed = true;
            }

            var codes = blueprints.Select(item => item.Station.Code).ToList();
            return new StationProvisionResult(
                Created: true,
                SubmittedForReview: false,
                ReviewId: null,
                StationCodes: codes,
                Message: $"已创建工站 {string.Join("、", codes)}");
        }
        catch (ConfigurationReviewRequiredException)
        {
            if (committed)
            {
                throw;
            }

            var codes = blueprints.Select(item => item.Station.Code).ToList();
            var candidate = BuildReviewCandidate(snapshot, blueprints, offlinePlc);
            var version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            var review = await changes.SubmitForReviewAsync(
                    candidate,
                    Audit(
                        actor,
                        "CreateStations",
                        "Station",
                        string.Join(",", codes),
                        $"批量/模板工程配置：{blueprints.Count} 个工站",
                        reason,
                        version),
                    cancellationToken)
                .ConfigureAwait(false);
            return new StationProvisionResult(
                Created: false,
                SubmittedForReview: true,
                ReviewId: review.Id,
                StationCodes: codes,
                Message: $"已提交双人审核（#{review.Id}）：工站 {string.Join("、", codes)}，审核通过后生效");
        }
    }

    private static async Task SaveBlueprintAsync(
        StationBlueprint blueprint,
        string actor,
        string reason,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken)
    {
        var station = blueprint.Station;
        var stationToSave = ConfigChangeSummary.CloneEntity(station);
        stationToSave.Tags = new List<TagDefinition>();
        stationToSave.Curves = new List<CurveDefinition>();
        stationToSave.Alarms = new List<StationAlarmDefinition>();

        var version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        await changes.SaveStationAsync(
                stationToSave,
                Audit(actor, "Create", "Station", station.Code, $"{station.Name} / 顺序 {station.Sequence} / 触发 {station.TriggerAddress}", reason, version),
                cancellationToken)
            .ConfigureAwait(false);
        station.Id = stationToSave.Id;
        station.Code = stationToSave.Code;
        station.Name = stationToSave.Name;

        foreach (var tag in station.Tags)
        {
            tag.StationId = station.Id;
            tag.Id = 0;
            tag.Station = null;
            version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.SaveTagAsync(
                    tag,
                    Audit(actor, "Create", "Tag", $"{station.Code}/{tag.Name}", $"{tag.Address} / {tag.DataType}", reason, version),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var tagLinkByName = blueprint.AlarmTagLinks
            .GroupBy(link => link.Alarm.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().TagName, StringComparer.OrdinalIgnoreCase);
        foreach (var alarm in station.Alarms)
        {
            alarm.StationId = station.Id;
            alarm.Id = 0;
            alarm.Station = null;
            if (tagLinkByName.TryGetValue(alarm.Name, out var tagName))
            {
                var tag = station.Tags.FirstOrDefault(item =>
                    string.Equals(item.Name.Trim(), tagName.Trim(), StringComparison.OrdinalIgnoreCase));
                alarm.TagDefinitionId = tag is { Id: > 0 } ? tag.Id : null;
            }

            version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            var alarmAuditDetail = !string.IsNullOrWhiteSpace(alarm.PlcAddress)
                ? $"PLC {alarm.PlcAddress} (trigger={alarm.TriggerWhenTrue})"
                : $"{alarm.Compare} {alarm.Limit}";
            await changes.SaveStationAlarmAsync(
                    alarm,
                    Audit(actor, "Create", "StationAlarm", $"{station.Code}/{alarm.Name}", alarmAuditDetail, reason, version),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        foreach (var curve in station.Curves)
        {
            curve.StationId = station.Id;
            curve.Id = 0;
            curve.Station = null;
            var seriesList = curve.Series.ToList();
            foreach (var series in seriesList)
            {
                series.Id = 0;
                series.CurveDefinitionId = 0;
                series.CurveDefinition = null;
            }

            var criteria = curve.Criteria.ToList();
            foreach (var criterion in criteria)
            {
                criterion.Id = 0;
                criterion.CurveDefinitionId = 0;
                criterion.CurveDefinition = null;
            }

            version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.SaveCurveAsync(
                    curve,
                    Audit(actor, "Create", "Curve", $"{station.Code}/{curve.Code}", $"{curve.PointCount} 点", reason, version),
                    cancellationToken)
                .ConfigureAwait(false);

            if (criteria.Count > 0)
            {
                version = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.SaveCurveCriteriaAsync(
                        curve.Id,
                        criteria,
                        Audit(actor, "Create", "CurveCriterion", $"{station.Code}/{curve.Code}", $"{criteria.Count} 条判据", reason, version),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static AppConfigurationSnapshot BuildReviewCandidate(
        AppConfigurationSnapshot snapshot,
        IReadOnlyList<StationBlueprint> blueprints,
        PlcConnection? offlinePlc)
    {
        var candidate = ConfigChangeSummary.Clone(snapshot);
        var nextPlcId = Math.Max(0, candidate.PlcConnections.Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextStationId = Math.Max(0, candidate.Stations.Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextTagId = Math.Max(0, candidate.Stations.SelectMany(item => item.Tags).Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextCurveId = Math.Max(0, candidate.Stations.SelectMany(item => item.Curves).Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextSeriesId = Math.Max(0, candidate.Stations.SelectMany(item => item.Curves).SelectMany(item => item.Series).Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextCriterionId = Math.Max(0, candidate.Stations.SelectMany(item => item.Curves).SelectMany(item => item.Criteria).Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextAlarmId = Math.Max(0, candidate.Stations.SelectMany(item => item.Alarms).Select(item => item.Id).DefaultIfEmpty(0).Max());
        var nextPositionId = Math.Max(0, candidate.Stations.SelectMany(item => item.Positions).Select(item => item.Id).DefaultIfEmpty(0).Max());

        var plcId = offlinePlc?.Id ?? 0;
        if (offlinePlc is not null && offlinePlc.Id == 0)
        {
            plcId = ++nextPlcId;
            offlinePlc.Id = plcId;
            offlinePlc.Name = string.IsNullOrWhiteSpace(offlinePlc.Name) ? "离线配置 PLC" : offlinePlc.Name.Trim();
            candidate = ConfigChangeSummary.WithPlc(candidate, offlinePlc);
            foreach (var blueprint in blueprints)
            {
                blueprint.Station.PlcConnectionId = plcId;
            }
        }

        foreach (var blueprint in blueprints)
        {
            var source = blueprint.Station;
            var clone = ConfigChangeSummary.CloneEntity(source);
            clone.Id = ++nextStationId;
            clone.PlcConnection = null;
            if (plcId > 0)
            {
                clone.PlcConnectionId = plcId;
            }

            foreach (var position in clone.Positions)
            {
                position.Id = ++nextPositionId;
                position.StationId = clone.Id;
                position.Station = null;
            }

            var tagByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in clone.Tags)
            {
                tag.Id = ++nextTagId;
                tag.StationId = clone.Id;
                tag.Station = null;
                tagByName[tag.Name.Trim()] = tag.Id;
            }

            var alarmLinkByName = blueprint.AlarmTagLinks
                .GroupBy(link => link.Alarm.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().TagName, StringComparer.OrdinalIgnoreCase);
            foreach (var alarm in clone.Alarms)
            {
                alarm.Id = ++nextAlarmId;
                alarm.StationId = clone.Id;
                alarm.Station = null;
                alarm.TagDefinitionId = alarmLinkByName.TryGetValue(alarm.Name, out var tagName)
                                        && tagByName.TryGetValue(tagName.Trim(), out var tagId)
                    ? tagId
                    : null;
            }

            foreach (var curve in clone.Curves)
            {
                curve.Id = ++nextCurveId;
                curve.StationId = clone.Id;
                curve.Station = null;
                foreach (var series in curve.Series)
                {
                    series.Id = ++nextSeriesId;
                    series.CurveDefinitionId = curve.Id;
                    series.CurveDefinition = null;
                }

                foreach (var criterion in curve.Criteria)
                {
                    criterion.Id = ++nextCriterionId;
                    criterion.CurveDefinitionId = curve.Id;
                    criterion.CurveDefinition = null;
                }
            }

            candidate = ConfigChangeSummary.WithStation(candidate, clone);
        }

        return candidate;
    }

    private static ConfigAudit Audit(
        string actor,
        string action,
        string entityType,
        string entityKey,
        string newValue,
        string reason,
        int expectedVersion)
        => new(actor, action, entityType, entityKey, null, newValue, reason, expectedVersion);
}
