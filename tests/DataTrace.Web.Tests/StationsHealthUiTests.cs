using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace DataTrace.Web.Tests;

public class StationsHealthUiTests : WebTestBase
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

    private IRenderedComponent<Stations> Render(Station station, bool plcConnected = true, bool mesEnabled = false)
    {
        var plc = Plc();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [station],
            Recipes = [ActiveRecipe()],
            Settings = new SystemSettings { ActiveRecipeId = 1, MesEnabled = mesEnabled }
        };
        if (plcConnected)
        {
            RuntimeStatus.UpsertPlc(new PlcRuntimeStatus
            {
                PlcConnectionId = plc.Id,
                Name = plc.Name,
                Connected = true,
                State = PlcConnectionState.Connected
            });
        }

        RenderPopoverHost();
        return Context.Render<Stations>();
    }

    private static Station ConflictStation(PlcConnection plc)
    {
        var station = Station(plc);
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float, unit: "kN"));
        station.Tags.Add(Tag(2, "测试结果", "D101", PlcDataType.Int16, purpose: TagPurpose.DiscreteResult,
            unit: "", lower: null, upper: null));
        station.Tags.Add(Tag(3, "温度", "D106", PlcDataType.Int16, unit: "℃"));
        return station;
    }

    [Fact]
    public void Health_panel_shows_grades_checks_and_conflict_reason_with_actions()
    {
        var cut = Render(ConflictStation(Plc()));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("工站配置实时健康检查", cut.Markup);
            Assert.Contains("必须修复 1", cut.Markup);
            Assert.Contains("尚未验证 1", cut.Markup);
            Assert.Contains("已验证通过", cut.Markup);
            Assert.Contains("建议优化 0", cut.Markup);
        });

        var conflictRow = cut.Find("tr[data-health-check=\"address-conflict\"]");
        Assert.Contains("地址冲突", conflictRow.TextContent);
        Assert.Contains("🔴 1 项冲突", conflictRow.TextContent);

        var plcRow = cut.Find("tr[data-health-check=\"plc-communication\"]");
        Assert.Contains("🟢 正常", plcRow.TextContent);

        var pointsRow = cut.Find("tr[data-health-check=\"points\"]");
        Assert.Contains("点位配置", pointsRow.TextContent);
        Assert.Contains("🟡 1 项待检查", pointsRow.TextContent);

        var mesRow = cut.Find("tr[data-health-check=\"mes\"]");
        Assert.Contains("MES 配置", mesRow.TextContent);
        Assert.Contains("⚪ 未启用", mesRow.TextContent);

        // 原因与处理建议直接给出示例信息，不藏在折叠面板里。
        Assert.Contains("原因：", cut.Markup);
        Assert.Contains("D100 配置为 Float，占用 D100、D101。", cut.Markup);
        Assert.Contains("点位「测试结果」同时使用 D101", cut.Markup);
        Assert.Contains("重叠范围 D101", cut.Markup);
        Assert.Contains("建议：建议检查测试结果地址，当前配置中 D102～D105 未被占用。", cut.Markup);
        Assert.Contains("定位冲突点位", cut.Markup);
        Assert.Contains("查看地址地图", cut.Markup);

        var allNav = cut.FindAll("a").Concat(cut.FindAll("button")).ToList();
        Assert.Contains(allNav, item => item.TextContent.Contains("查看地址地图")
                                        && string.Equals(item.GetAttribute("href"), "/plc-address-map", StringComparison.Ordinal));
        Assert.Contains(cut.FindAll("button"), item => item.TextContent.Contains("定位冲突点位"));
    }

    [Fact]
    public void Trigger_edit_updates_health_immediately_without_saving()
    {
        var plc = Plc();
        var station = Station(plc);
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        var cut = Render(station);
        cut.WaitForAssertion(() => Assert.Contains("工站配置实时健康检查", cut.Markup));
        cut.WaitForAssertion(() =>
            Assert.Contains("🟢 正常", cut.Find("tr[data-health-check=\"trigger-address\"]").TextContent));

        TypeInto(cut, "触发 / 回写地址", "M100");

        cut.WaitForAssertion(() =>
        {
            var row = cut.Find("tr[data-health-check=\"trigger-address\"]");
            Assert.Contains("🔴", row.TextContent);
            Assert.Contains("必须修复", row.TextContent);
            Assert.Contains("定位触发地址", cut.Markup);
        });
        Assert.Empty(Config.SavedStations);

        // 点击异常状态可直接定位到触发地址输入框。
        Context.JSInterop.Setup<bool>("dtFocusValidation", _ => true).SetResult(true);
        cut.Find("button[aria-label=\"定位 触发地址 异常\"]").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains(Context.JSInterop.Invocations["dtFocusValidation"],
                invocation => invocation.Arguments.Count > 0 && Equals(invocation.Arguments[0], "trigger")));

        TypeInto(cut, "触发 / 回写地址", "D1000");
        cut.WaitForAssertion(() =>
        {
            var row = cut.Find("tr[data-health-check=\"trigger-address\"]");
            Assert.DoesNotContain("🔴", row.TextContent);
            Assert.Contains("🟢 正常", row.TextContent);
        });
    }

    [Fact]
    public void Locate_conflict_point_button_opens_the_conflicting_tag_dialog()
    {
        var tagParams = new List<DialogParameters>();
        Dialogs.Mock
            .Setup(d => d.ShowAsync<TagEditDialog>(
                It.IsAny<string>(), It.IsAny<DialogParameters>(), It.IsAny<DialogOptions>()))
            .Returns((string _, DialogParameters parameters, DialogOptions _) =>
            {
                tagParams.Add(parameters);
                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult<DialogResult?>(DialogResult.Cancel()));
                return Task.FromResult(reference.Object);
            });
        var cut = Render(ConflictStation(Plc()));
        cut.WaitForAssertion(() => Assert.Contains("定位冲突点位", cut.Markup));

        cut.FindAll("button").First(button => button.TextContent.Contains("定位冲突点位")).Click();

        cut.WaitForAssertion(() =>
        {
            var dialogs = tagParams.Where(parameters => parameters.Get<TagDefinition>("Tag") is not null).ToList();
            var opened = Assert.Single(dialogs);
            Assert.Equal("测试结果", opened.Get<TagDefinition>("Tag")!.Name);
            Assert.False(opened.Get<bool>("IsNew"));
        });
    }
}
