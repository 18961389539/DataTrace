using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Services;

public enum StationImportConflictPolicy
{
    Skip = 0,
    Overwrite = 1,
    Rename = 2
}

public enum StationImportItemAction
{
    Add = 0,
    Overwrite = 1,
    Rename = 2,
    Skip = 3,
    Error = 4
}

public sealed record StationTransferPackage(
    int SchemaVersion,
    DateTime ExportedAt,
    string ExportedBy,
    IReadOnlyList<StationTransferPlcHint> PlcHints,
    IReadOnlyList<StationTransferItem> Stations);

public sealed record StationTransferPlcHint(
    string Name,
    PlcBrand Brand,
    bool Enabled);

public sealed record StationTransferItem(
    string Code,
    string Name,
    int Sequence,
    bool IsFirstStation,
    bool IsLastStation,
    bool Enabled,
    string? SourcePlcName,
    PlcBrand? SourcePlcBrand,
    string TriggerAddress,
    short TriggerValue,
    string DeviceStateAddress,
    string EventIdAddress,
    string ConfirmationRequestAddress,
    string ConfirmationAckAddress,
    string PalletCodeAddress,
    int PalletCodeLength,
    PlcDataType PalletCodeDataType,
    int PositionCount,
    string DataFilePath,
    DataFileFormat DataFileFormat,
    string DataFileEventField,
    int DataFileStabilityWindowMs,
    int DataFileMaxAgeMs,
    string AcquisitionStrategyJson,
    IReadOnlyList<StationTransferPosition> Positions,
    IReadOnlyList<StationTransferTag> Tags,
    IReadOnlyList<StationTransferCurve> Curves,
    IReadOnlyList<StationTransferAlarm> Alarms,
    string DeviceStateMapJson = "",
    string HeartbeatAddress = "");

public sealed record StationTransferPosition(
    int Index,
    string Name,
    string? OccupiedAddress);

public sealed record StationTransferTag(
    string Name,
    string Address,
    PlcDataType DataType,
    int Length,
    double Scale,
    double Offset,
    string? Unit,
    TagPurpose Purpose,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit,
    double? TargetValue,
    TagEvaluationMode EvaluationMode,
    string? MatchValue,
    string? MatchSetJson,
    string? StatusCodeMapJson,
    bool IsRequired,
    int PositionIndex,
    bool Enabled,
    TagDataSource Source,
    string? Expression,
    string? ConditionExpression,
    string? CalibrationJson,
    string? InvalidValues,
    int? RawPrecision,
    int? StoragePrecision,
    int? DisplayPrecision,
    int? SpcRuleMask);

public sealed record StationTransferCurve(
    string Code,
    string Name,
    int PointCount,
    int PositionIndex,
    bool Enabled,
    IReadOnlyList<StationTransferCurveSeries> Series,
    IReadOnlyList<StationTransferCurveCriterion> Criteria);

public sealed record StationTransferCurveSeries(
    SeriesRole Role,
    string Name,
    string StartAddress,
    PlcDataType DataType,
    double Scale,
    double Offset,
    string? Unit);

public sealed record StationTransferCurveCriterion(
    string SeriesName,
    bool Enabled,
    double? PeakMin,
    double? PeakMax,
    double? MeanMin,
    double? MeanMax,
    double? AreaMin,
    double? AreaMax,
    double? RiseSlopeMin,
    double? RiseSlopeMax,
    double? HoldSlopeMin,
    double? HoldSlopeMax,
    double? FallRatioMax,
    double? MaxStepMax,
    double? StdDevMax,
    int? OscillationMax);

public sealed record StationTransferAlarm(
    string Name,
    bool Enabled,
    string? PlcAddress,
    bool TriggerWhenTrue,
    AlarmSeverity Severity,
    string? TagName,
    StationAlarmCompare Compare,
    double? Limit,
    int SampleIntervalMs,
    string? Remark);

public sealed class StationImportOptions
{
    public int? TargetPlcId { get; init; }
    public PlcBrand FallbackPlcBrand { get; init; } = PlcBrand.MitsubishiMc3E;
    public StationImportConflictPolicy ConflictPolicy { get; init; } = StationImportConflictPolicy.Rename;
    public bool AutoShiftDuplicateSequence { get; init; } = true;
}

