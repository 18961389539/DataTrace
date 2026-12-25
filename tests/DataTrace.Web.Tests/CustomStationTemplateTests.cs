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

public class CustomStationTemplateTests : WebTestBase
{
    private (IRenderedComponent<MudDialogProvider> Provider, IDialogService Dialogs) RenderDialogHost()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        return (provider, Context.Services.GetRequiredService<IDialogService>());
    }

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
            Name = "专机压装工站",
            Sequence = 10,
            TriggerAddress = "D100",
            TriggerValue = 1,
            PalletCodeAddress = "D110",
            PalletCodeLength = 16,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = true
        };
        var tag = new TagDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "压力",
            Address = "D120",
            DataType = PlcDataType.Float,
            Unit = "kN",
            LowerLimit = 0,
            UpperLimit = 50,
            PositionIndex = 1,
            Enabled = true
        };
        station.Tags.Add(tag);
        station.Alarms.Add(new StationAlarmDefinition
        {
            Id = 1,
            StationId = 10,
            Name = "压力过高",
            TagDefinitionId = 1,
            Compare = StationAlarmCompare.Above,
            Limit = 50,
            Enabled = true
        });
        return station;
    }

    [Fact]
    public async Task FileCustomStationTemplateStore_SavesListsAndDeletesTemplates()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dt-tpl-test-{Guid.NewGuid():N}");
        try
        {
            var store = new FileCustomStationTemplateStore(dir);
            var plc = SamplePlc();
            var op10 = SampleOp10();
            var template = CustomStationTemplateMapper.FromStation(
                op10, plc, "专机压装模板", "测试说明", "专机", "tester");

            var saved = await store.SaveAsync(template);
            var list = await store.ListAsync();
            var loaded = Assert.Single(list);
            Assert.Equal(saved.Id, loaded.Id);
            Assert.Equal("专机压装模板", loaded.Name);
            Assert.Equal(100, loaded.BaseOffset);

            await store.DeleteAsync(saved.Id);
            Assert.Empty(await store.ListAsync());
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void CustomStationTemplateMapper_ShiftsAddressesByOffsetDelta()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        var template = CustomStationTemplateMapper.FromStation(
            op10, plc, "专机压装模板", "测试说明", "专机", "tester");

        var blueprint = CustomStationTemplateMapper.ToBlueprint(
            template, plc, "OP20", "二号压装站", 20, targetBaseOffset: 500);

        Assert.Equal("OP20", blueprint.Station.Code);
        Assert.Equal("D500", blueprint.Station.TriggerAddress);
        Assert.Equal("D510", blueprint.Station.PalletCodeAddress);
        Assert.Equal("D520", Assert.Single(blueprint.Station.Tags).Address);
        Assert.Equal("压力", Assert.Single(blueprint.AlarmTagLinks).TagName);
    }

    [Fact]
    public async Task SaveTemplateDialog_SavesCustomTemplateToStore()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationSaveTemplateDialog>("保存工站为自定义模板", new DialogParameters
        {
            ["Station"] = op10,
            ["Plc"] = plc
        });

        provider.WaitForAssertion(() => Assert.Contains("保存工站为自定义模板", provider.Markup));

        var saveButton = provider.FindAll("button").Single(b => b.TextContent.Contains("保存为模板"));
        saveButton.Click();

        provider.WaitForAssertion(async () =>
        {
            var saved = await CustomTemplates.ListAsync();
            Assert.Single(saved);
            Assert.Contains("专机压装工站", saved[0].Name);
        });
    }

    [Fact]
    public async Task TemplateDialog_ListsCustomTemplates_AndInstantiatesStation()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        var template = CustomStationTemplateMapper.FromStation(
            op10, plc, "产线标准压装模板", "沉淀模板", "自定义", "tester");
        await CustomTemplates.SaveAsync(template);

        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [op10]
        };

        var (provider, dialogs) = RenderDialogHost();
        await dialogs.ShowAsync<StationTemplateDialog>("工站模板库", new DialogParameters
        {
            ["InitialPlcId"] = 1
        });

        provider.WaitForAssertion(() => Assert.Contains("工艺模板", provider.Markup));

        var select = provider.FindComponent<MudSelect<string>>();
        await select.InvokeAsync(async () =>
        {
            await select.Instance.SelectOption($"custom:{template.Id}");
        });

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("[自定义", provider.Markup);
            Assert.Contains("删除模板", provider.Markup);
        });

        var createBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("按模板创建工站"));
        createBtn.Click();

        provider.WaitForAssertion(() => Assert.Single(Config.SavedStations));
        Assert.Equal("D1000", Config.SavedStations.Single().TriggerAddress);
    }

    [Fact]
    public void Stations_page_shows_save_as_template_button()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [op10]
        };
        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<AiAssistantUiState>();
        RenderPopoverHost();

        var cut = Context.Render<Stations>();

        cut.WaitForAssertion(() => Assert.Contains("存为模板", cut.Markup));
    }
}
