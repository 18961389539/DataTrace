using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace DataTrace.Web.Tests;

/// <summary>工站页与点位编辑器的衔接：保存并新增、保存后自动推荐下一个地址。</summary>
public class StationsTagEditorFlowTests : WebTestBase
{
    private static PlcConnection Mitsubishi() => new()
    {
        Id = 1,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static Station Station() => new()
    {
        Id = 10,
        PlcConnectionId = 1,
        Code = "ST010",
        Name = "上料工站",
        Sequence = 10,
        TriggerAddress = "D1000",
        TriggerValue = 1,
        PositionCount = 1,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Enabled = true
    };

    private IRenderedComponent<Stations> Render(Station? station = null)
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Mitsubishi()],
            Stations = [station ?? Station()]
        };
        RenderPopoverHost();
        return Context.Render<Stations>();
    }

    [Fact]
    public async Task Save_and_new_saves_current_tag_and_reopens_with_next_address_and_common_parameters()
    {
        var tagParams = new List<DialogParameters>();
        var savedTag = new TagDefinition
        {
            Id = 0,
            StationId = 10,
            Name = "新压力",
            Address = "D102",
            DataType = PlcDataType.Float,
            Scale = 0.01,
            Unit = "kN",
            LowerLimit = 10,
            UpperLimit = 20,
            IsRequired = true,
            Enabled = true,
            PositionIndex = 1
        };
        var results = new Queue<DialogResult?>(
        [
            DialogResult.Ok(new TagSaveAndNextRequest(savedTag)),
            DialogResult.Cancel()
        ]);
        Dialogs.Mock
            .Setup(d => d.ShowAsync<TagEditDialog>(
                It.IsAny<string>(), It.IsAny<DialogParameters>(), It.IsAny<DialogOptions>()))
            .Returns((string _, DialogParameters parameters, DialogOptions _) =>
            {
                tagParams.Add(parameters);
                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult(results.Dequeue()));
                return Task.FromResult(reference.Object);
            });

        var station = Station();
        station.Tags.Add(new TagDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "旧压力",
            Address = "D100",
            DataType = PlcDataType.Float,
            Unit = "kN",
            Enabled = true,
            PositionIndex = 1
        });
        var cut = Render(station);
        var pointsTab = cut.FindAll(".mud-tab").First(t => t.TextContent.Contains("点位"));
        pointsTab.Click();
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("button"), b => b.TextContent.Contains("新增点位")));
        ClickButton(cut, "新增点位");

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, tagParams.Count);
            Assert.Contains(Config.SavedTags, tag => tag.Name == "新压力" && tag.Address == "D102");
        });

        // 普通「新增点位」也会按上一点位自动推荐下一个可用地址。
        var firstTag = tagParams[0].Get<TagDefinition>("Tag")!;
        Assert.Equal("D102", firstTag.Address);
        Assert.Equal("旧压力", tagParams[0].Get<TagDefinition>("PreviousTag")!.Name);

        var secondTag = tagParams[1].Get<TagDefinition>("Tag")!;
        Assert.Equal("", secondTag.Name);
        Assert.Equal("D104", secondTag.Address);
        Assert.Equal(PlcDataType.Float, secondTag.DataType);
        Assert.Equal(0.01, secondTag.Scale);
        Assert.Equal("kN", secondTag.Unit);
        Assert.Equal(10, secondTag.LowerLimit);
        Assert.Equal(20, secondTag.UpperLimit);
        var previous = tagParams[1].Get<TagDefinition>("PreviousTag")!;
        Assert.Equal("新压力", previous.Name);
    }

    [Fact]
    public async Task New_tag_recommendation_skips_engineer_reserved_zone()
    {
        var plc = Mitsubishi();
        await AddressReserves.SaveAsync(plc.Id, [new PlcAddressReservation("PLC 程序保留", "D102～D103")]);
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

        var station = Station();
        station.Tags.Add(new TagDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "旧压力",
            Address = "D100",
            DataType = PlcDataType.Float,
            Enabled = true,
            PositionIndex = 1
        });
        var cut = Render(station);
        cut.FindAll(".mud-tab").First(t => t.TextContent.Contains("点位")).Click();
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll("button"), b => b.TextContent.Contains("新增点位")));
        ClickButton(cut, "新增点位");

        cut.WaitForAssertion(() =>
        {
            var first = Assert.Single(tagParams);
            Assert.Equal("D104", first.Get<TagDefinition>("Tag")!.Address);
        });
    }

    [Fact]
    public async Task Address_map_query_opens_target_station_and_tag_dialog()
    {
        var station = Station();
        station.Tags.Add(new TagDefinition
        {
            Id = 7,
            StationId = 10,
            Name = "旧压力",
            Address = "D100",
            DataType = PlcDataType.Float,
            Enabled = true,
            PositionIndex = 1
        });
        station.Tags.Add(new TagDefinition
        {
            Id = 8,
            StationId = 10,
            Name = "旧位移",
            Address = "D104",
            DataType = PlcDataType.Float,
            Enabled = true,
            PositionIndex = 1
        });
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Mitsubishi()],
            Stations = [station]
        };
        var opened = new List<DialogParameters>();
        Dialogs.Mock
            .Setup(d => d.ShowAsync<TagEditDialog>(
                It.IsAny<string>(), It.IsAny<DialogParameters>(), It.IsAny<DialogOptions>()))
            .Returns((string _, DialogParameters parameters, DialogOptions _) =>
            {
                opened.Add(parameters);
                var reference = new Mock<IDialogReference>();
                reference.SetupGet(r => r.Result).Returns(() => Task.FromResult<DialogResult?>(DialogResult.Cancel()));
                return Task.FromResult(reference.Object);
            });
        RenderPopoverHost();
        Context.Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/config/stations?station=10&tag=7");

        var cut = Context.Render<Stations>();

        cut.WaitForAssertion(() =>
        {
            var first = Assert.Single(opened);
            Assert.Equal("旧压力", first.Get<TagDefinition>("Tag")!.Name);
        });
    }
}
