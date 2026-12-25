using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

public sealed record StationTemplateDefinition(
    string Key,
    string Name,
    string Description,
    IReadOnlyList<string> TagSummary,
    IReadOnlyList<string> CurveSummary,
    bool IsMultiStation = false,
    AcquisitionStrategyKind RecommendedStrategy = AcquisitionStrategyKind.PlcTriggered,
    string? EquipmentName = null)
{
    public string EquipmentDisplayName => string.IsNullOrWhiteSpace(EquipmentName) ? Name : EquipmentName;
}

public sealed record PlcBrandDefaults(
    PlcBrand Brand,
    string DisplayName,
    string DefaultHost,
    int DefaultPort,
    int DefaultTimeoutMs,
    FloatWordOrder DefaultWordOrder,
    int DefaultMergeGapWords,
    string DefaultExtra);

/// <summary>
/// 常用工艺工站模板库：拧紧、压装、气密、电性能、视觉、吸尘器性能、多工站装配线、单工站独立测试设备。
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
            ["压装曲线：Y 压力 / X 位移，50 点"],
            EquipmentName: "压装设备"),
        new(
            "tightening",
            "拧紧模板",
            "扭矩、角度、转速与结果码，附带拧紧曲线与扭矩超限报警。",
            ["扭矩 (Float)", "角度 (Float)", "转速 (Int16)", "结果码 (Int16)"],
            ["拧紧曲线：Y 扭矩 / X 角度，50 点"],
            EquipmentName: "拧紧设备"),
        new(
            "leak_test",
            "气密模板",
            "测试压力、泄漏量与测试时间，附带气密曲线与泄漏量超限报警。",
            ["测试压力 (Float)", "泄漏量 (Float)", "测试时间 (Int16)"],
            ["气密曲线：Y 泄漏量 / X 时间，50 点"],
            EquipmentName: "气密性测试设备"),
        new(
            "electrical_test",
            "电性能测试设备",
            "绝缘电阻、耐压电压、泄漏电流、导通电阻与测试结果，附带泄漏电流超限报警。",
            ["绝缘电阻 (Float)", "耐压电压 (Float)", "泄漏电流 (Float)", "导通电阻 (Float)", "测试结果 (Int16)"],
            ["耐压曲线：Y 电流 / X 电压，50 点"]),
        new(
            "vision",
            "视觉模板",
            "检测结果、缺陷数量与 XY 定位坐标，附带缺陷数量超限报警。",
            ["检测结果 (Int16)", "缺陷数量 (Int16)", "定位 X (Float)", "定位 Y (Float)"],
            [],
            EquipmentName: "视觉检测设备"),
        new(
            "vacuum_performance",
            "吸尘器性能测试设备",
            "真空度、风量、吸入功率、输入功率、电压、电流、转速与噪音，附带风量-真空度性能曲线。",
            ["真空度 (Float)", "风量 (Float)", "吸入功率 (Float)", "输入功率 (Float)", "电流 (Float)", "转速 (Int16)", "噪音 (Float)"],
            ["吸尘器性能曲线：Y 真空度 / X 风量，50 点"]),
        new(
            "multi_station_line",
            "多工站装配线",
            "面向多工位串联产线，自动生成首站到末站的压装、拧紧、气密与视觉终检工站。",
            ["OP10 压装", "OP20 拧紧", "OP30 气密", "OP40 视觉终检"],
            ["各工艺工站附带对应过程曲线与超限报警"],
            IsMultiStation: true),
        new(
            "standalone_test",
            "单工站独立测试设备",
            "独立测试台通用模板，包含测试结果、关键测量值、托盘码与触发握手配置。",
            ["主测量值 (Float)", "辅助测量值 (Float)", "测试时长 (Int16)", "综合判定 (Int16)"],
            []),
        new(
            "performance",
            "通用性能测试模板",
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
            case "electrical_test":
                AddTag("绝缘电阻", 40, PlcDataType.Float, "MΩ", 100, 10000);
                AddTag("耐压电压", 42, PlcDataType.Float, "V", 1450, 1550);
                AddTag("泄漏电流", 44, PlcDataType.Float, "mA", 0, 5);
                AddTag("导通电阻", 46, PlcDataType.Float, "Ω", 0, 0.5);
                AddTag("测试结果", 48, PlcDataType.Int16, null, null, null, TagPurpose.DiscreteResult);
                AddCurve("ELEC_CURVE", "耐压电流曲线", "泄漏电流", "mA", "耐压电压", "V", 100, 250);
                AddAlarm("泄漏电流过高", "泄漏电流", StationAlarmCompare.Above, 5);
                break;
            case "vacuum_performance":
                AddTag("真空度", 40, PlcDataType.Float, "kPa", 12, 32);
                AddTag("风量", 42, PlcDataType.Float, "m³/min", 1.2, 4.5);
                AddTag("吸入功率", 44, PlcDataType.Float, "W", 120, 650);
                AddTag("输入功率", 46, PlcDataType.Float, "W", 400, 1800);
                AddTag("电流", 48, PlcDataType.Float, "A", 1.5, 8.5);
                AddTag("转速", 50, PlcDataType.Int16, "rpm", 25000, 95000);
                AddTag("噪音", 51, PlcDataType.Float, "dB(A)", 45, 82);
                AddCurve("VACUUM_CURVE", "吸尘器性能曲线", "真空度", "kPa", "风量", "m³/min", 100, 250);
                AddAlarm("真空度过低", "真空度", StationAlarmCompare.Below, 12);
                break;
            case "multi_station_line":
            case "standalone_test":
                AddTag("主测量值", 40, PlcDataType.Float, "N·m", 0, 100);
                AddTag("辅助测量值", 42, PlcDataType.Float, "mm", 0, 100);
                AddTag("测试时长", 44, PlcDataType.Int16, "s", 0, 60);
                AddTag("综合判定", 45, PlcDataType.Int16, null, null, null, TagPurpose.DiscreteResult);
                AddAlarm("主测量值超限", "主测量值", StationAlarmCompare.Above, 100);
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

    public static PlcBrandDefaults DefaultPlcSettings(PlcBrand brand) => brand switch
    {
        PlcBrand.Simulator => new(brand, "内置模拟器", "127.0.0.1", 6000, 2000, FloatWordOrder.CDAB, 16, ""),
        PlcBrand.MitsubishiMc3E => new(brand, "三菱 MC 3E", "192.168.1.10", 5000, 2000, FloatWordOrder.CDAB, 16, ""),
        PlcBrand.SiemensS7 => new(brand, "西门子 S7", "192.168.1.20", 102, 2000, FloatWordOrder.ABCD, 16, "0,1"),
        PlcBrand.ModbusTcp => new(brand, "Modbus TCP", "192.168.1.30", 502, 2000, FloatWordOrder.ABCD, 16, "1"),
        PlcBrand.OmronFins => new(brand, "欧姆龙 FINS", "192.168.1.40", 9600, 2000, FloatWordOrder.CDAB, 16, ""),
        PlcBrand.KeyenceKv => new(brand, "基恩士 KV 上位链路", "192.168.1.50", 8501, 2000, FloatWordOrder.CDAB, 16, ""),
        PlcBrand.InovanceH5U => new(brand, "汇川 H5U (Modbus TCP)", "192.168.1.60", 502, 2000, FloatWordOrder.CDAB, 16, "1"),
        PlcBrand.XinjeModbusTcp => new(brand, "信捷网口 (Modbus TCP)", "192.168.1.70", 502, 2000, FloatWordOrder.CDAB, 16, "1"),
        _ => new(brand, brand.ToString(), "192.168.1.10", 5000, 2000, FloatWordOrder.CDAB, 16, "")
    };

    public static AcquisitionStrategyConfig RecommendAcquisitionStrategy(string templateKey)
    {
        var template = Find(templateKey);
        return new AcquisitionStrategyConfig
        {
            Kind = template?.RecommendedStrategy ?? AcquisitionStrategyKind.PlcTriggered,
            IntervalMs = 500,
            IncludeCurves = true,
            IncludeAlarms = true,
            IncludeProductInfo = true,
            Note = $"由「{template?.Name ?? templateKey}」向导推荐"
        };
    }

    /// <summary>
    /// 按设备类型生成完整项目工站列表：多工站装配线默认生成 4 个串联工站，其余设备生成 1 个工站。
    /// </summary>
    public static IReadOnlyList<StationBlueprint> CreateProjectBlueprints(
        string templateKey,
        PlcConnection connection,
        string codePrefix,
        string projectName,
        int startSequence,
        int baseOffset,
        int? stationCountOverride = null)
    {
        var prefix = string.IsNullOrWhiteSpace(codePrefix) ? "ST" : codePrefix.Trim().ToUpperInvariant();
        var title = string.IsNullOrWhiteSpace(projectName) ? (Find(templateKey)?.Name ?? "采集工站") : projectName.Trim();

        var slotStep = connection.Brand == PlcBrand.SiemensS7 ? SlotSpan * 2 : SlotSpan;

        if (!string.Equals(templateKey, "multi_station_line", StringComparison.OrdinalIgnoreCase))
        {
            var count = Math.Clamp(stationCountOverride ?? 1, 1, 20);
            var list = new List<StationBlueprint>(count);
            for (var i = 0; i < count; i++)
            {
                var code = count == 1 ? $"{prefix}10" : $"{prefix}{(i + 1) * 10:D2}";
                var name = count == 1 ? title : $"{title}-工位{i + 1}";
                var bp = Create(templateKey, connection, code, name, startSequence + i * 10, baseOffset + i * slotStep);
                if (count > 1)
                {
                    bp.Station.IsFirstStation = i == 0;
                    bp.Station.IsLastStation = i == count - 1;
                }
                list.Add(bp);
            }

            return list;
        }

        var lineSpecs = new (string SubTemplate, string Suffix, string Label)[]
        {
            ("press_fit", "10", "压装工站"),
            ("tightening", "20", "拧紧工站"),
            ("leak_test", "30", "气密测试工站"),
            ("vision", "40", "视觉终检工站")
        };
        var lineCount = Math.Clamp(stationCountOverride ?? lineSpecs.Length, 2, 12);
        var result = new List<StationBlueprint>(lineCount);
        for (var i = 0; i < lineCount; i++)
        {
            var spec = lineSpecs[i % lineSpecs.Length];
            var code = $"{prefix}{(i + 1) * 10:D2}";
            var name = $"{title}-{spec.Label}";
            var bp = Create(spec.SubTemplate, connection, code, name, startSequence + i * 10, baseOffset + i * slotStep);
            bp.Station.IsFirstStation = i == 0;
            bp.Station.IsLastStation = i == lineCount - 1;
            result.Add(bp);
        }

        return result;
    }

    /// <summary>
    /// 为单工站生成指定数量（默认 20 个）的标准点位，地址落在 40..99 槽位区间内，不与曲线区（100+）重叠。
    /// </summary>
    public static IReadOnlyList<TagDefinition> GenerateStandardTags(
        string templateKey,
        PlcConnection connection,
        int baseOffset,
        int targetCount = 20)
    {
        var seed = Create(templateKey, connection, "TMP", "TMP", 10, baseOffset);
        var tags = seed.Station.Tags.ToList();
        var nextOffset = 54;
        var index = tags.Count + 1;
        while (tags.Count < targetCount)
        {
            var isResult = index % 5 == 0;
            var dataType = isResult ? PlcDataType.Int16 : PlcDataType.Float;
            var wordStep = dataType == PlcDataType.Float ? 2 : 1;
            var address = StationBlueprintBuilder.RelativeAddress(
                connection.Brand, baseOffset, nextOffset, dataType, 0, out _);
            tags.Add(new TagDefinition
            {
                Name = isResult ? $"状态码_{index:D2}" : $"标准参数_{index:D2}",
                Address = address,
                DataType = dataType,
                Scale = 1,
                Offset = 0,
                Unit = isResult ? null : "unit",
                Purpose = isResult ? TagPurpose.DiscreteResult : TagPurpose.QualityMeasurement,
                LowerLimit = isResult ? null : 0,
                UpperLimit = isResult ? null : 100,
                IsRequired = true,
                PositionIndex = 1,
                Enabled = true,
                Source = TagDataSource.Plc
            });
            nextOffset += wordStep;
            index++;
        }

        return tags;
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
        var scaledOffset = brand == PlcBrand.SiemensS7 ? relativeOffset * 2 : relativeOffset;
        var address = StationBlueprintBuilder.RelativeAddress(
            brand, baseOffset, scaledOffset, dataType, stringLength, out var error);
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
