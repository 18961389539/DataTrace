using Bunit;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace DataTrace.Web.Tests;

public class StationBatchTests : WebTestBase
{
    private (IRenderedComponent<MudDialogProvider> Provider, IDialogService Dialogs) RenderDialogHost()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        return (provider, Context.Services.GetRequiredService<IDialogService>());
    }

    private static PlcConnection SamplePlc(int id = 1, string name = "PLC-1") => new()
    {
        Id = id,
        Name = name,
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000 + id,
        Enabled = true
    };

    private static Station SampleStation(int id, string code, int sequence, int plcId = 1, int baseWord = 100, bool enabled = true) => new()
    {
        Id = id,
        PlcConnectionId = plcId,
        Code = code,
        Name = $"{code} 工站",
        Sequence = sequence,
        TriggerAddress = $"D{baseWord}",
        TriggerValue = 1,
        PalletCodeAddress = $"D{baseWord + 10}",
        PalletCodeLength = 16,
        PalletCodeDataType = PlcDataType.String,
        PositionCount = 1,
        Enabled = enabled
    };

    [Fact]
    public async Task SetEnabledBatchAsync_UpdatesOnlyStationsWithDifferentState()
    {
        var s1 = SampleStation(1, "OP10", 10, enabled: true);
        var s2 = SampleStation(2, "OP20", 20, enabled: false);
        var repo = new Mock<IConfigRepository>();
        repo.Setup(r => r.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppConfigurationSnapshot { Stations = [s1, s2] });
        repo.Setup(r => r.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var saved = new List<Station>();
        var changes = new Mock<IConfigurationChanges>();
        changes.Setup(c => c.SaveStationAsync(It.IsAny<Station>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<Station, ConfigAudit, CancellationToken>((st, _, _) => saved.Add(st))
            .Returns(Task.CompletedTask);

        var result = await StationBatchService.SetEnabledBatchAsync(
            [1, 2], enabled: false, "tester", repo.Object, changes.Object);

        Assert.Equal(1, result.AffectedCount);
        Assert.Single(saved);
        Assert.Equal("OP10", saved[0].Code);
        Assert.False(saved[0].Enabled);
    }

    [Fact]
    public async Task MovePlcBatchAsync_BlocksWhenAddressConflictsOnTargetPlc()
    {
        var plc1 = SamplePlc(1, "PLC-1");
        var plc2 = SamplePlc(2, "PLC-2");
        var s1 = SampleStation(1, "OP10", 10, plcId: 1, baseWord: 100);
        var peerOnPlc2 = SampleStation(2, "OP20", 20, plcId: 2, baseWord: 100);

        var repo = new Mock<IConfigRepository>();
        repo.Setup(r => r.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppConfigurationSnapshot { PlcConnections = [plc1, plc2], Stations = [s1, peerOnPlc2] });
        var changes = new Mock<IConfigurationChanges>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StationBatchService.MovePlcBatchAsync([1], 2, "tester", repo.Object, changes.Object));

        Assert.Contains("地址冲突", ex.Message);
    }

    [Fact]
    public async Task ApplySequenceOrderAsync_SavesReorderedStations()
    {
        var s1 = SampleStation(1, "OP10", 10, baseWord: 100);
        var s2 = SampleStation(2, "OP20", 20, baseWord: 200);
        var repo = new Mock<IConfigRepository>();
        repo.Setup(r => r.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppConfigurationSnapshot { Stations = [s1, s2] });
        repo.Setup(r => r.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var saved = new List<Station>();
        var changes = new Mock<IConfigurationChanges>();
        changes.Setup(c => c.SaveStationAsync(It.IsAny<Station>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<Station, ConfigAudit, CancellationToken>((st, _, _) => saved.Add(st))
            .Returns(Task.CompletedTask);

        var plan = StationBatchService.BuildSequencePlan([s2, s1], startSequence: 10, step: 10);
        var result = await StationBatchService.ApplySequenceOrderAsync(plan, "tester", repo.Object, changes.Object);

        Assert.Equal(2, result.AffectedCount);
        Assert.Equal(10, saved.Single(s => s.Id == 2).Sequence);
        Assert.Equal(20, saved.Single(s => s.Id == 1).Sequence);
    }

    [Fact]
    public async Task BatchManageDialog_ReordersAndSavesSequence()
    {
        var plc = SamplePlc();
        var s1 = SampleStation(1, "OP10", 10, baseWord: 100);
        var s2 = SampleStation(2, "OP20", 20, baseWord: 200);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [s1, s2]
        };

        var (provider, dialogs) = RenderDialogHost();
        await dialogs.ShowAsync<StationBatchManageDialog>("多工站批量管理与产线编排");

        provider.WaitForAssertion(() => Assert.Contains("批量操作", provider.Markup));

        var orderTab = provider.FindAll(".mud-tab").Single(t => t.TextContent.Contains("产线顺序编排"));
        orderTab.Click();

        provider.WaitForAssertion(() => Assert.Contains("按 10 递增重排", provider.Markup));

        var moveUp = provider.FindAll("button").Single(b => b.GetAttribute("aria-label") == "上移 OP20");
        moveUp.Click();

        var saveBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("保存顺序"));
        saveBtn.Click();

        provider.WaitForAssertion(() => Assert.Equal(2, Config.SavedStations.Count));
        Assert.Equal(10, Config.SavedStations.Single(s => s.Code == "OP20").Sequence);
        Assert.Equal(20, Config.SavedStations.Single(s => s.Code == "OP10").Sequence);
    }

    [Fact]
    public void Stations_page_filters_by_enabled_state_and_shows_batch_button()
    {
        var plc = SamplePlc();
        var s1 = SampleStation(1, "OP10", 10, baseWord: 100, enabled: true);
        var s2 = SampleStation(2, "OP20", 20, baseWord: 200, enabled: false);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [s1, s2]
        };
        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<AiAssistantUiState>();
        RenderPopoverHost();

        var cut = Context.Render<Stations>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("批量管理 / 编排", cut.Markup);
            Assert.Contains("OP10", cut.Markup);
            Assert.Contains("OP20", cut.Markup);
        });

        var enabledSelect = cut.FindComponents<MudSelect<string>>().Single(s => s.Instance.Label == "状态");
        cut.InvokeAsync(() => enabledSelect.Instance.SelectOption("disabled"));

        cut.WaitForAssertion(() =>
        {
            var listItems = cut.FindAll(".station-list-item-code").Select(e => e.TextContent).ToList();
            Assert.Equal(["OP20"], listItems);
        });
    }
}
