using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

/// <summary>PLC 地址内存地图页面：占用/重叠/空闲展示、筛选、保留区、连续空闲地址与修改前后对比。</summary>
public class PlcAddressMapPageTests : WebTestBase
{
    private static PlcConnection Keyence() => new()
    {
        Id = 1,
        Name = "基恩士 KV",
        Brand = PlcBrand.KeyenceKv,
        Host = "192.168.1.50",
        Port = 6000,
        MergeGapWords = 16,
        Enabled = true
    };

    private static TagDefinition Tag(int id, int stationId, string name, string address, PlcDataType type, int length = 0)
        => new()
        {
            Id = id,
            StationId = stationId,
            Name = name,
            Address = address,
            DataType = type,
            Length = length,
            Source = TagDataSource.Plc,
            Scale = 1,
            Offset = 0,
            Enabled = true,
            PositionIndex = 1
        };

    private static Station ExampleStation()
    {
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            PositionCount = 1,
            Enabled = true
        };
        station.Tags.Add(Tag(1, 10, "压装压力", "D100", PlcDataType.Float));
        station.Tags.Add(Tag(2, 10, "压装位移", "D102", PlcDataType.Float));
        station.Tags.Add(Tag(3, 10, "检测结果", "D104", PlcDataType.Int16));
        station.Tags.Add(Tag(4, 10, "产品条码", "D110", PlcDataType.String, length: 20));
        station.Tags.Add(Tag(5, 10, "产品型号", "D118", PlcDataType.Int32));
        return station;
    }

    private static Station SecondStation()
    {
        var station = new Station
        {
            Id = 20,
            PlcConnectionId = 1,
            Code = "ST020",
            Name = "检测工站",
            Sequence = 20,
            PositionCount = 1,
            Enabled = true
        };
        station.Tags.Add(Tag(6, 20, "检测压力", "D500", PlcDataType.Float));
        return station;
    }

    private IRenderedComponent<PlcAddressMap> RenderPage(IReadOnlyList<Station>? stations = null)
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Keyence()],
            Stations = stations ?? [ExampleStation()]
        };
        RenderPopoverHost();
        return Context.Render<PlcAddressMap>();
    }

    [Fact]
    public void Memory_map_page_shows_rows_statuses_warning_and_links_to_config()
    {
        var cut = RenderPage();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("PLC 地址内存地图", cut.Markup);
            Assert.Contains("D100～D101", cut.Markup);
            Assert.Contains("压装压力", cut.Markup);
            Assert.Contains("Float", cut.Markup);
            Assert.Contains("🟢 已使用", cut.Markup);
            Assert.Contains("D105～D109", cut.Markup);
            Assert.Contains("⚪ 空闲", cut.Markup);
            Assert.Contains("D118～D119", cut.Markup);
            Assert.Contains("产品型号", cut.Markup);
            Assert.Contains("🔴 地址重叠", cut.Markup);
            Assert.Contains("软件未配置的地址无法直接认定为 PLC 实际空闲地址", cut.Markup);
            Assert.Contains("分块读取边界", cut.Markup);
        });

        var pressureLink = cut.FindAll("a").Single(link => link.TextContent.Trim() == "D100～D101");
        Assert.Equal("/config/stations?station=10&tag=1", pressureLink.GetAttribute("href"));
        Assert.Contains("打开配置 压装压力", cut.Markup);
    }

    [Fact]
    public async Task Memory_map_page_filters_by_area_and_station()
    {
        var cut = RenderPage([ExampleStation(), SecondStation()]);
        cut.WaitForAssertion(() => Assert.Contains("检测压力", cut.Markup));

        var stationSelect = cut.FindComponents<MudSelect<int>>()
            .Single(component => component.Markup.Contains("工站筛选", StringComparison.Ordinal));
        await cut.InvokeAsync(() => stationSelect.Instance.ValueChanged.InvokeAsync(20));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("检测压力", cut.Markup);
            Assert.DoesNotContain("压装压力", cut.Markup);
            Assert.DoesNotContain("D100～D101", cut.Markup);
        });

        var areaSelect = cut.FindComponents<MudSelect<string>>()
            .Single(component => component.Markup.Contains("存储区域筛选", StringComparison.Ordinal));
        await cut.InvokeAsync(() => areaSelect.Instance.ValueChanged.InvokeAsync("W"));
        cut.WaitForAssertion(() => Assert.DoesNotContain("检测压力", cut.Markup));
    }

    [Fact]
    public async Task Reservation_can_be_added_and_free_address_search_skips_it()
    {
        var store = new MemoryPlcAddressReserveStore();
        Context.Services.AddSingleton<IPlcAddressReserveStore>(store);
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("D100～D101", cut.Markup));

        cut.Find("input[aria-label=\"保留区名称\"]").Input("PLC保留");
        cut.Find("input[aria-label=\"保留区地址范围\"]").Input("D102～D109");
        ClickButton(cut, "添加保留区");
        cut.WaitForAssertion(() =>
        {
            Assert.Contains(cut.FindAll(".mud-chip").Select(chip => chip.TextContent),
                text => text.Contains("PLC保留") && text.Contains("D102～D109"));
            Assert.Contains(cut.FindAll("table tbody tr"),
                row => row.TextContent.Contains("D102～D109") && row.TextContent.Contains("保留"));
        });
        Assert.Single(await store.ListAsync(1));

        cut.Find("input[aria-label=\"需要连续字数\"]").Input("2");
        cut.Find("input[aria-label=\"空闲区起始地址\"]").Input("D102");
        ClickButton(cut, "查找连续空闲地址");
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("连续空闲地址结果", cut.Markup);
            Assert.Contains("D120～D121", cut.Markup);
        });
    }

    [Fact]
    public void Refreshing_after_config_change_shows_before_after_address_diff()
    {
        var cut = RenderPage();
        cut.WaitForAssertion(() => Assert.Contains("D100～D101", cut.Markup));
        Assert.Contains("没有地址变化", cut.Markup);

        var station = Config.Snapshot.Stations.Single();
        station.Tags.Single(tag => tag.Name == "压装压力").Address = "D140";
        ClickButton(cut, "刷新");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("地址变化对比表", cut.Markup);
            Assert.Contains("地址变化", cut.Markup);
            Assert.Contains("D140～D141", cut.Markup);
            Assert.Contains("D100～D101 · Float", cut.Markup);
        });
    }
}
