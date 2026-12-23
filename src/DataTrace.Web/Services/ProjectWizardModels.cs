using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Web.Services;

public sealed class ProjectWizardDraft
{
    public int CurrentStep { get; set; }
    public string TemplateKey { get; set; } = "tightening";
    public string ProjectName { get; set; } = "产线采集项目";
    public string CodePrefix { get; set; } = "ST";
    public int StationCount { get; set; } = 1;

    public bool UseExistingPlc { get; set; }
    public int? ExistingPlcId { get; set; }
    public string PlcName { get; set; } = "主控 PLC";
    public PlcBrand PlcBrand { get; set; } = PlcBrand.Simulator;
    public string PlcHost { get; set; } = "127.0.0.1";
    public int PlcPort { get; set; } = 6000;
    public int PlcTimeoutMs { get; set; } = 2000;
    public FloatWordOrder PlcWordOrder { get; set; } = FloatWordOrder.CDAB;
    public int PlcMergeGapWords { get; set; } = 16;
    public string PlcExtra { get; set; } = "";
    public bool PlcEnabled { get; set; } = true;
    public string PlcHeartbeatAddress { get; set; } = "";
    public int PlcHeartbeatIntervalMs { get; set; } = 1000;

    public AcquisitionStrategyKind StrategyKind { get; set; } = AcquisitionStrategyKind.PlcTriggered;
    public int StrategyIntervalMs { get; set; } = 500;
    public double StrategyChangeDeadband { get; set; } = 0.1;
    public bool StrategyIncludeCurves { get; set; } = true;
    public bool StrategyIncludeAlarms { get; set; } = true;
    public bool StrategyIncludeProductInfo { get; set; } = true;

    public List<WizardStationDraft> Stations { get; set; } = [];

    public bool ConnectionTested { get; set; }
    public bool ConnectionTestOk { get; set; }
    public string? ConnectionTestMessage { get; set; }
    public bool OfflineConfirmed { get; set; }
    public bool TrialReadExecuted { get; set; }
    public bool SimulationExecuted { get; set; }
}

public sealed class WizardStationDraft
{
    public string Code { get; set; } = "ST10";
    public string Name { get; set; } = "工站 1";
    public int Sequence { get; set; } = 10;
    public bool IsFirstStation { get; set; }
    public bool IsLastStation { get; set; }
    public string TriggerAddress { get; set; } = "D1000";
    public short TriggerValue { get; set; } = 1;
    public string PalletCodeAddress { get; set; } = "D1010";
    public int PalletCodeLength { get; set; } = 16;
    public PlcDataType PalletCodeDataType { get; set; } = PlcDataType.String;
    public string OccupiedAddress { get; set; } = "D1030";
    public string DataFilePath { get; set; } = "";
    public DataFileFormat DataFileFormat { get; set; } = DataFileFormat.Json;
    public List<WizardTagDraft> Tags { get; set; } = [];
    public List<WizardCurveDraft> Curves { get; set; } = [];
    public List<WizardAlarmDraft> Alarms { get; set; } = [];
}

public sealed class WizardTagDraft
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public PlcDataType DataType { get; set; } = PlcDataType.Float;
    public int Length { get; set; }
    public double Scale { get; set; } = 1;
    public double Offset { get; set; }
    public string? Unit { get; set; }
    public TagPurpose Purpose { get; set; } = TagPurpose.QualityMeasurement;
    public double? LowerLimit { get; set; }
    public double? UpperLimit { get; set; }
    public double? WarningLowerLimit { get; set; }
    public double? WarningUpperLimit { get; set; }
    public double? TargetValue { get; set; }
    public bool IsRequired { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public TagDataSource Source { get; set; } = TagDataSource.Plc;
}

public sealed class WizardCurveDraft
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int PointCount { get; set; } = 50;
    public List<WizardCurveSeriesDraft> Series { get; set; } = [];
}

public sealed class WizardCurveSeriesDraft
{
    public string Name { get; set; } = "";
    public SeriesRole Role { get; set; }
    public string StartAddress { get; set; } = "";
    public PlcDataType DataType { get; set; } = PlcDataType.Float;
    public int StrideWords { get; set; } = 2;
    public double Scale { get; set; } = 1;
    public string? Unit { get; set; }
}

