using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>
/// 工站工程工具界面：复制/批量偏移、模板库、比较、发布前检查与版本对比对话框的关键交互。
/// </summary>
public class StationEngineeringUiTests : WebTestBase
{
    private static PlcConnection SamplePlc() => new()
    {
        Id = 1,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static Station SampleOp10()
    {
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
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

    private (IRenderedComponent<MudDialogProvider> Provider, IDialogService Dialogs) RenderDialogHost()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        return (provider, Context.Services.GetRequiredService<IDialogService>());
    }

    [Fact]
    public async Task Copy_dialog_previews_offset_mapping_and_creates_shifted_station()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 2,
            PlcConnections = [plc],
            Stations = [source]
        };
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationCopyDialog>("工站复制", new DialogParameters
        {
            ["InitialStationId"] = 10
        });
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("地址映射预览", provider.Markup);
            Assert.Contains("OP20", provider.Markup);
            Assert.Contains("D200", provider.Markup);
            Assert.Contains("D220", provider.Markup);
            Assert.Contains("D230", provider.Markup);
        });

        ClickButton(provider, "创建工站");
        provider.WaitForAssertion(() => Assert.Single(Config.SavedStations));

        var saved = Config.SavedStations.Single();
        Assert.Equal("OP20", saved.Code);
        Assert.Equal("D200", saved.TriggerAddress);
        Assert.Equal("D210", saved.PalletCodeAddress);
        Assert.Contains(Config.SavedTags, tag => tag.Name == "压力" && tag.Address == "D220");
        Assert.Contains(Config.SavedTags, tag => tag.Name == "位移" && tag.Address == "D222");
        Assert.Contains(Config.SavedTags, tag => tag.Name == "结果" && tag.Address == "D230");
        Assert.Contains(nameof(IConfigRepository.SaveStationAlarmAsync), Config.Calls);
    }

    [Fact]
    public async Task Template_dialog_works_offline_without_plc_and_creates_station()
    {
        Config.Snapshot = new AppConfigurationSnapshot { Version = 1 };
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationTemplateDialog>("模板库", new DialogParameters());
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("没有 PLC 连接", provider.Markup);
            Assert.Contains("压装工站", provider.Markup);
            Assert.Contains("压力", provider.Markup);
            Assert.Contains("D1040", provider.Markup);
        });

        var create = provider.FindAll("button").Single(button => button.TextContent.Contains("按模板创建工站"));
        Assert.False(create.HasAttribute("disabled"));
        create.Click();
        provider.WaitForAssertion(() => Assert.Single(Config.SavedStations));

        Assert.Contains(nameof(IConfigRepository.SavePlcConnectionAsync), Config.Calls);
        Assert.Equal("ST010", Config.SavedStations.Single().Code);
        Assert.Equal("D1000", Config.SavedStations.Single().TriggerAddress);
        Assert.Contains(Config.SavedTags, tag => tag.Name == "压力" && tag.Address == "D1040");
        Assert.Contains(Config.SavedCurves, curve => curve.Code == "PRESS_CURVE");
    }

    [Fact]
    public async Task Compare_dialog_lists_field_level_differences()
    {
        var plc = SamplePlc();
        var source = SampleOp10();
        var copy = StationBlueprintBuilder.CloneForCopy(source, plc, "OP20", "压装工站20", 20, 100).Station;
        copy.Id = 20;
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [source, copy]
        };
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationCompareDialog>("工站比较", new DialogParameters
        {
            ["InitialStationId"] = 10
        });
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("OP10", provider.Markup);
            Assert.Contains("OP20", provider.Markup);
            Assert.Contains("D100", provider.Markup);
            Assert.Contains("D200", provider.Markup);
            Assert.Contains("修改", provider.Markup);
        });
    }

    [Fact]
    public async Task Publish_check_dialog_shows_issues_impact_and_manages_plans()
    {
        var plc = SamplePlc();
        var station = SampleOp10();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 3,
            Settings = new SystemSettings { ShiftStartHour = 8, ShiftLengthHours = 12, CollectEnabled = true },
            PlcConnections = [plc],
            Stations = [station]
        };
        var store = new MemoryStationPublishPlanStore();
        var existingPlan = new StationPublishPlan(
            "p1", 11, 3, "OP10", "换班发布", "admin",
            StationPublishTrigger.ShiftChange, DateTime.Now.AddHours(2), DateTime.Now.AddMinutes(-5),
            StationPublishPlanStatus.Pending);
        await store.SaveAsync(existingPlan);
        Context.Services.AddSingleton<IStationPublishPlanStore>(store);
        Context.Services.AddSingleton(new Mock<IConfigurationVersionService>().Object);

        var edited = ConfigChangeSummary.CloneEntity(station);
        edited.Name = "压装工站（改）";
        var (provider, dialogs) = RenderDialogHost();
        await dialogs.ShowAsync<StationPublishCheckDialog>("发布前检查", new DialogParameters
        {
            ["Station"] = edited,
            ["OccupiedAddress"] = "D140"
        });
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("发布前检查与影响分析", provider.Markup);
            Assert.Contains("影响分析", provider.Markup);
            Assert.Contains("受影响报表范围", provider.Markup);
            Assert.Contains("SPC 趋势", provider.Markup);
            Assert.Contains("配置发布计划", provider.Markup);
            Assert.Contains("等待窗口", provider.Markup);
        });

        var cancel = provider.FindAll("button").Single(button => button.TextContent.Trim() == "取消");
        cancel.Click();
        provider.WaitForAssertion(() =>
        {
            var updated = store.ListAsync().GetAwaiter().GetResult().Single();
            Assert.Equal(StationPublishPlanStatus.Canceled, updated.Status);
        });
    }

    [Fact]
    public async Task Revision_dialog_compares_station_fields_from_snapshot_and_blocks_rollback_while_collecting()
    {
        var plc = SamplePlc();
        var current = SampleOp10();
        current.Name = "压装工站";
        var older = SampleOp10();
        older.Name = "旧压装工站";
        older.TriggerAddress = "D120";
        var olderSnapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [older]
        };
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 4,
            Settings = new SystemSettings { CollectEnabled = true },
            PlcConnections = [plc],
            Stations = [current]
        };
        Config.RevisionHistory.Add(new ConfigurationRevisionSummary(
            7, 2, new DateTime(2026, 12, 20, 9, 30, 0), "admin", "调整工站参数",
            "Update", "Station", "OP10", "Passed", 1, "[]", ConfigurationVersionState.Published,
            "hash", new DateTime(2026, 12, 20, 9, 30, 0), 1));
        Config.RevisionDetails[7] = new ConfigurationRevision
        {
            Id = 7,
            ConfigVersion = 2,
            CreatedAt = new DateTime(2026, 12, 20, 9, 30, 0),
            UserName = "admin",
            Reason = "调整工站参数",
            Action = "Update",
            EntityType = "Station",
            EntityKey = "OP10",
            Status = ConfigurationVersionState.Published,
            SnapshotJson = ConfigurationSnapshotJson.Serialize(olderSnapshot)
        };
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationRevisionDialog>("版本比较", new DialogParameters
        {
            ["StationId"] = 10,
            ["StationCode"] = "OP10"
        });
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("字段差异", provider.Markup);
            Assert.Contains("旧压装工站", provider.Markup);
            Assert.Contains("D120", provider.Markup);
            Assert.Contains("当前采集处于启用状态", provider.Markup);
            Assert.Contains("回滚到修订 #7", provider.Markup);
        });
    }

    [Fact]
    public void Station_page_exposes_engineering_tool_buttons_and_opens_dialogs()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        var op20 = StationBlueprintBuilder.CloneForCopy(op10, plc, "OP20", "压装工站20", 20, 100).Station;
        op20.Id = 20;
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 2,
            PlcConnections = [plc],
            Stations = [op10, op20]
        };
        RenderPopoverHost();
        var cut = Context.Render<Stations>();

        var toolbar = cut.Find(".dt-station-engineering");
        Assert.Contains("复制 / 批量创建", toolbar.TextContent);
        Assert.Contains("模板库", toolbar.TextContent);
        Assert.Contains("工站比较", toolbar.TextContent);
        Assert.Contains("发布前检查", toolbar.TextContent);
        Assert.Contains("版本比较 / 回滚", toolbar.TextContent);
        cut.WaitForAssertion(() =>
        {
            var copyButton = cut.FindAll("button").Single(button => button.TextContent.Contains("复制 / 批量创建"));
            Assert.False(copyButton.HasAttribute("disabled"));
        });

        ClickButton(cut, "复制 / 批量创建");
        cut.WaitForAssertion(() => Assert.Contains(Dialogs.Shown, item => item.Title == "工站复制 / 批量创建"));

        ClickButton(cut, "模板库");
        cut.WaitForAssertion(() => Assert.Contains(Dialogs.Shown, item => item.Title == "工站模板库"));

        ClickButton(cut, "工站比较");
        cut.WaitForAssertion(() => Assert.Contains(Dialogs.Shown, item => item.Title == "工站配置比较"));

        ClickButton(cut, "发布前检查");
        cut.WaitForAssertion(() => Assert.Contains(Dialogs.Shown, item => item.Title == "发布前检查与影响分析"));

        ClickButton(cut, "版本比较 / 回滚");
        cut.WaitForAssertion(() => Assert.Contains(Dialogs.Shown, item => item.Title == "工站版本比较与回滚"));
    }
}
