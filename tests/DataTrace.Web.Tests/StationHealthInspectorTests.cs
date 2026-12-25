using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

public class StationHealthInspectorTests
{
    private static PlcConnection Plc() => new()
    {
        Id = 1,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static Station Station(PlcConnection plc) => new()
    {
        Id = 10,
        PlcConnectionId = plc.Id,
        Code = "ST010",
        Name = "压装工站",
        Sequence = 1,
        IsFirstStation = true,
        IsLastStation = true,
        TriggerAddress = "D1000",
        TriggerValue = 1,
        PalletCodeAddress = "D1010",
        PalletCodeLength = 16,
        PalletCodeDataType = PlcDataType.String,
        PositionCount = 1,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Enabled = true
    };

    private static TagDefinition Tag(
        int id,
        string name,
        string address,
        PlcDataType dataType,
        int length = 0,
        TagPurpose purpose = TagPurpose.QualityMeasurement,
        string unit = "kN",
        double? lower = 0,
        double? upper = 100) => new()
        {
            Id = id,
            StationId = 10,
            Name = name,
            Address = address,
            DataType = dataType,
            Length = length,
            Source = TagDataSource.Plc,
            Purpose = purpose,
            Unit = unit,
            LowerLimit = lower,
            UpperLimit = upper,
            Enabled = true,
            PositionIndex = 1
        };

    private static Recipe ActiveRecipe() => new()
    {
        Id = 1,
        Code = "R01",
        Name = "标准型号",
        Enabled = true
    };

    private static SystemSettings MesDisabled(int? activeRecipeId = 1) => new()
    {
        MesEnabled = false,
        ActiveRecipeId = activeRecipeId
    };

    private static PlcRuntimeStatus ConnectedStatus(PlcConnection plc) => new()
    {
        PlcConnectionId = plc.Id,
        Name = plc.Name,
        Connected = true,
        State = PlcConnectionState.Connected
    };

    [Fact]
    public void Healthy_station_shows_each_check_and_four_grade_counts_without_a_single_score()
    {
        var plc = Plc();
        var station = Station(plc);
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        station.Tags.Add(Tag(2, "位移", "D104", PlcDataType.Int16));

        var report = StationHealthInspector.Inspect(
            station,
            [station],
            [plc],
            [ActiveRecipe()],
            MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)],
            ignoreStationId: station.Id);

        Assert.Equal(StationHealthCheckState.Passed, report.FindCheck(StationHealthCheckKeys.PlcCommunication)!.State);
        Assert.Equal("🟢 正常", report.FindCheck(StationHealthCheckKeys.PlcCommunication)!.StatusText);
        Assert.Equal(StationHealthCheckState.Passed, report.FindCheck(StationHealthCheckKeys.TriggerAddress)!.State);
        Assert.Equal(StationHealthCheckState.Unverified, report.FindCheck(StationHealthCheckKeys.Points)!.State);
        Assert.Equal("🟡 2 项待检查", report.FindCheck(StationHealthCheckKeys.Points)!.StatusText);
        Assert.Equal(StationHealthCheckState.Passed, report.FindCheck(StationHealthCheckKeys.AddressConflict)!.State);
        Assert.Equal(StationHealthCheckState.Passed, report.FindCheck(StationHealthCheckKeys.Recipes)!.State);
        Assert.Equal(StationHealthCheckState.Passed, report.FindCheck(StationHealthCheckKeys.Curves)!.State);
        Assert.Equal(StationHealthCheckState.Passed, report.FindCheck(StationHealthCheckKeys.DataStorage)!.State);
        Assert.Equal(StationHealthCheckState.NotEnabled, report.FindCheck(StationHealthCheckKeys.Mes)!.State);
        Assert.Equal("⚪ 未启用", report.FindCheck(StationHealthCheckKeys.Mes)!.StatusText);

        Assert.Equal(0, report.MustFixCount);
        Assert.Equal(0, report.SuggestionCount);
        Assert.Equal(2, report.UnverifiedCount);
        Assert.Equal(8, report.VerifiedCount);
        Assert.Equal(10, report.Checks.Count);

