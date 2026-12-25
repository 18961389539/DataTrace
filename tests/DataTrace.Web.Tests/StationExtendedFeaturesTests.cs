using Bunit;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

public class StationExtendedFeaturesTests : WebTestBase
{
    private (IRenderedComponent<MudDialogProvider> Provider, IDialogService Dialogs) RenderDialogHost()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        return (provider, Context.Services.GetRequiredService<IDialogService>());
    }

    private static PlcConnection SamplePlc(PlcBrand brand = PlcBrand.Simulator) => new()
    {
        Id = 1,
        Name = "SimPLC",
        Brand = brand,
        Host = "127.0.0.1",
        Port = 5000,
        Enabled = true
    };

    private static Station SampleStation()
    {
        var st = new Station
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
        st.Tags.Add(new TagDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "压力",
            Address = "D120",
            DataType = PlcDataType.Float,
            Source = TagDataSource.Plc,
            LowerLimit = 0,
            UpperLimit = 50,
            Enabled = true
        });
        st.Tags.Add(new TagDefinition
        {
            Id = 2,
            StationId = 10,
            Name = "压装比",
            Address = "",
            Expression = "压力 * 2",
            DataType = PlcDataType.Float,
            Source = TagDataSource.Computed,
            Enabled = true
        });
        st.Curves.Add(new CurveDefinition
        {
            Id = 1,
            StationId = 10,
            Code = "C1",
            Name = "主曲线",
            PointCount = 50,
            PositionIndex = 1,
            Enabled = true
        });
        return st;
    }

    [Fact]
    public async Task TagBatchEditDialog_BlocksDeleteWhenComputedTagDependsOnSelectedTag()
    {
        var station = SampleStation();
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<TagBatchEditDialog>("批量编辑点位", new DialogParameters
        {
            ["Tags"] = station.Tags.ToList()
        });

        provider.WaitForAssertion(() => Assert.Contains("批量删除选中", provider.Markup));

        // 取消勾选 计算点位 "压装比"，只保留删除 "压力"
        var ratioChip = provider.FindAll(".mud-chip").Single(c => c.TextContent.Contains("压装比"));
        ratioChip.Click();

        var deleteBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("批量删除选中"));
        deleteBtn.Click();

        provider.WaitForAssertion(() => Assert.Contains("压力", provider.Markup));
    }

    [Fact]
    public async Task CurveBatchEditDialog_UpdatesSelectedCurves()
    {
        var station = SampleStation();
        var (provider, dialogs) = RenderDialogHost();

        var dialogRef = await dialogs.ShowAsync<CurveBatchEditDialog>("批量编辑曲线", new DialogParameters
        {
            ["Curves"] = station.Curves.ToList()
        });

        provider.WaitForAssertion(() => Assert.Contains("C1 · 主曲线", provider.Markup));

        var pointCheckbox = provider.FindComponents<MudCheckBox<bool>>().ElementAt(1).Find("input");
        pointCheckbox.Change(true);

        var applyBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("应用修改"));
        applyBtn.Click();

        var result = await dialogRef.Result;
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        var updated = Assert.IsAssignableFrom<IReadOnlyList<CurveDefinition>>(result.Data);
        Assert.Single(updated);
    }

    [Fact]
    public void Simulate_page_renders_focused_station_panel_from_query()
    {
        var plc = SamplePlc(PlcBrand.Simulator);
        var station = SampleStation();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [station]
        };
        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<AiAssistantUiState>();
        RenderPopoverHost();

        var nav = Context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/simulate?station=OP10");

        var cut = Context.Render<Simulate>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("联调工站：OP10 压装工站", cut.Markup);
            Assert.Contains("触发 OP10 采集一次", cut.Markup);
            Assert.Contains("压力(D120:Float)", cut.Markup);
        });
    }

    [Fact]
    public void CustomTemplateMapper_ExportAndImportJson_RoundTrips()
    {
        var plc = SamplePlc(PlcBrand.MitsubishiMc3E);
        var station = SampleStation();
        var tpl = CustomStationTemplateMapper.FromStation(
            station, plc, "标准压装模板", "说明", "专机", "tester");

        var json = CustomStationTemplateMapper.ExportJson([tpl]);
        var imported = CustomStationTemplateMapper.ImportJson(json);

        var item = Assert.Single(imported);
        Assert.Equal("标准压装模板", item.Name);
        Assert.Equal("专机", item.Category);
        Assert.Equal(2, item.Station.Tags.Count);
    }

    [Fact]
    public async Task CustomTemplateEditDialog_SavesUpdatedMetadataAndTags()
    {
        var plc = SamplePlc(PlcBrand.MitsubishiMc3E);
        var station = SampleStation();
        var tpl = await CustomTemplates.SaveAsync(
            CustomStationTemplateMapper.FromStation(station, plc, "旧模板名", "旧说明", "专机", "tester"));

        var (provider, dialogs) = RenderDialogHost();
        var dialogRef = await dialogs.ShowAsync<CustomTemplateEditDialog>("编辑自定义模板", new DialogParameters
        {
            ["Template"] = tpl
        });

        provider.WaitForAssertion(() => Assert.Contains("旧模板名", provider.Markup));

        var nameInput = provider.FindAll("input").Single(i => i.GetAttribute("aria-label") == "编辑模板名称");
        nameInput.Input("新模板名");

        var saveBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("保存模板修改"));
        saveBtn.Click();

        var result = await dialogRef.Result;
        Assert.NotNull(result);
        Assert.False(result!.Canceled);
        var saved = Assert.IsType<CustomStationTemplate>(result.Data);
        Assert.Equal("新模板名", saved.Name);
        var inStore = await CustomTemplates.ListAsync();
        Assert.Equal("新模板名", Assert.Single(inStore).Name);
    }
}
