using Bunit;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

public class StationTransferUiTests : WebTestBase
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
        return station;
    }

    [Fact]
    public async Task Export_dialog_renders_stations_and_triggers_json_download()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [op10]
        };
        Context.JSInterop.SetupVoid("dtDownload", _ => true).SetVoidResult();
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationExportDialog>("导出工站配置", new DialogParameters
        {
            ["InitialStationId"] = 10
        });

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("OP10 · 压装工站", provider.Markup);
            Assert.Contains("1 个点位", provider.Markup);
        });

        var exportBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("导出 JSON"));
        exportBtn.Click();

        provider.WaitForAssertion(() =>
        {
            var invocation = Assert.Single(Context.JSInterop.Invocations, i => i.Identifier == "dtDownload");
            Assert.EndsWith(".json", invocation.Arguments[0]?.ToString());
        });
    }

    [Fact]
    public async Task Import_dialog_renders_upload_and_policy_controls()
    {
        var plc = SamplePlc();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = []
        };
        var (provider, dialogs) = RenderDialogHost();

        await dialogs.ShowAsync<StationImportDialog>("导入工站配置", new DialogParameters
        {
            ["InitialPlcId"] = 1
        });

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("导入工站配置（JSON）", provider.Markup);
            Assert.Contains("同名编码冲突策略", provider.Markup);
            Assert.Contains("顺序冲突时自动顺延", provider.Markup);
        });
    }

    [Fact]
    public void Stations_page_shows_export_and_import_actions()
    {
        var plc = SamplePlc();
        var op10 = SampleOp10();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [op10]
        };

        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<DataTrace.Web.Services.AiAssistantUiState>();
        RenderPopoverHost();
        var cut = Context.Render<Stations>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("导出配置", cut.Markup);
            Assert.Contains("导入配置", cut.Markup);
        });

        var tagsTab = cut.FindAll(".mud-tab").Single(t => t.TextContent.Contains("点位"));
        tagsTab.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("导出 Excel", cut.Markup);
            Assert.Contains("导出 CSV", cut.Markup);
        });
    }
}