public sealed record StationImportCandidate(
    string SourceCode,
    string TargetCode,
    string Name,
    int Sequence,
    StationImportItemAction Action,
    int? ExistingStationId,
    StationBlueprint Blueprint,
    IReadOnlyList<StationConfigIssue> Issues,
    IReadOnlyList<StationAddressConflict> Conflicts)
{
    public bool HasBlockingIssue
        => Action == StationImportItemAction.Error
           || (Action != StationImportItemAction.Skip
               && (Issues.Any(i => i.IsError) || Conflicts.Any(c => c.Blocking)));
}

public sealed class StationImportPreview
{
    public string? ParseError { get; init; }
    public StationTransferPackage? Package { get; init; }
    public IReadOnlyList<StationImportCandidate> Candidates { get; init; } = [];
    public int AddCount => Candidates.Count(c => c.Action == StationImportItemAction.Add);
    public int OverwriteCount => Candidates.Count(c => c.Action == StationImportItemAction.Overwrite);
    public int RenameCount => Candidates.Count(c => c.Action == StationImportItemAction.Rename);
    public int SkipCount => Candidates.Count(c => c.Action == StationImportItemAction.Skip);
    public int ErrorCount => Candidates.Count(c => c.HasBlockingIssue);
    public bool CanApply => ParseError is null
                            && Candidates.Any(c => c.Action is StationImportItemAction.Add or StationImportItemAction.Overwrite or StationImportItemAction.Rename)
                            && Candidates.All(c => !c.HasBlockingIssue);
}

public sealed record StationImportResult(
    int AddedCount,
    int OverwrittenCount,
    int SkippedCount,
    bool SubmittedForReview,
    long? ReviewId,
    IReadOnlyList<string> ImportedCodes,
    string Message);

