using Bunit;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

public class StationUsabilityTests : WebTestBase
{
    private void SetupStationServices()
    {
        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<AiAssistantUiState>();
        RenderPopoverHost();
    }

    private static PlcConnection SamplePlc() => new()
    {
        Id = 1,
        Name = "PLC-1",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static Station SampleStation(int id, string code, int seq, bool enabled = true, string trigger = "D100")
    {
        var st = new Station
        {
            Id = id,
            PlcConnectionId = 1,
            Code = code,
            Name = $"{code} 工站",
            Sequence = seq,
            TriggerAddress = trigger,
            TriggerValue = 1,
            PalletCodeAddress = $"D{110 + seq}",
            PalletCodeLength = 16,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = enabled
        };
        st.Tags.Add(new TagDefinition
        {
            Id = id * 10 + 1,
            StationId = id,
            Name = "压力",
            Address = $"D{120 + seq}",
            DataType = PlcDataType.Float,
            Source = TagDataSource.Plc,
            LowerLimit = 0,
            UpperLimit = 50,
            Enabled = true
        });
        st.Tags.Add(new TagDefinition
        {
            Id = id * 10 + 2,
            StationId = id,
            Name = "计算功率",
            Address = "",
            Expression = "压力 * 2",
            DataType = PlcDataType.Float,
            Source = TagDataSource.Computed,
            Enabled = false
        });
        var curve = new CurveDefinition
        {
            Id = id * 10 + 3,
            StationId = id,
            Code = "C1",
            Name = "压装曲线",
            PointCount = 20,
            PositionIndex = 1,
            Enabled = true
        };
        curve.Series.Add(new CurveSeries
        {
            Role = SeriesRole.Y,
            Name = "压力",
            StartAddress = $"D{300 + seq}",
            DataType = PlcDataType.Float
        });
        st.Curves.Add(curve);
        return st;
    }

    [Fact]
    public void Left_station_list_shows_disabled_and_must_fix_badges()
    {
        var plc = SamplePlc();
        var healthy = SampleStation(1, "OP10", 10, enabled: true, trigger: "D100");
        var brokenDisabled = SampleStation(2, "OP20", 20, enabled: false, trigger: ""); // 触发地址为空 -> MustFix
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [healthy, brokenDisabled]
        };
        SetupStationServices();

        var cut = Context.Render<Stations>();

        cut.WaitForAssertion(() =>
        {
            var listMarkup = cut.Find(".dt-station-list").InnerHtml;
            Assert.Contains("停用", listMarkup);
            Assert.Contains("待修复", listMarkup);
        });
    }

    [Fact]
    public void Tags_and_curves_tabs_support_search_filter_and_row_copy()
    {
        var plc = SamplePlc();
        var station = SampleStation(1, "OP10", 10);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [station]
        };
        SetupStationServices();

        var cut = Context.Render<Stations>();
        // 页面初始化会重绘页签。每次点击前重新查找，避免点到已经离开渲染树的旧节点。
        cut.WaitForAssertion(() => Assert.Contains("保存 OP10", cut.Markup));
        cut.WaitForAssertion(() =>
        {
            var tab = cut.FindAll(".mud-tab").First(t => t.TextContent.Contains("点位"));
            tab.Click();
            Assert.Contains("复制点位 压力", cut.Markup);
            Assert.Contains("计算功率", cut.Markup);
        });

        cut.WaitForAssertion(() =>
            Assert.Single(cut.FindAll("input"), i => i.GetAttribute("aria-label") == "搜索点位"));
        cut.FindAll("input").Single(i => i.GetAttribute("aria-label") == "搜索点位").Input("D130");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("复制点位 压力", cut.Markup);
            Assert.DoesNotContain("复制点位 计算功率", cut.Markup);
        });

        cut.WaitForAssertion(() =>
        {
            var tab = cut.FindAll(".mud-tab").First(t => t.TextContent.Contains("曲线"));
            tab.Click();
            Assert.Contains("复制曲线 C1", cut.Markup);
        });
    }

    [Fact]
    public void Editing_station_shows_discard_button_and_restores_original_value()
    {
        var plc = SamplePlc();
        var station = SampleStation(1, "OP10", 10);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [station]
        };
        SetupStationServices();

        var cut = Context.Render<Stations>();
        cut.WaitForAssertion(() => Assert.DoesNotContain("放弃改动", cut.Markup));

        var nameInput = cut.FindAll("input").Single(i => i.GetAttribute("aria-label") == "工站名称");
        nameInput.Input("临时修改名");

        cut.WaitForAssertion(() => Assert.Contains("放弃改动", cut.Markup));

        var discardBtn = cut.FindAll("button").Single(b => b.TextContent.Contains("放弃改动"));
        discardBtn.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("放弃改动", cut.Markup);
            Assert.Contains("OP10 工站", cut.Markup);
        });
    }
}