public sealed class WizardAlarmDraft
{
    public string Name { get; set; } = "";
    public string TagName { get; set; } = "";
    public StationAlarmCompare Compare { get; set; } = StationAlarmCompare.Above;
    public double? Limit { get; set; }
    public int SampleIntervalMs { get; set; } = 2000;
    public bool Enabled { get; set; } = true;
    public string? Remark { get; set; }
}

public sealed record WizardTagSimValue(
    string Name,
    string Address,
    string ValueDisplay,
    bool Passed,
    string StatusText);

public sealed record WizardStationSimResult(
    string StationCode,
    string StationName,
    string TriggerAddress,
    bool Passed,
    IReadOnlyList<WizardTagSimValue> TagValues,
    IReadOnlyList<string> TriggeredAlarms,
    string TraceSummary);

public sealed record WizardSimulationRunResult(
    string PalletCode,
    DateTime ExecutedAt,
    bool OverallPassed,
    IReadOnlyList<WizardStationSimResult> Stations);

public static class ProjectWizardDraftHelper
{
    public const string DraftKey = "wizard:project-setup";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string Serialize(ProjectWizardDraft draft)
        => JsonSerializer.Serialize(draft, JsonOptions);

    public static ProjectWizardDraft? Deserialize(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ProjectWizardDraft>(json, JsonOptions);

    public static PlcConnection BuildPlcEntity(ProjectWizardDraft draft, IReadOnlyList<PlcConnection> existingPlcs)
    {
        if (draft.UseExistingPlc && draft.ExistingPlcId is { } existingId)
        {
            var existing = existingPlcs.FirstOrDefault(p => p.Id == existingId);
            if (existing is not null)
            {
                return existing;
            }
        }

        var plc = new PlcConnection
        {
            Id = 0,
            Name = string.IsNullOrWhiteSpace(draft.PlcName) ? "新建项目 PLC" : draft.PlcName.Trim(),
            Brand = draft.PlcBrand,
            Host = string.IsNullOrWhiteSpace(draft.PlcHost) ? "127.0.0.1" : draft.PlcHost.Trim(),
            Port = draft.PlcPort is > 0 and <= 65535 ? draft.PlcPort : StationTemplateLibrary.DefaultPlcSettings(draft.PlcBrand).DefaultPort,
            TimeoutMs = Math.Clamp(draft.PlcTimeoutMs, 200, 30000),
            FloatWordOrder = draft.PlcWordOrder,
            MergeGapWords = Math.Clamp(draft.PlcMergeGapWords, 1, 512),
            Extra = draft.PlcExtra?.Trim() ?? "",
            Enabled = draft.PlcEnabled
        };

        if (!string.IsNullOrWhiteSpace(draft.PlcHeartbeatAddress))
        {
            plc.Heartbeat = new HeartbeatSettings
            {
                Address = draft.PlcHeartbeatAddress.Trim(),
                IntervalMs = Math.Clamp(draft.PlcHeartbeatIntervalMs, 100, 60000),
                Mode = HeartbeatMode.Increment,
                Enabled = true
            };
        }

        return plc;
    }

    public static void PopulateStationsFromTemplate(
        ProjectWizardDraft draft,
        PlcConnection plc,
        IReadOnlyList<Station> existingStations)
    {
        var baseOffset = StationTemplateLibrary.SuggestBaseOffset(existingStations, plc);
        var startSeq = existingStations.Count == 0 ? 10 : existingStations.Max(s => s.Sequence) + 10;
        var count = string.Equals(draft.TemplateKey, "multi_station_line", StringComparison.OrdinalIgnoreCase)
            ? Math.Clamp(draft.StationCount < 2 ? 4 : draft.StationCount, 2, 12)
            : Math.Clamp(draft.StationCount < 1 ? 1 : draft.StationCount, 1, 12);

        draft.StationCount = count;
        var blueprints = StationTemplateLibrary.CreateProjectBlueprints(
            draft.TemplateKey,
            plc,
            draft.CodePrefix,
            draft.ProjectName,
            startSeq,
            baseOffset,
            count);

        var strategy = StationTemplateLibrary.RecommendAcquisitionStrategy(draft.TemplateKey);
        draft.StrategyKind = strategy.Kind;
        draft.StrategyIntervalMs = strategy.IntervalMs;

        draft.Stations = blueprints.Select(ToStationDraft).ToList();
    }

    public static WizardStationDraft ToStationDraft(StationBlueprint blueprint)
    {
        var s = blueprint.Station;
        var alarmTagMap = blueprint.AlarmTagLinks
            .GroupBy(l => l.Alarm.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().TagName, StringComparer.OrdinalIgnoreCase);

        return new WizardStationDraft
        {
            Code = s.Code,
            Name = s.Name,
            Sequence = s.Sequence,
            IsFirstStation = s.IsFirstStation,
            IsLastStation = s.IsLastStation,
            TriggerAddress = s.TriggerAddress,
            TriggerValue = s.TriggerValue,
            PalletCodeAddress = s.PalletCodeAddress,
            PalletCodeLength = s.PalletCodeLength,
            PalletCodeDataType = s.PalletCodeDataType,
            OccupiedAddress = s.Positions.FirstOrDefault()?.OccupiedAddress ?? "",
            DataFilePath = s.DataFilePath,
            DataFileFormat = s.DataFileFormat,
            Tags = s.Tags.Select(t => new WizardTagDraft
            {
                Name = t.Name,
                Address = t.Address,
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
                IsRequired = t.IsRequired,
                Enabled = t.Enabled,
                Source = t.Source
            }).ToList(),
            Curves = s.Curves.Select(c => new WizardCurveDraft
            {
                Code = c.Code,
                Name = c.Name,
                PointCount = c.PointCount,
                Series = c.Series.Select(cs => new WizardCurveSeriesDraft
                {
                    Name = cs.Name,
                    Role = cs.Role,
                    StartAddress = cs.StartAddress,
                    DataType = cs.DataType,
                    StrideWords = cs.StrideWords,
                    Scale = cs.Scale,
                    Unit = cs.Unit
                }).ToList()
            }).ToList(),
            Alarms = s.Alarms.Select(a => new WizardAlarmDraft
            {
                Name = a.Name,
                TagName = alarmTagMap.TryGetValue(a.Name, out var tagName) ? tagName : "",
                Compare = a.Compare,
                Limit = a.Limit,
                SampleIntervalMs = a.SampleIntervalMs,
                Enabled = a.Enabled,
                Remark = a.Remark
            }).ToList()
        };
    }

    public static List<StationBlueprint> BuildBlueprints(
        ProjectWizardDraft draft,
        PlcConnection plc,
        AppConfigurationSnapshot snapshot)
    {
        var strategy = new AcquisitionStrategyConfig
        {
            Kind = draft.StrategyKind,
            IntervalMs = Math.Clamp(draft.StrategyIntervalMs, 100, 3600000),
            ChangeDeadband = Math.Max(0, draft.StrategyChangeDeadband),
            IncludeCurves = draft.StrategyIncludeCurves,
            IncludeAlarms = draft.StrategyIncludeAlarms,
            IncludeProductInfo = draft.StrategyIncludeProductInfo,
            Note = $"由向导配置（{StationTemplateLibrary.Find(draft.TemplateKey)?.Name ?? draft.TemplateKey}）"
        };

        var strategyJson = strategy.Kind == AcquisitionStrategyKind.PlcTriggered
            ? ""
            : AcquisitionStrategyConfig.Serialize(strategy);

        var rawBlueprints = new List<StationBlueprint>(draft.Stations.Count);
        foreach (var st in draft.Stations)
        {
            var station = new Station
            {
                PlcConnectionId = plc.Id,
                Code = st.Code.Trim(),
                Name = st.Name.Trim(),
                Sequence = st.Sequence,
                IsFirstStation = st.IsFirstStation,
                IsLastStation = st.IsLastStation,
                TriggerAddress = st.TriggerAddress.Trim(),
                TriggerValue = st.TriggerValue,
                PalletCodeAddress = st.PalletCodeAddress.Trim(),
                PalletCodeLength = Math.Clamp(st.PalletCodeLength, 1, 64),
                PalletCodeDataType = st.PalletCodeDataType,
                PositionCount = 1,
                Enabled = true,
                DataFilePath = st.DataFilePath?.Trim() ?? "",
                DataFileFormat = st.DataFileFormat,
                AcquisitionStrategyJson = strategyJson
            };
            station.Positions.Add(new ProductPositionDefinition
            {
                Index = 1,
                Name = "产品",
                OccupiedAddress = st.OccupiedAddress.Trim()
            });

            foreach (var tag in st.Tags)
            {
                station.Tags.Add(new TagDefinition
                {
                    Name = tag.Name.Trim(),
                    Address = tag.Address.Trim(),
                    DataType = tag.DataType,
                    Length = tag.Length,
                    Scale = tag.Scale == 0 ? 1 : tag.Scale,
                    Offset = tag.Offset,
                    Unit = string.IsNullOrWhiteSpace(tag.Unit) ? null : tag.Unit.Trim(),
                    Purpose = tag.Purpose,
                    LowerLimit = tag.LowerLimit,
                    UpperLimit = tag.UpperLimit,
                    WarningLowerLimit = tag.WarningLowerLimit,
                    WarningUpperLimit = tag.WarningUpperLimit,
                    TargetValue = tag.TargetValue,
                    IsRequired = tag.IsRequired,
                    PositionIndex = 1,
                    Enabled = tag.Enabled,
                    Source = tag.Source
                });
            }

            foreach (var curve in st.Curves)
            {
                var curveEntity = new CurveDefinition
                {
                    Code = curve.Code.Trim(),
                    Name = curve.Name.Trim(),
                    PointCount = Math.Clamp(curve.PointCount, 10, 5000),
                    PositionIndex = 1,
                    Enabled = true
                };
                foreach (var series in curve.Series)
                {
                    curveEntity.Series.Add(new CurveSeries
                    {
                        Name = series.Name.Trim(),
                        Role = series.Role,
                        StartAddress = series.StartAddress.Trim(),
                        DataType = series.DataType,
                        StrideWords = Math.Max(1, series.StrideWords),
                        Scale = series.Scale == 0 ? 1 : series.Scale,
                        Unit = series.Unit
                    });
                }
                station.Curves.Add(curveEntity);
            }

            var alarmLinks = new List<StationAlarmTagLink>();
            foreach (var alarm in st.Alarms)
            {
                var alarmEntity = new StationAlarmDefinition
                {
                    Name = alarm.Name.Trim(),
                    Enabled = alarm.Enabled,
                    Compare = alarm.Compare,
                    Limit = alarm.Limit,
                    SampleIntervalMs = Math.Clamp(alarm.SampleIntervalMs, 200, 60000),
                    Remark = alarm.Remark
                };
                station.Alarms.Add(alarmEntity);
                if (!string.IsNullOrWhiteSpace(alarm.TagName))
                {
                    alarmLinks.Add(new StationAlarmTagLink(alarmEntity, alarm.TagName.Trim()));
                }
            }

            rawBlueprints.Add(new StationBlueprint
            {
                Station = station,
                AlarmTagLinks = alarmLinks
            });
        }

        // 统一按品牌规则和现有快照做合法性与地址冲突检查
        var tempPlcList = snapshot.PlcConnections.ToList();
        if (plc.Id == 0)
        {
            tempPlcList.Add(plc);
        }

        var peerCandidates = rawBlueprints.Select(bp => bp.Station).ToList();
        var duplicateCodes = peerCandidates
            .GroupBy(s => s.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allConflicts = StationAddressConflictScanner.ScanBatch(plc, peerCandidates, snapshot.Stations);
        var checkedList = new List<StationBlueprint>(rawBlueprints.Count);
        foreach (var bp in rawBlueprints)
        {
            var inspection = StationConfigInspector.Inspect(
                bp.Station,
                snapshot.Stations,
                tempPlcList,
                snapshot.Recipes);
            var issues = inspection.Issues.ToList();
            if (duplicateCodes.Contains(bp.Station.Code.Trim()))
            {
                issues.Add(new StationConfigIssue(
                    StationIssueSeverity.Error,
                    "基本参数",
                    bp.Station.Code,
                    $"本批次内工站编码 {bp.Station.Code.Trim()} 重复"));
            }
            var stationConflicts = allConflicts
                .Where(c => string.Equals(c.StationCode, bp.Station.Code, StringComparison.OrdinalIgnoreCase))
                .ToList();
            checkedList.Add(bp.WithChecks(issues, stationConflicts));
        }

        return checkedList;
    }

    public static WizardSimulationRunResult RunDryRunSimulation(
        ProjectWizardDraft draft,
        string palletCode,
        bool injectNg = false)
    {
        var code = string.IsNullOrWhiteSpace(palletCode) ? $"SIM-{DateTime.Now:HHmmss}" : palletCode.Trim();
        var stationResults = new List<WizardStationSimResult>(draft.Stations.Count);
        var overallPassed = true;

        for (var sIdx = 0; sIdx < draft.Stations.Count; sIdx++)
        {
            var st = draft.Stations[sIdx];
            var tagValues = new List<WizardTagSimValue>();
            var triggeredAlarms = new List<string>();
            var stationPassed = true;

            for (var tIdx = 0; tIdx < st.Tags.Count; tIdx++)
            {
                var tag = st.Tags[tIdx];
                if (!tag.Enabled)
                {
                    continue;
                }

                double sample;
                if (tag.Purpose == TagPurpose.DiscreteResult)
                {
                    sample = injectNg && tIdx == 0 ? 2 : 1;
                }
                else if (tag.TargetValue is { } target)
                {
                    sample = injectNg && tIdx == 0 && tag.UpperLimit is { } hi ? hi + 5 : target;
                }
                else if (tag.LowerLimit is { } lo && tag.UpperLimit is { } hi)
                {
                    sample = injectNg && tIdx == 0 ? hi + Math.Max(1, (hi - lo) * 0.1) : Math.Round((lo + hi) / 2.0, 2);
                }
                else if (tag.UpperLimit is { } onlyHi)
                {
                    sample = injectNg && tIdx == 0 ? onlyHi + 5 : Math.Round(onlyHi * 0.6, 2);
                }
                else if (tag.LowerLimit is { } onlyLo)
                {
                    sample = injectNg && tIdx == 0 ? onlyLo - 5 : Math.Round(onlyLo * 1.2, 2);
                }
                else
                {
                    sample = 10.0 + tIdx;
                }

                var tagOk = true;
                if (tag.Purpose == TagPurpose.DiscreteResult && sample != 1)
                {
                    tagOk = false;
                }
                else if (tag.LowerLimit is { } min && sample < min)
                {
                    tagOk = false;
                }
                else if (tag.UpperLimit is { } max && sample > max)
                {
                    tagOk = false;
                }

                if (!tagOk)
                {
                    stationPassed = false;
                }

                foreach (var alarm in st.Alarms.Where(a =>
                             a.Enabled && string.Equals(a.TagName, tag.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (alarm.Limit is { } alarmLimit &&
                        ((alarm.Compare == StationAlarmCompare.Above && sample > alarmLimit) ||
                         (alarm.Compare == StationAlarmCompare.Below && sample < alarmLimit)))
                    {
                        triggeredAlarms.Add($"{alarm.Name}（实测 {sample:0.##}）");
                    }
                }

                var display = tag.DataType == PlcDataType.Int16
                    ? $"{Math.Round(sample):0}{(string.IsNullOrWhiteSpace(tag.Unit) ? "" : $" {tag.Unit}")}"
                    : $"{sample:0.##}{(string.IsNullOrWhiteSpace(tag.Unit) ? "" : $" {tag.Unit}")}";

                tagValues.Add(new WizardTagSimValue(
                    tag.Name,
                    tag.Address,
                    display,
                    tagOk,
                    tagOk ? "OK" : "NG"));
            }

            if (!stationPassed)
            {
                overallPassed = false;
            }

            var traceSummary = $"托盘 {code} 在 {st.Code}（{st.Name}）完成触发读取与质量判定："
                               + $"{(stationPassed ? "合格 OK" : "不合格 NG")}，采集 {tagValues.Count} 个点位"
                               + (st.Curves.Count > 0 ? $"、{st.Curves.Count} 条曲线" : "");

            stationResults.Add(new WizardStationSimResult(
                st.Code,
                st.Name,
                st.TriggerAddress,
                stationPassed,
                tagValues,
                triggeredAlarms,
                traceSummary));
        }

        return new WizardSimulationRunResult(code, DateTime.Now, overallPassed, stationResults);
    }
}
