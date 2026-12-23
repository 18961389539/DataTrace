using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

public sealed record StationTemplateDefinition(
    string Key,
    string Name,
    string Description,
    IReadOnlyList<string> TagSummary,
    IReadOnlyList<string> CurveSummary);

/// <summary>
/// 常用工艺工站模板库：压装、拧紧、气密、视觉、性能测试。
/// 模板只生成地址相对布局与合理的默认限值，不依赖在线 PLC 连接，可在离线状态完成工程配置。
/// </summary>
public static class StationTemplateLibrary
{
    public const int SlotSpan = 400;

    public static IReadOnlyList<StationTemplateDefinition> Templates { get; } =
    [
        new(
            "press_fit",
            "压装模板",
            "压力、位移、保压时间与最终位置，附带压装曲线与压力超限报警。",
            ["压力 (Float)", "位移 (Float)", "保压时间 (Int16)", "最终位置 (Float)"],
            ["压装曲线：Y 压力 / X 位移，50 点"]),
        new(
            "tightening",
            "拧紧模板",
            "扭矩、角度、转速与结果码，附带拧紧曲线与扭矩超限报警。",
            ["扭矩 (Float)", "角度 (Float)", "转速 (Int16)", "结果码 (Int16)"],
            ["拧紧曲线：Y 扭矩 / X 角度，50 点"]),
        new(
            "leak_test",
            "气密模板",
            "测试压力、泄漏量与测试时间，附带气密曲线与泄漏量超限报警。",
            ["测试压力 (Float)", "泄漏量 (Float)", "测试时间 (Int16)"],
            ["气密曲线：Y 泄漏量 / X 时间，50 点"]),
        new(
            "vision",
            "视觉模板",
            "检测结果、缺陷数量与 XY 定位坐标，附带缺陷数量超限报警。",
            ["检测结果 (Int16)", "缺陷数量 (Int16)", "定位 X (Float)", "定位 Y (Float)"],
            []),
        new(
            "performance",
            "性能测试模板",
            "电压、电流、功率、转速与温度，附带性能曲线与电流超限报警。",
            ["电压 (Float)", "电流 (Float)", "功率 (Float)", "转速 (Int16)", "温度 (Float)"],
            ["性能测试曲线：Y 电流 / X 电压，50 点"])
    ];

    public static StationTemplateDefinition? Find(string key)
        => Templates.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>按同 PLC 已占用地址估算一个不会立即可见的模板基准地址（400 字对齐）。</summary>
    public static int SuggestBaseOffset(IReadOnlyList<Station> existingStations, PlcConnection connection)
    {
        var brand = connection.Brand;
        var peers = existingStations.Where(station => station.PlcConnectionId == connection.Id).ToList();
        var usages = PlcAddressConflictAnalyzer.CollectUsages(brand, null, [], null, peers, connection);
        var maxOffset = usages.Count == 0 ? 0 : usages.Max(usage => usage.Occupancy.EndOffset);
        var candidate = maxOffset <= 0
            ? PlcAddressDefaults.HandshakeBase
            : ((maxOffset + SlotSpan) / SlotSpan) * SlotSpan;
        if (candidate < PlcAddressDefaults.HandshakeBase)
        {
            candidate = PlcAddressDefaults.HandshakeBase;
        }

        return candidate > 60000 ? PlcAddressDefaults.HandshakeBase : candidate;
    }