        // 不提供可掩盖严重错误的单一健康评分字段。
        Assert.Null(typeof(StationHealthReport).GetProperty("Score"));
        Assert.Null(typeof(StationHealthReport).GetProperty("HealthScore"));
    }

    [Fact]
    public void Address_overlap_gives_reason_free_range_and_locate_actions()
    {
        var plc = Plc();
        var station = Station(plc);
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float, unit: "kN"));
        station.Tags.Add(Tag(2, "测试结果", "D101", PlcDataType.Int16, purpose: TagPurpose.DiscreteResult,
            unit: "", lower: null, upper: null));
        station.Tags.Add(Tag(3, "温度", "D106", PlcDataType.Int16, unit: "℃"));

        var report = StationHealthInspector.Inspect(
            station,
            [station],
            [plc],
            [ActiveRecipe()],
            MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)],
            ignoreStationId: station.Id);

        var conflictCheck = report.FindCheck(StationHealthCheckKeys.AddressConflict)!;
        Assert.Equal(StationHealthCheckState.MustFix, conflictCheck.State);
        Assert.Equal("🔴 1 项冲突", conflictCheck.StatusText);
        var finding = Assert.Single(conflictCheck.Findings);
        Assert.Equal(StationHealthGrade.MustFix, finding.Grade);
        Assert.Contains("点位「压力」", finding.Title);
        Assert.Contains("点位「测试结果」", finding.Title);
        Assert.Contains("D100 配置为 Float，占用 D100、D101。", finding.Reason);
        Assert.Contains("点位「测试结果」同时使用 D101", finding.Reason);
        Assert.Contains("重叠范围 D101", finding.Reason);

        Assert.Contains("建议检查测试结果地址，当前配置中 D102～D105 未被占用。", finding.Suggestion);

        Assert.Contains(finding.SafeActions, action =>
            action.Label == "定位冲突点位" && action.Kind == StationHealthActionKinds.EditTag && action.Target == "测试结果");
        Assert.Contains(finding.SafeActions, action =>
            action.Label == "查看地址地图" && action.Kind == StationHealthActionKinds.OpenUrl && action.Target == "/plc-address-map");

        Assert.Equal(1, report.MustFixCount);
        Assert.Equal("🟡 1 项待检查", report.FindCheck(StationHealthCheckKeys.Points)!.StatusText);
        Assert.Single(report.FindCheck(StationHealthCheckKeys.Points)!.Findings,
            item => item.Grade == StationHealthGrade.Unverified && item.TagName == "温度");
    }

    [Fact]
    public void Conflict_free_suggestion_skips_reserved_areas()
    {
        var plc = Plc();
        var station = Station(plc);
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        station.Tags.Add(Tag(2, "测试结果", "D101", PlcDataType.Int16, purpose: TagPurpose.DiscreteResult, unit: "", lower: null, upper: null));
        station.Tags.Add(Tag(3, "温度", "D106", PlcDataType.Int16, unit: "℃"));
        Assert.True(PlcAddressRanges.TryParseSpan(plc.Brand, "D102～D105", out var reserved, out _));

        var report = StationHealthInspector.Inspect(
            station,
            [station],
            [plc],
            [ActiveRecipe()],
            MesDisabled(),
            reservedOccupancies: [reserved.Occupancy],
            plcStatuses: [ConnectedStatus(plc)],
            ignoreStationId: station.Id);

        var finding = Assert.Single(report.FindCheck(StationHealthCheckKeys.AddressConflict)!.Findings);
        Assert.Contains("D107～D110", finding.Suggestion);
        Assert.DoesNotContain("D102～D105 未被占用", finding.Suggestion);
    }

    [Fact]
    public void Trigger_plc_curve_and_mes_problems_are_classified_and_keep_must_fix_visible()
    {
        var plc = Plc();
        var station = Station(plc);
        station.TriggerAddress = "";
        station.IsLastStation = true;
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        var curve = new CurveDefinition { Id = 3, Code = "C01", Name = "压力曲线", PointCount = 5, Enabled = true };
        curve.Series.Add(new CurveSeries
        {
            Name = "压力",
            Role = SeriesRole.Y,
            StartAddress = "D200",
            DataType = PlcDataType.Int16,
            StrideWords = 1
        });
        station.Curves.Add(curve);
        var disconnected = new PlcRuntimeStatus
        {
            PlcConnectionId = plc.Id,
            Name = plc.Name,
            Connected = false,
            State = PlcConnectionState.Disconnected,
            LastError = "连接超时"
        };

        var report = StationHealthInspector.Inspect(
            station,
            [station],
            [plc],
            [ActiveRecipe()],
            new SystemSettings { MesEnabled = true, MesEndpoint = "", ActiveRecipeId = 1 },
            plcStatuses: [disconnected],
            ignoreStationId: station.Id);

        var trigger = report.FindCheck(StationHealthCheckKeys.TriggerAddress)!;
        Assert.Equal(StationHealthCheckState.MustFix, trigger.State);
        Assert.Contains(trigger.Findings, item => item.Grade == StationHealthGrade.MustFix
                                                  && item.SafeActions.Any(action => action.Kind == StationHealthActionKinds.LocateField && action.Target == "trigger"));

        var plcCheck = report.FindCheck(StationHealthCheckKeys.PlcCommunication)!;
        Assert.Equal(StationHealthCheckState.MustFix, plcCheck.State);
        Assert.Contains("连接超时", Assert.Single(plcCheck.Findings).Reason);
        Assert.Contains(plcCheck.Findings[0].SafeActions, action => action.Kind == StationHealthActionKinds.TrialRead);

        var curveCheck = report.FindCheck(StationHealthCheckKeys.Curves)!;
        Assert.Equal(StationHealthCheckState.Suggestion, curveCheck.State);
        Assert.Contains("未配置波形判据", Assert.Single(curveCheck.Findings).Title);
        Assert.Contains(curveCheck.Findings[0].SafeActions, action =>
            action.Kind == StationHealthActionKinds.EditCurve && action.Target == "C01");

        var mesCheck = report.FindCheck(StationHealthCheckKeys.Mes)!;
        Assert.Equal(StationHealthCheckState.MustFix, mesCheck.State);
        Assert.Contains(mesCheck.Findings, item => item.Title == "MES 端点未配置"
                                                   && item.SafeActions.Any(action => action.Target == "/settings"));

        Assert.True(report.MustFixCount >= 3);
        Assert.Equal(1, report.SuggestionCount);
        Assert.NotEmpty(report.MustFixFindings);
        Assert.NotEmpty(report.UnverifiedFindings);
    }

    [Fact]
    public void Trial_result_moves_points_from_unverified_to_passed_or_must_fix()
    {
        var plc = Plc();
        var station = Station(plc);
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));

        StationTrialResult Trial(bool readFailed) => new(
            DateTime.Now,
            12,
            1,
            2,
            new StationTrialTrigger("D1000", 1, 1, true, null),
            "PALLET",
            true,
            [new StationTrialTag("压力", "D100", false, "1234", "12.3", readFailed, false, false, "0～100 kN")],
            [],
            null);

        var passed = StationHealthInspector.Inspect(
            station, [station], [plc], [ActiveRecipe()], MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)], trial: Trial(readFailed: false), ignoreStationId: station.Id);
        Assert.Equal(StationHealthCheckState.Passed, passed.FindCheck(StationHealthCheckKeys.Points)!.State);

        var failed = StationHealthInspector.Inspect(
            station, [station], [plc], [ActiveRecipe()], MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)], trial: Trial(readFailed: true), ignoreStationId: station.Id);
        var points = failed.FindCheck(StationHealthCheckKeys.Points)!;
        Assert.Equal(StationHealthCheckState.MustFix, points.State);
        Assert.Contains(points.Findings, finding => finding.Title.Contains("试读未读到数据")
                                                    && finding.Grade == StationHealthGrade.MustFix);
    }

    [Fact]
    public void Invalid_trigger_and_pallet_bit_addresses_are_must_fix_trigger_findings()
    {
        var plc = Plc();
        var station = Station(plc);
        station.TriggerAddress = "M100";
        station.PalletCodeAddress = "M200";
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));

        var report = StationHealthInspector.Inspect(
            station, [station], [plc], [ActiveRecipe()], MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)], ignoreStationId: station.Id);

        var trigger = report.FindCheck(StationHealthCheckKeys.TriggerAddress)!;
        Assert.Equal(StationHealthCheckState.MustFix, trigger.State);
        Assert.Contains(trigger.Findings, finding => finding.Grade == StationHealthGrade.MustFix);
        Assert.Contains(trigger.Findings.SelectMany(finding => finding.SafeActions),
            action => action.Kind == StationHealthActionKinds.LocateField);
        Assert.NotEmpty(report.Checks);
    }

    [Fact]
    public void No_plc_selected_is_a_must_fix_and_conflict_check_is_not_falsely_green()
    {
        var station = Station(Plc());
        station.PlcConnectionId = 999;
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));

        var report = StationHealthInspector.Inspect(
            station, [station], [Plc()], [ActiveRecipe()], MesDisabled(), ignoreStationId: station.Id);

        Assert.Equal(StationHealthCheckState.MustFix, report.FindCheck(StationHealthCheckKeys.PlcCommunication)!.State);
        Assert.Equal(StationHealthCheckState.Unverified, report.FindCheck(StationHealthCheckKeys.AddressConflict)!.State);
        Assert.Equal(StationHealthCheckState.Unverified, report.FindCheck(StationHealthCheckKeys.TriggerAddress)!.State);
    }

    [Fact]
    public void Device_state_and_direct_plc_alarms_participate_in_health_checks_and_word_packing_advice()
    {
        var plc = Plc();
        var station = Station(plc);
        station.DeviceStateAddress = "D1050";
        station.Alarms.Add(new StationAlarmDefinition { Id = 1, Name = "报警1", Enabled = true, PlcAddress = "M10" });
        station.Alarms.Add(new StationAlarmDefinition { Id = 2, Name = "报警2", Enabled = true, PlcAddress = "M11" });
        station.Alarms.Add(new StationAlarmDefinition { Id = 3, Name = "报警3", Enabled = true, PlcAddress = "M12" });
        station.Alarms.Add(new StationAlarmDefinition { Id = 4, Name = "字报警A", Enabled = true, PlcAddress = "D500.0" });
        station.Alarms.Add(new StationAlarmDefinition { Id = 5, Name = "字报警B", Enabled = true, PlcAddress = "D500.1" });

        // 1) 未试读时设备状态与报警均提示待试读，且 D500.0 与 D500.1 不报冲突
        var unverifiedReport = StationHealthInspector.Inspect(
            station, [station], [plc], [ActiveRecipe()], MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)], ignoreStationId: station.Id);

        Assert.Equal(StationHealthCheckState.Passed, unverifiedReport.FindCheck(StationHealthCheckKeys.AddressConflict)!.State);
        Assert.Contains(unverifiedReport.FindCheck(StationHealthCheckKeys.Basic)!.Findings,
            f => f.Grade == StationHealthGrade.Unverified && f.Title.Contains("设备状态"));
        var alarmFindings = unverifiedReport.FindCheck(StationHealthCheckKeys.Alarms)!.Findings;
        Assert.Contains(alarmFindings, f => f.Grade == StationHealthGrade.Suggestion && f.Title.Contains("合并为字内位读取"));
        Assert.Contains(alarmFindings, f => f.Grade == StationHealthGrade.Unverified && f.Title.Contains("待试读验证"));

        // 2) 试读返回未定义状态码 99 与报警错误时精准分级
        var trial = new StationTrialResult(
            DateTime.Now, 12, 1, 20,
            new StationTrialTrigger("D1000", 1, 1, true, null),
            "PLT1", true, [], [], null)
        {
            DeviceStateAddress = "D1050",
            DeviceStateCode = 99,
            DeviceStateRawText = "0x0063",
            DeviceStateText = "99（未知状态）",
            DeviceAlarms =
            [
                new StationTrialDeviceAlarm("报警1", "M10", true, true, "True (1)", null),
                new StationTrialDeviceAlarm("报警2", "M11", true, null, "—", "M11 越界"),
                new StationTrialDeviceAlarm("报警3", "M12", true, false, "False (0)", null),
                new StationTrialDeviceAlarm("字报警A", "D500.0", true, false, "False (0)", null),
                new StationTrialDeviceAlarm("字报警B", "D500.1", true, false, "False (0)", null)
            ]
        };

        var testedReport = StationHealthInspector.Inspect(
            station, [station], [plc], [ActiveRecipe()], MesDisabled(),
            plcStatuses: [ConnectedStatus(plc)], trial: trial, ignoreStationId: station.Id);

        Assert.Contains(testedReport.FindCheck(StationHealthCheckKeys.Basic)!.Findings,
            f => f.Grade == StationHealthGrade.Suggestion && f.Title.Contains("未定义状态码 99"));
        Assert.Contains(testedReport.FindCheck(StationHealthCheckKeys.Alarms)!.Findings,
            f => f.Grade == StationHealthGrade.MustFix && f.Title.Contains("报警「报警2」试读失败"));
    }
}
