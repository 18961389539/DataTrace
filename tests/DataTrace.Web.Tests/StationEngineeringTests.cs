using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>
/// 工站工程配置核心逻辑：复制增强、批量地址偏移、模板库、配置比较、发布前检查、影响分析与发布计划规则。
/// </summary>
public class StationEngineeringTests
{
    private static PlcConnection SamplePlc(int id = 1, bool enabled = true) => new()
    {
        Id = id,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = enabled
    };

    /// <summary>需求示例 OP10：触发 D100、产品编号 D110、压力 D120、位移 D122、结果 D130。</summary>
    private static Station SampleOp10(int plcId = 1)
    {
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = plcId,
            Code = "OP10",
            Name = "压装工站",
            Sequence = 10,
            TriggerAddress = "D100",
            TriggerValue = 1,
            PalletCodeAddress = "D110",
            PalletCodeLength = 16,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = true
        };
        station.Positions.Add(new ProductPositionDefinition
        {
            Id = 1,
            StationId = 10,
            Index = 1,
            Name = "产品",
            OccupiedAddress = "D140"
        });
        station.Tags.Add(new TagDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "压力",
            Address = "D120",
            DataType = PlcDataType.Float,
            Unit = "kN",
            LowerLimit = 0,
            UpperLimit = 50,
            PositionIndex = 1
        });
        station.Tags.Add(new TagDefinition
        {
            Id = 2,
            StationId = 10,
            Name = "位移",
            Address = "D122",
            DataType = PlcDataType.Float,
            Unit = "mm",
            LowerLimit = 0,
            UpperLimit = 100,
            PositionIndex = 1
        });
        station.Tags.Add(new TagDefinition
        {
            Id = 3,
            StationId = 10,
            Name = "结果",
            Address = "D130",
            DataType = PlcDataType.Int16,
            Purpose = TagPurpose.DiscreteResult,
            PositionIndex = 1
        });
        station.Alarms.Add(new StationAlarmDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "压力过高",
            TagDefinitionId = 1,
            Compare = StationAlarmCompare.Above,
            Limit = 50,
            SampleIntervalMs = 2000,
            Enabled = true
        });
        return station;
    }

    [Fact]
    public void Copy_with_plus_100_offset_generates_OP20_with_shifted_addresses()
    {
        var plc = SamplePlc();
        var source = SampleOp10();

        var blueprint = StationBlueprintBuilder.CloneForCopy(source, plc, "OP20", "压装工站20", 20, 100);
        var copy = blueprint.Station;

        Assert.Equal(0, copy.Id);
        Assert.Equal("OP20", copy.Code);
        Assert.Equal("压装工站20", copy.Name);
        Assert.Equal(20, copy.Sequence);
        Assert.Equal("D200", copy.TriggerAddress);
        Assert.Equal("D210", copy.PalletCodeAddress);
        Assert.Equal("D220", copy.Tags.Single(tag => tag.Name == "压力").Address);
        Assert.Equal("D222", copy.Tags.Single(tag => tag.Name == "位移").Address);
        Assert.Equal("D230", copy.Tags.Single(tag => tag.Name == "结果").Address);
        Assert.Equal("D240", copy.Positions.Single().OccupiedAddress);

        Assert.All(copy.Tags, tag =>
        {
            Assert.Equal(0, tag.Id);
            Assert.Equal(0, tag.StationId);
        });
        Assert.Equal(0, copy.Alarms.Single().Id);
        Assert.Equal(0, copy.Alarms.Single().TagDefinitionId);
        Assert.Equal("压力", blueprint.AlarmTagLinks.Single(link => link.Alarm == copy.Alarms.Single()).TagName);
        Assert.Contains(blueprint.AddressChanges, change => change.Before == "D100" && change.After == "D200");
        Assert.Contains(blueprint.AddressChanges, change => change.Before == "D120" && change.After == "D220");

        // 源工站保持原样。
        Assert.Equal("D100", source.TriggerAddress);
        Assert.Equal("D120", source.Tags.Single(tag => tag.Name == "压力").Address);
        Assert.Equal(1, source.Tags.Single(tag => tag.Name == "压力").Id);
    }

    [Fact]
    public void Copy_clears_line_roles_and_rewrites_curve_series_and_criteria_ids()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        source.IsFirstStation = true;
        source.IsLastStation = true;
        var curve = new CurveDefinition
        {
            Id = 5,
            StationId = 10,
            Code = "PRESS",
            Name = "压装曲线",
            PointCount = 50,
            PositionIndex = 1
        };
        curve.Series.Add(new CurveSeries
        {
            Id = 1,
            CurveDefinitionId = 5,
            Name = "压力",
            Role = SeriesRole.Y,
            StartAddress = "D400",
            DataType = PlcDataType.Float,
            StrideWords = 2,
            Scale = 1
        });
        curve.Series.Add(new CurveSeries
        {
            Id = 2,
            CurveDefinitionId = 5,
            Name = "位移",
            Role = SeriesRole.X,
            StartAddress = "D600",
            DataType = PlcDataType.Float,
            StrideWords = 2,
            Scale = 1
        });
        curve.Criteria.Add(new CurveCriterion
        {
            Id = 1,
            CurveDefinitionId = 5,
            SeriesName = "压力",
            Enabled = true,
            PeakMin = 10,
            PeakMax = 20
        });
        source.Curves.Add(curve);

        var copy = StationBlueprintBuilder.CloneForCopy(source, plc, "OP20", "压装工站20", 20, 100).Station;
        var copiedCurve = copy.Curves.Single();

        Assert.False(copy.IsFirstStation);
        Assert.False(copy.IsLastStation);
        Assert.Equal(0, copiedCurve.Id);
        Assert.Equal(0, copiedCurve.StationId);
        Assert.All(copiedCurve.Series, series =>
        {
            Assert.Equal(0, series.Id);
            Assert.Equal(0, series.CurveDefinitionId);
        });
        Assert.Equal("D500", copiedCurve.Series.Single(series => series.Role == SeriesRole.Y).StartAddress);
        Assert.Equal("D700", copiedCurve.Series.Single(series => series.Role == SeriesRole.X).StartAddress);
        Assert.Equal(0, copiedCurve.Criteria.Single().Id);
        Assert.Equal(0, copiedCurve.Criteria.Single().CurveDefinitionId);
    }

    [Fact]
    public void Batch_builds_codes_sequences_and_offsets_and_validates_without_conflicts()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        var options = new StationBatchOptions(
            Count: 2,
            CodePrefix: "OP",
            StartNumber: 20,
            NumberStep: 10,
            NumberPadding: 2,
            NamePrefix: "压装工站",
            StartSequence: 20,
            SequenceStep: 10,
            StartAddressOffset: 100,
            AddressOffsetStep: 100,
            ResetLineRoles: true);

        var items = StationBlueprintBuilder.BuildBatch(source, plc, options, out var optionIssues);
        Assert.Empty(optionIssues);
        Assert.Equal(2, items.Count);

        Assert.Equal("OP20", items[0].Code);
        Assert.Equal("压装工站20", items[0].Name);
        Assert.Equal(20, items[0].Sequence);
        Assert.Equal(100, items[0].AddressOffset);
        Assert.Equal("D200", items[0].Blueprint.Station.TriggerAddress);
        Assert.Equal("OP30", items[1].Code);
        Assert.Equal(30, items[1].Sequence);
        Assert.Equal(200, items[1].AddressOffset);
        Assert.Equal("D300", items[1].Blueprint.Station.TriggerAddress);

        var validated = StationConfigInspector.ValidateBatch(
            items.Select(item => item.Blueprint).ToList(),
            plc,
            [source],
            [plc],
            []);
        Assert.All(validated, blueprint =>
        {
            Assert.False(blueprint.HasBlockingIssue,
                string.Join("；", blueprint.Issues.Select(issue => issue.Message)
                    .Concat(blueprint.Conflicts.Select(conflict => conflict.Message))));
            Assert.Empty(blueprint.Conflicts);
        });
    }

    [Fact]
    public void Batch_reports_duplicate_code_and_offsets_that_collide_with_existing_station()
    {
        var plc = SamplePlc();
        var source = SampleOp10();

        var duplicateCodeOptions = new StationBatchOptions(
            1, "OP", 10, 10, 2, "压装工站", 20, 10, 100, 100);
        var duplicate = StationBlueprintBuilder.BuildBatch(source, plc, duplicateCodeOptions, out _);
        var validated = StationConfigInspector.ValidateBatch(
            [duplicate[0].Blueprint], plc, [source], [plc], []);
        Assert.True(validated[0].HasBlockingIssue);
        Assert.Contains(validated[0].Issues,
            issue => issue.IsError && issue.Message.Contains("已被其他工站占用"));

        var collidingOptions = new StationBatchOptions(
            2, "OP", 20, 10, 2, "压装工站", 20, 10, 0, 100);
        var colliding = StationBlueprintBuilder.BuildBatch(source, plc, collidingOptions, out _);
        var collidingValidated = StationConfigInspector.ValidateBatch(
            colliding.Select(item => item.Blueprint).ToList(), plc, [source], [plc], []);
        Assert.True(collidingValidated[0].HasBlockingIssue);
        Assert.Contains(collidingValidated[0].Conflicts, conflict => conflict.Message.Contains("地址冲突"));
        Assert.False(collidingValidated[1].HasBlockingIssue);
    }

    [Fact]
    public void Batch_rejects_out_of_range_count_and_zero_step()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        var items = StationBlueprintBuilder.BuildBatch(
            source,
            plc,
            new StationBatchOptions(0, "OP", 20, 10, 2, "压装", 20, 10, 100, 100),
            out var countIssues);
        Assert.Empty(items);
        Assert.Contains(countIssues, issue => issue.IsError && issue.Message.Contains("批量数量"));

        StationBlueprintBuilder.BuildBatch(
            source,
            plc,
            new StationBatchOptions(2, "OP", 20, 0, 2, "压装", 20, 10, 100, 100),
            out var stepIssues);
        Assert.Contains(stepIssues, issue => issue.IsError && issue.Message.Contains("编号步长"));
    }

    [Theory]
    [InlineData("press_fit", "压力", "位移", true)]
    [InlineData("tightening", "扭矩", "角度", true)]
    [InlineData("leak_test", "测试压力", "泄漏量", true)]
    [InlineData("vision", "检测结果", "缺陷数量", false)]
    [InlineData("performance", "电压", "电流", true)]
    public void Template_library_generates_valid_station_configuration(
        string templateKey,
        string firstTag,
        string secondTag,
        bool hasCurve)
    {
        var plc = SamplePlc();
        var template = StationTemplateLibrary.Find(templateKey);
        Assert.NotNull(template);

        var created = StationTemplateLibrary.Create(templateKey, plc, "T100", template!.Name, 10, 1000);
        var validated = StationConfigInspector.ValidateBlueprint(created, plc, [], [plc], []);

        Assert.False(validated.HasBlockingIssue,
            string.Join("；", validated.Issues.Select(issue => issue.Message)
                .Concat(validated.Conflicts.Select(conflict => conflict.Message))));
        Assert.Contains(validated.Station.Tags, tag => tag.Name == firstTag);
        Assert.Contains(validated.Station.Tags, tag => tag.Name == secondTag);
        Assert.Equal(hasCurve, validated.Station.Curves.Count > 0);
        Assert.NotEmpty(validated.Station.TriggerAddress);
        Assert.NotEmpty(validated.Station.PalletCodeAddress);
        Assert.False(string.IsNullOrWhiteSpace(validated.Station.Positions.Single().OccupiedAddress));
        Assert.NotEmpty(validated.Station.Alarms);
        Assert.Contains(validated.AlarmTagLinks,
            link => validated.Station.Tags.Any(tag => tag.Name == link.TagName));
        Assert.Contains(validated.AddressChanges, change => change.After == validated.Station.TriggerAddress);
    }

    [Fact]
    public void Template_can_be_validated_offline_with_disabled_placeholder_plc()
    {
        var plc = SamplePlc(id: 0, enabled: false);
        plc.Name = "离线配置 PLC";
        var created = StationTemplateLibrary.Create("press_fit", plc, "T100", "压装工站", 10, 1000);
        var validated = StationConfigInspector.ValidateBlueprint(created, plc, [], [plc], []);

        Assert.False(validated.HasBlockingIssue,
            string.Join("；", validated.Issues.Select(issue => issue.Message)));
        Assert.Contains(validated.Issues,
            issue => issue.Severity == StationIssueSeverity.Info && issue.Message.Contains("停用"));
    }

    [Fact]
    public void Template_address_conflicts_are_detected_against_existing_station()
    {
        var plc = SamplePlc();
        var first = StationTemplateLibrary.Create("press_fit", plc, "T100", "压装一", 10, 1000);
        first.Station.Id = 50;
        first.Station.PlcConnectionId = plc.Id;

        var second = StationTemplateLibrary.Create("tightening", plc, "T200", "拧紧二", 20, 1000);
        var validated = StationConfigInspector.ValidateBlueprint(
            second, plc, [first.Station], [plc], []);

        Assert.True(validated.HasBlockingIssue);
        Assert.NotEmpty(validated.Conflicts);
        Assert.Contains(validated.Conflicts, conflict => conflict.Message.Contains("地址冲突"));
    }

    [Fact]
    public void Comparer_reports_field_level_differences_and_identity_for_same_station()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        var copy = StationBlueprintBuilder.CloneForCopy(source, plc, "OP20", "压装工站20", 20, 100).Station;

        Assert.Empty(StationConfigComparer.Compare(source, source));

        copy.Tags.Single(tag => tag.Name == "压力").UpperLimit = 60;
        copy.Tags.Remove(copy.Tags.Single(tag => tag.Name == "位移"));
        copy.Tags.Add(new TagDefinition
        {
            Name = "温度",
            Address = "D260",
            DataType = PlcDataType.Float,
            PositionIndex = 1
        });

        var changes = StationConfigComparer.Compare(source, copy, id => id == plc.Id ? plc.Name : $"#{id}");
        Assert.Contains(changes, change => change.Field == "工站编码" && change.Before == "OP10" && change.After == "OP20");
        Assert.Contains(changes, change => change.Field == "触发 / 回写地址" && change.Before == "D100" && change.After == "D200");
        Assert.Contains(changes, change => change.Target == "点位「压力」" && change.Field == "地址");
        Assert.Contains(changes, change => change.Target == "点位「压力」" && change.Field == "规格上限"
                                           && change.Before == "50" && change.After == "60");
        Assert.Contains(changes, change => change.Target == "点位「位移」" && change.Kind == StationFieldChange.Removed);
        Assert.Contains(changes, change => change.Target == "点位「温度」" && change.Kind == StationFieldChange.Added);
        Assert.Contains("差异", StationConfigComparer.Summarize(changes));
    }

    [Fact]
    public void Clone_shifts_word_bit_alarm_and_comparer_formats_direct_plc_alarm_summary()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        source.DeviceStateAddress = "D1050";
        source.Alarms.Add(new StationAlarmDefinition
        {
            Id = 20,
            StationId = source.Id,
            Name = "字内位报警",
            Enabled = true,
            PlcAddress = "D500.3",
            TriggerWhenTrue = true,
            Severity = AlarmSeverity.Critical
        });
        source.Alarms.Add(new StationAlarmDefinition
        {
            Id = 21,
            StationId = source.Id,
            Name = "纯位报警",
            Enabled = true,
            PlcAddress = "M10",
            TriggerWhenTrue = false,
            Severity = AlarmSeverity.High
        });

        var blueprint = StationBlueprintBuilder.CloneForCopy(source, plc, "OP20", "压装工站20", 20, 100);
        Assert.Equal("D1150", blueprint.Station.DeviceStateAddress);
        Assert.Equal("D600.3", blueprint.Station.Alarms.Single(a => a.Name == "字内位报警").PlcAddress);
        Assert.Equal("M10", blueprint.Station.Alarms.Single(a => a.Name == "纯位报警").PlcAddress);
        Assert.Contains(blueprint.AddressChanges, c => c.Field == "字内位报警" && c.Before == "D500.3" && c.After == "D600.3");
        Assert.Contains(blueprint.Issues, i => i.Message.Contains("纯位报警") && i.Message.Contains("M10"));

        // 新增一条 PLC 直连报警时，Comparer 应展示语义化 PLC 地址规则，而不是“高于 —”
        var right = StationBlueprintBuilder.CloneForCopy(source, plc, "OP10", "压装工站10", 10, 0).Station;
        right.Alarms.Add(new StationAlarmDefinition
        {
            Name = "新电机过热",
            Enabled = true,
            PlcAddress = "M12",
            TriggerWhenTrue = true,
            Severity = AlarmSeverity.Critical
        });
        var diff = StationConfigComparer.Compare(source, right);
        var addedAlarm = Assert.Single(diff, c => c.Target == "报警「新电机过热」");
        Assert.Contains("PLC M12 = True", addedAlarm.After);
        Assert.DoesNotContain("高于", addedAlarm.After);
    }

    [Fact]
    public void Inspector_reports_limit_dependency_and_recipe_override_errors_with_impact()
    {
        var plc = SamplePlc();
        var station = SampleOp10();
        station.Tags.Single(tag => tag.Name == "压力").LowerLimit = 50;
        station.Tags.Single(tag => tag.Name == "压力").UpperLimit = 10;
        station.Alarms.Single().TagDefinitionId = 9999;
        station.Alarms.Single().Limit = null;
        var other = SampleOp10();
        other.Id = 20;
        other.Code = "OP20";
        other.Sequence = 20;
        other.TriggerAddress = "D900";
        other.PalletCodeAddress = "D910";
        other.Positions.Single().OccupiedAddress = "D940";
        other.Tags.Single(tag => tag.Name == "压力").Address = "D920";
        other.Tags.Single(tag => tag.Name == "位移").Address = "D922";
        other.Tags.Single(tag => tag.Name == "结果").Address = "D930";
        var recipe = new Recipe
        {
            Id = 1,
            Code = "R-A",
            Name = "型号 A",
            Limits = [new RecipeLimit { Id = 1, RecipeId = 1, TagId = 1, LowerLimit = 30, UpperLimit = 5 }]
        };

        var result = StationConfigInspector.Inspect(station, [station, other], [plc], [recipe]);

        Assert.True(result.HasErrors);
        Assert.Contains(result.Issues, issue => issue.IsError && issue.Category == "限值");
        Assert.Contains(result.Issues, issue => issue.IsError && issue.Category == "报警");
        Assert.Contains(result.Issues, issue => issue.IsError && issue.Category == "配方覆盖");
        Assert.Contains("压力", result.Impact.AffectedTags);
        Assert.Contains("R-A", result.Impact.OverrideRecipes);
        Assert.Contains(result.Impact.ReportScopes, scope => scope.Contains("SPC"));
        Assert.Contains(result.Impact.ReportScopes, scope => scope.Contains("报表"));
    }

    [Fact]
    public void Inspector_reports_address_conflict_with_peer_station_and_heartbeat()
    {
        var plc = SamplePlc();
        plc.Heartbeat = new HeartbeatSettings
        {
            Id = 1,
            PlcConnectionId = plc.Id,
            Address = "D140",
            Enabled = true,
            IntervalMs = 1000
        };
        var station = SampleOp10();
        station.TriggerAddress = "D140";
        var other = SampleOp10();
        other.Id = 20;
        other.Code = "OP20";
        other.Sequence = 20;
        other.TriggerAddress = "D140";

        var result = StationConfigInspector.Inspect(station, [station, other], [plc], []);

        Assert.Contains(result.Issues, issue => issue.IsError && issue.Category == "地址冲突");
        Assert.Contains(result.Issues,
            issue => issue.IsError && issue.Category == "地址冲突" && issue.Message.Contains("心跳"));
    }

    [Fact]
    public void Shift_boundary_and_publish_plan_rules_follow_idle_shift_and_collection_constraints()
    {
        var settings = new SystemSettings { ShiftStartHour = 8, ShiftLengthHours = 12 };
        var now = new DateTime(2026, 12, 21, 10, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 21, 20, 0, 0),
            StationPublishPlanRules.NextShiftBoundary(now, settings));

        var idlePlan = new StationPublishPlan(
            "p1", 10, 3, "OP10", "计划发布", "engineer", StationPublishTrigger.StationIdle,
            null, now, StationPublishPlanStatus.Pending);

        var busySessions = new List<ActiveSessionSummary>
        {
            new("PLT001", "SN001", "OP10", "R-A", now, false)
        };
        Assert.False(StationPublishPlanRules.IsDue(
            idlePlan, now, busySessions, settings, collectEnabled: false, out var busyReason));
        Assert.Contains("在制托盘", busyReason);

        Assert.True(StationPublishPlanRules.IsDue(
            idlePlan, now, [], settings, collectEnabled: false, out var dueReason));
        Assert.Null(dueReason);

        Assert.False(StationPublishPlanRules.IsDue(
            idlePlan, now, [], settings, collectEnabled: true, out var collectReason));
        Assert.Contains("停用采集", collectReason);

        var shiftPlan = idlePlan with
        {
            Trigger = StationPublishTrigger.ShiftChange,
            DueAt = new DateTime(2026, 12, 21, 20, 0, 0)
        };
        Assert.False(StationPublishPlanRules.IsDue(
            shiftPlan, now, [], settings, collectEnabled: false, out var shiftReason));
        Assert.Contains("等待换班时刻", shiftReason);
        Assert.True(StationPublishPlanRules.IsDue(
            shiftPlan, new DateTime(2026, 12, 21, 20, 1, 0), [], settings, collectEnabled: false, out _));
    }

    [Fact]
    public async Task File_publish_plan_store_round_trips_and_survives_reopen()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-station-plans-{Guid.NewGuid():N}.json");
        try
        {
            var store = new FileStationPublishPlanStore(path);
            var plan = new StationPublishPlan(
                "p1", 12, 5, "OP10", "换班发布", "engineer",
                StationPublishTrigger.ShiftChange, new DateTime(2026, 12, 21, 20, 0, 0),
                new DateTime(2026, 12, 21, 10, 0, 0), StationPublishPlanStatus.Pending);

            await store.SaveAsync(plan);
            var reopened = new FileStationPublishPlanStore(path);
            var loaded = Assert.Single(await reopened.ListAsync());
            Assert.Equal(plan.Id, loaded.Id);
            Assert.Equal(plan.DraftId, loaded.DraftId);
            Assert.Equal(plan.Trigger, loaded.Trigger);
            Assert.Equal(plan.Status, loaded.Status);

            await reopened.SaveAsync(plan with { Status = StationPublishPlanStatus.Canceled, Message = "已取消" });
            loaded = Assert.Single(await new FileStationPublishPlanStore(path).ListAsync());
            Assert.Equal(StationPublishPlanStatus.Canceled, loaded.Status);
            Assert.Equal("已取消", loaded.Message);

            await reopened.DeleteAsync(plan.Id);
            Assert.Empty(await reopened.ListAsync());
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Provisioner_validates_blueprints_and_creates_station_children_with_audit_changes()
    {
        var repository = new FakeConfigRepository
        {
            Snapshot = new AppConfigurationSnapshot { Version = 1 }
        };
        var changes = new ConfigurationChangeService(repository, new Mock<IAuditLogger>().Object);
        var plc = SamplePlc();
        var blueprint = StationTemplateLibrary.Create("tightening", plc, "ST010", "拧紧工站", 10, 1000);
        blueprint.Station.Curves.Single().Criteria.Add(new CurveCriterion
        {
            SeriesName = "扭矩",
            Enabled = true,
            PeakMin = 1,
            PeakMax = 80
        });
        var validated = StationConfigInspector.ValidateBlueprint(blueprint, plc, [], [plc], []);

        var result = await StationProvisioner.CreateAsync(
            [validated], null, "engineer", "模板创建", repository, changes);

        Assert.True(result.Created);
        Assert.False(result.SubmittedForReview);
        Assert.Equal(["ST010"], result.StationCodes);
        Assert.Contains("ST010", result.Message);
        Assert.Single(repository.SavedStations);
        Assert.Equal("ST010", repository.SavedStations[0].Code);
        Assert.Equal(blueprint.Station.Tags.Count, repository.SavedTags.Count);
        Assert.Equal(blueprint.Station.Curves.Count, repository.SavedCurves.Count);
        Assert.Contains(nameof(IConfigRepository.SaveStationAlarmAsync), repository.Calls);
        Assert.Contains(nameof(IConfigRepository.SaveCurveCriteriaAsync), repository.Calls);
    }

    [Fact]
    public async Task Provisioner_refuses_blocking_blueprint_before_any_write()
    {
        var repository = new FakeConfigRepository();
        var changes = new ConfigurationChangeService(repository, new Mock<IAuditLogger>().Object);
        var plc = SamplePlc();
        var blueprint = StationTemplateLibrary.Create("press_fit", plc, "ST010", "压装工站", 10, 1000);
        blueprint = blueprint.WithChecks(
            blueprint.Issues.Append(new StationConfigIssue(StationIssueSeverity.Error, "测试", "ST010", "存在冲突")).ToList(),
            blueprint.Conflicts);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StationProvisioner.CreateAsync([blueprint], null, "engineer", "模板创建", repository, changes));

        Assert.Contains("配置检查未通过", exception.Message);
        Assert.Empty(repository.SavedStations);
    }
}