    public static StationBlueprint Create(
        string templateKey,
        PlcConnection connection,
        string code,
        string name,
        int sequence,
        int baseOffset)
    {
        var issues = new List<StationConfigIssue>();
        var changes = new List<StationAddressChange>();
        var alarmLinks = new List<StationAlarmTagLink>();
        var station = new Station
        {
            PlcConnectionId = connection.Id,
            Code = code.Trim(),
            Name = name.Trim(),
            Sequence = sequence,
            TriggerAddress = Relative(connection.Brand, baseOffset, 0, PlcDataType.Int16, 0, code, issues, changes),
            TriggerValue = 1,
            PalletCodeAddress = Relative(connection.Brand, baseOffset, 10, PlcDataType.String, 16, code, issues, changes),
            PalletCodeLength = 16,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = true
        };
        station.Positions.Add(new ProductPositionDefinition
        {
            Index = 1,
            Name = "产品",
            OccupiedAddress = Relative(connection.Brand, baseOffset, 30, PlcDataType.Int16, 0, code, issues, changes)
        });

        var brand = connection.Brand;
        var tags = new List<TagDefinition>();
        var curves = new List<CurveDefinition>();
        var alarms = new List<StationAlarmDefinition>();

        void AddTag(
            string tagName,
            int relativeOffset,
            PlcDataType dataType,
            string? unit,
            double? lower,
            double? upper,
            TagPurpose purpose = TagPurpose.QualityMeasurement,
            int length = 0)
        {
            tags.Add(new TagDefinition
            {
                Name = tagName,
                Address = Relative(brand, baseOffset, relativeOffset, dataType, length, code, issues, changes),
                DataType = dataType,
                Length = length,
                Scale = 1,
                Offset = 0,
                Unit = unit,
                Purpose = purpose,
                LowerLimit = lower,
                UpperLimit = upper,
                IsRequired = true,
                PositionIndex = 1,
                Enabled = true,
                Source = TagDataSource.Plc
            });
        }

        void AddCurve(
            string curveCode,
            string curveName,
            string yName,
            string yUnit,
            string xName,
            string xUnit,
            int yOffset,
            int xOffset)
        {
            var curve = new CurveDefinition
            {
                Code = curveCode,
                Name = curveName,
                PointCount = 50,
                PositionIndex = 1,
                Enabled = true
            };
            curve.Series.Add(new CurveSeries
            {
                Name = yName,
                Role = SeriesRole.Y,
                StartAddress = Relative(brand, baseOffset, yOffset, PlcDataType.Float, 0, code, issues, changes),
                DataType = PlcDataType.Float,
                StrideWords = 2,
                Scale = 1,
                Unit = yUnit
            });
            curve.Series.Add(new CurveSeries
            {
                Name = xName,
                Role = SeriesRole.X,
                StartAddress = Relative(brand, baseOffset, xOffset, PlcDataType.Float, 0, code, issues, changes),
                DataType = PlcDataType.Float,
                StrideWords = 2,
                Scale = 1,
                Unit = xUnit
            });
            curves.Add(curve);
        }

        void AddAlarm(string alarmName, string tagName, StationAlarmCompare compare, double limit)
        {
            var alarm = new StationAlarmDefinition
            {
                Name = alarmName,
                Enabled = true,
                Compare = compare,
                Limit = limit,
                SampleIntervalMs = 2000,
                Remark = "模板预置阈值，请按现场工艺调整"
            };
            alarms.Add(alarm);
            alarmLinks.Add(new StationAlarmTagLink(alarm, tagName));
        }

        switch (templateKey)
        {
            case "press_fit":
                AddTag("压力", 40, PlcDataType.Float, "kN", 0, 50);
                AddTag("位移", 42, PlcDataType.Float, "mm", 0, 100);
                AddTag("保压时间", 44, PlcDataType.Int16, "s", 0, 30);
                AddTag("最终位置", 46, PlcDataType.Float, "mm", 0, 60);
                AddCurve("PRESS_CURVE", "压装曲线", "压力", "kN", "位移", "mm", 100, 250);
                AddAlarm("压力过高", "压力", StationAlarmCompare.Above, 50);
                break;
            case "tightening":
                AddTag("扭矩", 40, PlcDataType.Float, "N·m", 0, 100);
                AddTag("角度", 42, PlcDataType.Float, "°", 0, 720);
                AddTag("转速", 44, PlcDataType.Int16, "rpm", 0, 3000);
                AddTag("结果码", 45, PlcDataType.Int16, null, null, null, TagPurpose.DiscreteResult);
                AddCurve("TIGHTEN_CURVE", "拧紧曲线", "扭矩", "N·m", "角度", "°", 100, 250);
                AddAlarm("扭矩过高", "扭矩", StationAlarmCompare.Above, 100);
                break;
            case "leak_test":
                AddTag("测试压力", 40, PlcDataType.Float, "kPa", 0, 100);
                AddTag("泄漏量", 42, PlcDataType.Float, "Pa", 0, 100);
                AddTag("测试时间", 44, PlcDataType.Int16, "s", 0, 120);
                AddCurve("LEAK_CURVE", "气密曲线", "泄漏量", "Pa", "时间", "s", 100, 250);
                AddAlarm("泄漏量过高", "泄漏量", StationAlarmCompare.Above, 100);
                break;
            case "vision":
                AddTag("检测结果", 40, PlcDataType.Int16, null, null, null, TagPurpose.DiscreteResult);
                AddTag("缺陷数量", 41, PlcDataType.Int16, "个", 0, 100);
                AddTag("定位X", 42, PlcDataType.Float, "mm", 0, 500);
                AddTag("定位Y", 44, PlcDataType.Float, "mm", 0, 500);
                AddAlarm("缺陷数量过高", "缺陷数量", StationAlarmCompare.Above, 5);
                break;
            case "performance":
                AddTag("电压", 40, PlcDataType.Float, "V", 0, 24);
                AddTag("电流", 42, PlcDataType.Float, "A", 0, 5);
                AddTag("功率", 44, PlcDataType.Float, "W", 0, 120);
                AddTag("转速", 46, PlcDataType.Int16, "rpm", 0, 10000);
                AddTag("温度", 48, PlcDataType.Float, "°C", 0, 80);
                AddCurve("PERF_CURVE", "性能测试曲线", "电流", "A", "电压", "V", 100, 250);
                AddAlarm("电流过高", "电流", StationAlarmCompare.Above, 5);
                break;
            default:
                issues.Add(new StationConfigIssue(
                    StationIssueSeverity.Error, "模板", code, $"未知工站模板：{templateKey}"));
                break;
        }

        station.Tags = tags;
        station.Curves = curves;
        station.Alarms = alarms;

        return new StationBlueprint
        {
            Station = station,
            AlarmTagLinks = alarmLinks,
            AddressChanges = changes,
            Issues = issues
        };
    }

    private static string Relative(
        PlcBrand brand,
        int baseOffset,
        int relativeOffset,
        PlcDataType dataType,
        int stringLength,
        string code,
        List<StationConfigIssue> issues,
        List<StationAddressChange> changes)
    {
        var address = StationBlueprintBuilder.RelativeAddress(
            brand, baseOffset, relativeOffset, dataType, stringLength, out var error);
        if (error is not null)
        {
            issues.Add(new StationConfigIssue(
                StationIssueSeverity.Error,
                "模板地址",
                code,
                $"基准偏移 {baseOffset} + 相对偏移 {relativeOffset} 生成失败：{error}"));
        }

        changes.Add(new StationAddressChange("模板", $"相对偏移 +{relativeOffset}", $"0", address));
        return address;
    }
}