/// <summary>
/// 整站 / 产线配置导入导出服务：支持单站或多站标准化 JSON 导出、跨环境导入预览、
/// PLC 映射、编码与顺序冲突解决、离线地址冲突检查及双审兼容持久化。
/// </summary>
public static class StationTransferService
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static StationTransferPackage BuildPackage(
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcConnection> plcs,
        string exportedBy)
    {
        ArgumentNullException.ThrowIfNull(stations);
        plcs ??= [];

        var plcLookup = plcs.ToDictionary(p => p.Id);
        var usedPlcs = stations
            .Select(s => plcLookup.GetValueOrDefault(s.PlcConnectionId))
            .Where(p => p is not null)
            .DistinctBy(p => p!.Id)
            .Select(p => new StationTransferPlcHint(p!.Name, p.Brand, p.Enabled))
            .ToList();

        var items = stations
            .OrderBy(s => s.Sequence)
            .ThenBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
            .Select(s =>
            {
                var plc = plcLookup.GetValueOrDefault(s.PlcConnectionId);
                var tagLookup = s.Tags.ToDictionary(t => t.Id, t => t.Name);

                return new StationTransferItem(
                    Code: s.Code,
                    Name: s.Name,
                    Sequence: s.Sequence,
                    IsFirstStation: s.IsFirstStation,
                    IsLastStation: s.IsLastStation,
                    Enabled: s.Enabled,
                    SourcePlcName: plc?.Name,
                    SourcePlcBrand: plc?.Brand,
                    TriggerAddress: s.TriggerAddress,
                    TriggerValue: s.TriggerValue,
                    DeviceStateAddress: s.DeviceStateAddress,
                    EventIdAddress: s.EventIdAddress,
                    ConfirmationRequestAddress: s.ConfirmationRequestAddress,
                    ConfirmationAckAddress: s.ConfirmationAckAddress,
                    PalletCodeAddress: s.PalletCodeAddress,
                    PalletCodeLength: s.PalletCodeLength,
                    PalletCodeDataType: s.PalletCodeDataType,
                    PositionCount: s.PositionCount,
                    DataFilePath: s.DataFilePath,
                    DataFileFormat: s.DataFileFormat,
                    DataFileEventField: s.DataFileEventField,
                    DataFileStabilityWindowMs: s.DataFileStabilityWindowMs,
                    DataFileMaxAgeMs: s.DataFileMaxAgeMs,
                    AcquisitionStrategyJson: s.AcquisitionStrategyJson,
                    Positions: s.Positions
                        .OrderBy(p => p.Index)
                        .Select(p => new StationTransferPosition(p.Index, p.Name, p.OccupiedAddress))
                        .ToList(),
                    Tags: s.Tags
                        .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(t => new StationTransferTag(
                            t.Name, t.Address, t.DataType, t.Length, t.Scale, t.Offset, t.Unit, t.Purpose,
                            t.LowerLimit, t.UpperLimit, t.WarningLowerLimit, t.WarningUpperLimit, t.TargetValue,
                            t.EvaluationMode, t.MatchValue, t.MatchSetJson, t.StatusCodeMapJson,
                            t.IsRequired, t.PositionIndex, t.Enabled, t.Source,
                            t.Expression, t.ConditionExpression, t.CalibrationJson, t.InvalidValues,
                            t.RawPrecision, t.StoragePrecision, t.DisplayPrecision, t.SpcRuleMask))
                        .ToList(),
                    Curves: s.Curves
                        .OrderBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
                        .Select(c => new StationTransferCurve(
                            c.Code, c.Name, c.PointCount, c.PositionIndex, c.Enabled,
                            c.Series.Select(sr => new StationTransferCurveSeries(
                                sr.Role, sr.Name, sr.StartAddress, sr.DataType, sr.Scale, sr.Offset, sr.Unit)).ToList(),
                            c.Criteria.Select(cr => new StationTransferCurveCriterion(
                                cr.SeriesName, cr.Enabled, cr.PeakMin, cr.PeakMax, cr.MeanMin, cr.MeanMax,
                                cr.AreaMin, cr.AreaMax, cr.RiseSlopeMin, cr.RiseSlopeMax,
                                cr.HoldSlopeMin, cr.HoldSlopeMax, cr.FallRatioMax, cr.MaxStepMax,
                                cr.StdDevMax, cr.OscillationMax)).ToList()))
                        .ToList(),
                    Alarms: s.Alarms
                        .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(a => new StationTransferAlarm(
                            a.Name,
                            a.Enabled,
                            a.PlcAddress,
                            a.TriggerWhenTrue,
                            a.Severity,
                            a.TagDefinitionId is { } tid ? tagLookup.GetValueOrDefault(tid) : null,
                            a.Compare,
                            a.Limit,
                            a.SampleIntervalMs,
                            a.Remark))
                        .ToList(),
                    DeviceStateMapJson: s.DeviceStateMapJson ?? "",
                    HeartbeatAddress: s.HeartbeatAddress ?? "");
            })
            .ToList();

        return new StationTransferPackage(
            SchemaVersion: CurrentSchemaVersion,
            ExportedAt: DateTime.Now,
            ExportedBy: string.IsNullOrWhiteSpace(exportedBy) ? "system" : exportedBy.Trim(),
            PlcHints: usedPlcs,
            Stations: items);
    }

    public static string SerializePackage(StationTransferPackage package)
        => JsonSerializer.Serialize(package, JsonOptions);

    public static StationImportPreview BuildImportPreview(
        string json,
        IReadOnlyList<Station> existingStations,
        IReadOnlyList<PlcConnection> existingPlcs,
        IReadOnlyList<Recipe> existingRecipes,
        StationImportOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new StationImportPreview { ParseError = "导入文件内容为空" };
        }

        StationTransferPackage? package;
        try
        {
            package = JsonSerializer.Deserialize<StationTransferPackage>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            return new StationImportPreview { ParseError = $"JSON 解析失败：{ex.Message}" };
        }

        if (package is null)
        {
            return new StationImportPreview { ParseError = "无法解析配置包内容" };
        }

        if (package.SchemaVersion != CurrentSchemaVersion)
        {
            return new StationImportPreview
            {
                ParseError = $"不支持的配置包版本 v{package.SchemaVersion}（当前仅支持 v{CurrentSchemaVersion}）"
            };
        }

        if (package.Stations is null || package.Stations.Count == 0)
        {
            return new StationImportPreview { ParseError = "配置包中不包含任何工站" };
        }

        options ??= new StationImportOptions();
        existingStations ??= [];
        existingPlcs ??= [];
        existingRecipes ??= [];

        var targetPlc = options.TargetPlcId is { } pid
            ? existingPlcs.FirstOrDefault(p => p.Id == pid)
            : existingPlcs.FirstOrDefault();
        var effectivePlc = targetPlc ?? new PlcConnection
        {
            Id = 0,
            Name = "离线配置 PLC",
            Brand = package.Stations.FirstOrDefault()?.SourcePlcBrand ?? options.FallbackPlcBrand,
            Enabled = false
        };

        var usedCodes = new HashSet<string>(
            existingStations.Select(s => s.Code.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var usedSequences = new HashSet<int>(existingStations.Select(s => s.Sequence));
        var existingByCode = existingStations.ToDictionary(s => s.Code.Trim(), StringComparer.OrdinalIgnoreCase);

        var packageDuplicateCodes = package.Stations
            .GroupBy(s => (s.Code ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => !string.IsNullOrWhiteSpace(g.Key) && g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var draftCandidates = new List<(StationTransferItem Item, StationImportItemAction Action, int? ExistingId, Station Station, List<StationAlarmTagLink> Links, List<StationConfigIssue> ExtraIssues)>();

        foreach (var item in package.Stations)
        {
            var sourceCode = (item.Code ?? "").Trim();
            var extraIssues = new List<StationConfigIssue>();
            var action = StationImportItemAction.Add;
            int? existingId = null;
            var targetCode = sourceCode;

            if (string.IsNullOrWhiteSpace(sourceCode))
            {
                action = StationImportItemAction.Error;
                extraIssues.Add(new StationConfigIssue(StationIssueSeverity.Error, "基本参数", "(空)", "导入工站编码不能为空"));
            }
            else if (packageDuplicateCodes.Contains(sourceCode))
            {
                action = StationImportItemAction.Error;
                extraIssues.Add(new StationConfigIssue(StationIssueSeverity.Error, "基本参数", sourceCode, $"导入包内存在重复的工站编码 {sourceCode}"));
            }
            else if (existingByCode.TryGetValue(sourceCode, out var existing))
            {
                switch (options.ConflictPolicy)
                {
                    case StationImportConflictPolicy.Skip:
                        action = StationImportItemAction.Skip;
                        existingId = existing.Id;
                        break;
                    case StationImportConflictPolicy.Overwrite:
                        action = StationImportItemAction.Overwrite;
                        existingId = existing.Id;
                        usedSequences.Remove(existing.Sequence);
                        break;
                    case StationImportConflictPolicy.Rename:
                        action = StationImportItemAction.Rename;
                        targetCode = GenerateUniqueCode(sourceCode, usedCodes);
                        usedCodes.Add(targetCode);
                        break;
                }
            }
            else
            {
                usedCodes.Add(targetCode);
            }

            var targetSequence = item.Sequence;
            if (action != StationImportItemAction.Skip && action != StationImportItemAction.Error)
            {
                if (usedSequences.Contains(targetSequence))
                {
                    if (options.AutoShiftDuplicateSequence)
                    {
                        targetSequence = NextAvailableSequence(usedSequences);
                    }
                    else
                    {
                        extraIssues.Add(new StationConfigIssue(
                            StationIssueSeverity.Error,
                            "基本参数",
                            targetCode,
                            $"产线顺序 {targetSequence} 与已有工站冲突"));
                    }
                }

                usedSequences.Add(targetSequence);
            }

            var (station, links, linkIssues) = MaterializeStation(item, targetCode, targetSequence, effectivePlc.Id);
            extraIssues.AddRange(linkIssues);

            if (action == StationImportItemAction.Overwrite && existingId is { } eid)
            {
                station.Id = eid;
            }

            draftCandidates.Add((item, action, existingId, station, links, extraIssues));
        }

        // 跳过项不参与批量冲突检查；覆盖项排除自身原 ID
        var activeDrafts = draftCandidates
            .Where(d => d.Action is StationImportItemAction.Add or StationImportItemAction.Overwrite or StationImportItemAction.Rename)
            .ToList();
        var overwrittenIds = activeDrafts
            .Where(d => d.Action == StationImportItemAction.Overwrite && d.ExistingId.HasValue)
            .Select(d => d.ExistingId!.Value)
            .ToHashSet();

        var peerStations = existingStations
            .Where(s => !overwrittenIds.Contains(s.Id))
            .ToList();
        var peerPlcs = targetPlc is not null ? existingPlcs : existingPlcs.Append(effectivePlc).ToList();

        var batchConflicts = StationAddressConflictScanner.ScanBatch(
            effectivePlc,
            activeDrafts.Select(d => d.Station).ToList(),
            peerStations);

        var candidates = new List<StationImportCandidate>(draftCandidates.Count);
        foreach (var draft in draftCandidates)
        {
            var blueprint = new StationBlueprint
            {
                Station = draft.Station,
                AlarmTagLinks = draft.Links
            };

            if (draft.Action is StationImportItemAction.Skip or StationImportItemAction.Error)
            {
                candidates.Add(new StationImportCandidate(
                    SourceCode: draft.Item.Code,
                    TargetCode: draft.Station.Code,
                    Name: draft.Station.Name,
                    Sequence: draft.Station.Sequence,
                    Action: draft.Action,
                    ExistingStationId: draft.ExistingId,
                    Blueprint: blueprint,
                    Issues: draft.ExtraIssues,
                    Conflicts: []));
                continue;
            }

            var inspectStations = peerStations.Concat(activeDrafts.Where(a => !ReferenceEquals(a.Station, draft.Station)).Select(a => a.Station)).ToList();
            var inspection = StationConfigInspector.Inspect(
                draft.Station,
                inspectStations,
                peerPlcs,
                existingRecipes,
                ignoreStationId: draft.ExistingId);

            // 地址冲突由 batchConflicts 统一提供，避免重复提示
            var nonConflictIssues = inspection.Issues
                .Where(i => !string.Equals(i.Category, "地址冲突", StringComparison.Ordinal))
                .Concat(draft.ExtraIssues)
                .ToList();

            var ownConflicts = batchConflicts
                .Where(c => string.Equals(c.StationCode, draft.Station.Code, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var validatedBlueprint = blueprint.WithChecks(nonConflictIssues, ownConflicts);
            candidates.Add(new StationImportCandidate(
                SourceCode: draft.Item.Code,
                TargetCode: draft.Station.Code,
                Name: draft.Station.Name,
                Sequence: draft.Station.Sequence,
                Action: draft.Action,
                ExistingStationId: draft.ExistingId,
                Blueprint: validatedBlueprint,
                Issues: nonConflictIssues,
                Conflicts: ownConflicts));
        }

        return new StationImportPreview
        {
            Package = package,
            Candidates = candidates
        };
    }

    public static async Task<StationImportResult> ApplyImportAsync(
        StationImportPreview preview,
        PlcConnection? targetPlc,
        PlcBrand fallbackBrand,
        string actor,
        string reason,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.CanApply)
        {
            throw new InvalidOperationException("导入预览存在错误或无可应用工站，无法执行导入");
        }

        var toApply = preview.Candidates
            .Where(c => c.Action is StationImportItemAction.Add or StationImportItemAction.Overwrite or StationImportItemAction.Rename)
            .ToList();

        var addOrRename = toApply
            .Where(c => c.Action is StationImportItemAction.Add or StationImportItemAction.Rename)
            .Select(c => c.Blueprint)
            .ToList();
        var overwrites = toApply
            .Where(c => c.Action == StationImportItemAction.Overwrite)
            .ToList();

        PlcConnection? offlinePlc = null;
        if (targetPlc is null || targetPlc.Id == 0)
        {
            offlinePlc = new PlcConnection
            {
                Name = "离线配置 PLC",
                Brand = fallbackBrand,
                Host = "127.0.0.1",
                Port = 502,
                Enabled = false,
                TimeoutMs = 3000,
                MergeGapWords = 4
            };
        }

        var addedCount = 0;
        var overwrittenCount = 0;
        var skippedCount = preview.SkipCount;
        var importedCodes = new List<string>();

        if (addOrRename.Count > 0)
        {
            var provision = await StationProvisioner.CreateAsync(
                addOrRename,
                offlinePlc,
                actor,
                reason,
                repository,
                changes,
                cancellationToken).ConfigureAwait(false);

            if (provision.SubmittedForReview)
            {
                return new StationImportResult(
                    AddedCount: 0,
                    OverwrittenCount: 0,
                    SkippedCount: skippedCount,
                    SubmittedForReview: true,
                    ReviewId: provision.ReviewId,
                    ImportedCodes: addOrRename.Select(b => b.Station.Code).ToList(),
                    Message: provision.Message);
            }

            addedCount += addOrRename.Count;
            importedCodes.AddRange(addOrRename.Select(b => b.Station.Code));
            if (offlinePlc is not null && offlinePlc.Id > 0)
            {
                targetPlc = offlinePlc;
                offlinePlc = null;
            }
        }

        if (overwrites.Count > 0)
        {
            if (offlinePlc is not null && offlinePlc.Id == 0)
            {
                var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.SavePlcConnectionAsync(
                    offlinePlc,
                    new ConfigAudit(actor, "Create", "PlcConnection", offlinePlc.Name, null, $"离线占位 PLC（{offlinePlc.Brand}，停用）", reason, ver),
                    cancellationToken).ConfigureAwait(false);
                targetPlc = offlinePlc;
            }

            foreach (var item in overwrites)
            {
                if (targetPlc is not null)
                {
                    item.Blueprint.Station.PlcConnectionId = targetPlc.Id;
                }

                await OverwriteStationAsync(item, actor, reason, repository, changes, cancellationToken)
                    .ConfigureAwait(false);
                overwrittenCount++;
                importedCodes.Add(item.TargetCode);
            }
        }

        return new StationImportResult(
            AddedCount: addedCount,
            OverwrittenCount: overwrittenCount,
            SkippedCount: skippedCount,
            SubmittedForReview: false,
            ReviewId: null,
            ImportedCodes: importedCodes,
            Message: $"导入完成：新增 {addedCount} 台、覆盖 {overwrittenCount} 台、跳过 {skippedCount} 台");
    }

    private static async Task OverwriteStationAsync(
        StationImportCandidate candidate,
        string actor,
        string reason,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken)
    {
        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var existing = snapshot.Stations.FirstOrDefault(s => s.Id == candidate.ExistingStationId)
                       ?? throw new InvalidOperationException($"待覆盖工站 {candidate.TargetCode} 不存在");

        foreach (var oldAlarm in existing.Alarms.ToList())
        {
            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.DeleteStationAlarmAsync(
                oldAlarm.Id,
                new ConfigAudit(actor, "Delete", "StationAlarm", $"{existing.Code}.{oldAlarm.Name}", oldAlarm.Name, null, reason, ver),
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var oldCurve in existing.Curves.ToList())
        {
            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.DeleteCurveAsync(
                oldCurve.Id,
                new ConfigAudit(actor, "Delete", "Curve", $"{existing.Code}.{oldCurve.Code}", oldCurve.Code, null, reason, ver),
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var oldTag in existing.Tags.ToList())
        {
            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.DeleteTagAsync(
                oldTag.Id,
                new ConfigAudit(actor, "Delete", "Tag", $"{existing.Code}.{oldTag.Name}", oldTag.Name, null, reason, ver),
                cancellationToken).ConfigureAwait(false);
        }

        var station = candidate.Blueprint.Station;
        var stationToSave = ConfigChangeSummary.CloneEntity(station);
        stationToSave.Id = existing.Id;
        stationToSave.Tags = new List<TagDefinition>();
        stationToSave.Curves = new List<CurveDefinition>();
        stationToSave.Alarms = new List<StationAlarmDefinition>();

        var stationVer = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        await changes.SaveStationAsync(
            stationToSave,
            new ConfigAudit(actor, "Update", "Station", station.Code, existing.Name, $"{station.Name}（导入覆盖）", reason, stationVer),
            cancellationToken).ConfigureAwait(false);

        var tagIdByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in station.Tags)
        {
            var tagToSave = tag.Clone();
            tagToSave.Id = 0;
            tagToSave.StationId = existing.Id;
            tagToSave.Station = null;
            var tagVer = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.SaveTagAsync(
                tagToSave,
                new ConfigAudit(actor, "Create", "Tag", $"{station.Code}.{tagToSave.Name}", null, tagToSave.Address, reason, tagVer),
                cancellationToken).ConfigureAwait(false);
            tagIdByName[tagToSave.Name] = tagToSave.Id;
        }

        foreach (var curve in station.Curves)
        {
            var curveToSave = ConfigChangeSummary.CloneEntity(curve);
            curveToSave.Id = 0;
            curveToSave.StationId = existing.Id;
            curveToSave.Station = null;
            curveToSave.Criteria = new List<CurveCriterion>();
            foreach (var series in curveToSave.Series)
            {
                series.Id = 0;
                series.CurveDefinitionId = 0;
            }

            var curveVer = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.SaveCurveAsync(
                curveToSave,
                new ConfigAudit(actor, "Create", "Curve", $"{station.Code}.{curveToSave.Code}", null, curveToSave.Name, reason, curveVer),
                cancellationToken).ConfigureAwait(false);

            if (curve.Criteria.Count > 0)
            {
                var criteria = curve.Criteria.Select(cr => new CurveCriterion
                {
                    CurveDefinitionId = curveToSave.Id,
                    SeriesName = cr.SeriesName,
                    Enabled = cr.Enabled,
                    PeakMin = cr.PeakMin,
                    PeakMax = cr.PeakMax,
                    MeanMin = cr.MeanMin,
                    MeanMax = cr.MeanMax,
                    AreaMin = cr.AreaMin,
                    AreaMax = cr.AreaMax,
                    RiseSlopeMin = cr.RiseSlopeMin,
                    RiseSlopeMax = cr.RiseSlopeMax,
                    HoldSlopeMin = cr.HoldSlopeMin,
                    HoldSlopeMax = cr.HoldSlopeMax,
                    FallRatioMax = cr.FallRatioMax,
                    MaxStepMax = cr.MaxStepMax,
                    StdDevMax = cr.StdDevMax,
                    OscillationMax = cr.OscillationMax
                }).ToList();

                var critVer = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.SaveCurveCriteriaAsync(
                    curveToSave.Id,
                    criteria,
                    new ConfigAudit(actor, "SaveCriteria", "Curve", $"{station.Code}.{curveToSave.Code}", null, $"{criteria.Count} 条判据", reason, critVer),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var link in candidate.Blueprint.AlarmTagLinks)
        {
            var alarmToSave = link.Alarm.Clone();
            alarmToSave.Id = 0;
            alarmToSave.StationId = existing.Id;
            alarmToSave.Station = null;
            alarmToSave.TagDefinition = null;
            if (!string.IsNullOrWhiteSpace(link.TagName) && tagIdByName.TryGetValue(link.TagName, out var tagId))
            {
                alarmToSave.TagDefinitionId = tagId;
            }

            var alarmVer = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            await changes.SaveStationAlarmAsync(
                alarmToSave,
                new ConfigAudit(actor, "Create", "StationAlarm", $"{station.Code}.{alarmToSave.Name}", null, alarmToSave.Name, reason, alarmVer),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private static (Station Station, List<StationAlarmTagLink> Links, List<StationConfigIssue> Issues) MaterializeStation(
        StationTransferItem item,
        string targetCode,
        int targetSequence,
        int plcConnectionId)
    {
        var issues = new List<StationConfigIssue>();
        var station = new Station
        {
            PlcConnectionId = plcConnectionId,
            Code = targetCode,
            Name = (item.Name ?? "").Trim(),
            Sequence = targetSequence,
            IsFirstStation = item.IsFirstStation,
            IsLastStation = item.IsLastStation,
            Enabled = item.Enabled,
            TriggerAddress = item.TriggerAddress ?? "",
            TriggerValue = item.TriggerValue,
            DeviceStateAddress = item.DeviceStateAddress ?? "",
            DeviceStateMapJson = item.DeviceStateMapJson ?? "",
            HeartbeatAddress = item.HeartbeatAddress ?? "",
            EventIdAddress = item.EventIdAddress ?? "",
            ConfirmationRequestAddress = item.ConfirmationRequestAddress ?? "",
            ConfirmationAckAddress = item.ConfirmationAckAddress ?? "",
            PalletCodeAddress = item.PalletCodeAddress ?? "",
            PalletCodeLength = item.PalletCodeLength > 0 ? item.PalletCodeLength : 16,
            PalletCodeDataType = item.PalletCodeDataType,
            PositionCount = item.PositionCount > 0 ? item.PositionCount : 1,
            DataFilePath = item.DataFilePath ?? "",
            DataFileFormat = item.DataFileFormat,
            DataFileEventField = item.DataFileEventField ?? "",
            DataFileStabilityWindowMs = item.DataFileStabilityWindowMs,
            DataFileMaxAgeMs = item.DataFileMaxAgeMs,
            AcquisitionStrategyJson = item.AcquisitionStrategyJson ?? "",
            Positions = (item.Positions ?? [])
                .Select(p => new ProductPositionDefinition
                {
                    Index = p.Index > 0 ? p.Index : 1,
                    Name = string.IsNullOrWhiteSpace(p.Name) ? "产品" : p.Name,
                    OccupiedAddress = p.OccupiedAddress
                })
                .ToList()
        };

        if (station.Positions.Count == 0)
        {
            station.Positions.Add(new ProductPositionDefinition { Index = 1, Name = "产品" });
        }

        var tagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in item.Tags ?? [])
        {
            var tagName = (t.Name ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(tagName) && !tagNames.Add(tagName))
            {
                issues.Add(new StationConfigIssue(StationIssueSeverity.Error, "点位", targetCode, $"工站 {targetCode} 存在重复点位名称 {tagName}"));
            }

            station.Tags.Add(new TagDefinition
            {
                Name = tagName,
                Address = t.Address ?? "",
                DataType = t.DataType,
                Length = t.Length,
                Scale = t.Scale,
                Offset = t.Offset,
                Unit = t.Unit,
                Purpose = t.Purpose,
                LowerLimit = t.LowerLimit,
                UpperLimit = t.UpperLimit,
                WarningLowerLimit = t.WarningLowerLimit,
                WarningUpperLimit = t.WarningUpperLimit,
                TargetValue = t.TargetValue,
                EvaluationMode = t.EvaluationMode,
                MatchValue = t.MatchValue,
                MatchSetJson = t.MatchSetJson,
                StatusCodeMapJson = t.StatusCodeMapJson,
                IsRequired = t.IsRequired,
                PositionIndex = t.PositionIndex > 0 ? t.PositionIndex : 1,
                Enabled = t.Enabled,
                Source = t.Source,
                Expression = t.Expression,
                ConditionExpression = t.ConditionExpression,
                CalibrationJson = t.CalibrationJson,
                InvalidValues = t.InvalidValues,
                RawPrecision = t.RawPrecision,
                StoragePrecision = t.StoragePrecision,
                DisplayPrecision = t.DisplayPrecision,
                SpcRuleMask = t.SpcRuleMask,
                ConfigVersion = 1
            });
        }

        foreach (var c in item.Curves ?? [])
        {
            station.Curves.Add(new CurveDefinition
            {
                Code = (c.Code ?? "").Trim(),
                Name = (c.Name ?? "").Trim(),
                PointCount = c.PointCount,
                PositionIndex = c.PositionIndex > 0 ? c.PositionIndex : 1,
                Enabled = c.Enabled,
                Series = (c.Series ?? []).Select(sr => new CurveSeries
                {
                    Role = sr.Role,
                    Name = sr.Name ?? "",
                    StartAddress = sr.StartAddress ?? "",
                    DataType = sr.DataType,
                    Scale = sr.Scale,
                    Offset = sr.Offset,
                    Unit = sr.Unit
                }).ToList(),
                Criteria = (c.Criteria ?? []).Select(cr => new CurveCriterion
                {
                    SeriesName = cr.SeriesName ?? "",
                    Enabled = cr.Enabled,
                    PeakMin = cr.PeakMin,
                    PeakMax = cr.PeakMax,
                    MeanMin = cr.MeanMin,
                    MeanMax = cr.MeanMax,
                    AreaMin = cr.AreaMin,
                    AreaMax = cr.AreaMax,
                    RiseSlopeMin = cr.RiseSlopeMin,
                    RiseSlopeMax = cr.RiseSlopeMax,
                    HoldSlopeMin = cr.HoldSlopeMin,
                    HoldSlopeMax = cr.HoldSlopeMax,
                    FallRatioMax = cr.FallRatioMax,
                    MaxStepMax = cr.MaxStepMax,
                    StdDevMax = cr.StdDevMax,
                    OscillationMax = cr.OscillationMax
                }).ToList()
            });
        }

        var links = new List<StationAlarmTagLink>();
        foreach (var a in item.Alarms ?? [])
        {
            var alarm = new StationAlarmDefinition
            {
                Name = (a.Name ?? "").Trim(),
                Enabled = a.Enabled,
                PlcAddress = a.PlcAddress,
                TriggerWhenTrue = a.TriggerWhenTrue,
                Severity = a.Severity,
                Compare = a.Compare,
                Limit = a.Limit,
                SampleIntervalMs = a.SampleIntervalMs > 0 ? a.SampleIntervalMs : 2000,
                Remark = a.Remark
            };

            var linkedTagName = (a.TagName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(alarm.PlcAddress) && !string.IsNullOrWhiteSpace(linkedTagName) && !tagNames.Contains(linkedTagName))
            {
                issues.Add(new StationConfigIssue(
                    StationIssueSeverity.Error,
                    "报警",
                    targetCode,
                    $"报警「{alarm.Name}」关联的点位「{linkedTagName}」不存在"));
            }

            station.Alarms.Add(alarm);
            links.Add(new StationAlarmTagLink(alarm, linkedTagName));
        }

        return (station, links, issues);
    }

    private static string GenerateUniqueCode(string baseCode, HashSet<string> usedCodes)
    {
        for (var i = 1; i < 1000; i++)
        {
            var candidate = $"{baseCode}_IMP{i}";
            if (!usedCodes.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{baseCode}_{Guid.NewGuid().ToString("N")[..4]}";
    }

    private static int NextAvailableSequence(HashSet<int> usedSequences)
    {
        var max = usedSequences.Count == 0 ? 0 : usedSequences.Max();
        var next = ((max / 10) + 1) * 10;
        while (usedSequences.Contains(next))
        {
            next += 10;
        }

        return next;
    }
}
