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

public class StationRecipeLimitTests : WebTestBase
{
    private (IRenderedComponent<MudDialogProvider> Provider, IDialogService Dialogs) RenderDialogHost()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        return (provider, Context.Services.GetRequiredService<IDialogService>());
    }

    private static Station SampleStation()
    {
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "OP10",
            Name = "压装工站",
            Sequence = 10,
            TriggerAddress = "D100",
            PalletCodeAddress = "D110",
            Enabled = true
        };
        station.Tags.Add(new TagDefinition
        {
            Id = 101,
            StationId = 10,
            Name = "压力",
            Address = "D120",
            DataType = PlcDataType.Float,
            Unit = "kN",
            LowerLimit = 10,
            UpperLimit = 50,
            Enabled = true
        });
        station.Tags.Add(new TagDefinition
        {
            Id = 102,
            StationId = 10,
            Name = "合格信号",
            Address = "M10",
            DataType = PlcDataType.Bool,
            Enabled = true
        });
        return station;
    }

    [Fact]
    public void BuildStationMatrix_ExcludesNonNumericTags_AndShowsOverrideSummary()
    {
        var station = SampleStation();
        var r1 = new Recipe
        {
            Id = 1,
            Code = "R-A",
            Name = "型号A",
            Enabled = true,
            Limits =
            [
                new RecipeLimit { RecipeId = 1, TagId = 101, LowerLimit = 15, UpperLimit = 45 }
            ]
        };
        var r2 = new Recipe { Id = 2, Code = "R-B", Name = "型号B", Enabled = true };

        var matrix = StationRecipeLimitService.BuildStationMatrix(station, [r1, r2]);

        var row = Assert.Single(matrix);
        Assert.Equal("压力", row.Tag.Name);
        Assert.True(row.Cells.Single(c => c.RecipeCode == "R-A").IsOverridden);
        Assert.Contains("15 ~ 45", row.Cells.Single(c => c.RecipeCode == "R-A").SummaryText);
        Assert.False(row.Cells.Single(c => c.RecipeCode == "R-B").IsOverridden);
        Assert.Equal("继承默认", row.Cells.Single(c => c.RecipeCode == "R-B").SummaryText);
    }

    [Fact]
    public async Task SaveStationRecipeLimitsAsync_PreservesOtherStationsLimits_AndRejectsInvalidRange()
    {
        var station = SampleStation();
        var recipe = new Recipe
        {
            Id = 1,
            Code = "R-A",
            Name = "型号A",
            Enabled = true,
            Limits =
            [
                new RecipeLimit { RecipeId = 1, TagId = 999, LowerLimit = 1, UpperLimit = 5 }, // 其他工站的点位
                new RecipeLimit { RecipeId = 1, TagId = 101, LowerLimit = 15, UpperLimit = 45 }
            ]
        };

        var repo = new Mock<IConfigRepository>();
        repo.Setup(r => r.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppConfigurationSnapshot { Stations = [station], Recipes = [recipe] });
        repo.Setup(r => r.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        IReadOnlyList<RecipeLimit>? savedLimits = null;
        var changes = new Mock<IConfigurationChanges>();
        changes.Setup(c => c.SaveRecipeLimitsAsync(1, It.IsAny<IReadOnlyList<RecipeLimit>>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<int, IReadOnlyList<RecipeLimit>, ConfigAudit, CancellationToken>((_, limits, _, _) => savedLimits = limits)
            .Returns(Task.CompletedTask);

        var rows = StationRecipeLimitService.BuildEditableRows(station, recipe);
        rows[0].UpperLimit = 5; // 下限 15 > 上限 5，应该报错
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StationRecipeLimitService.SaveStationRecipeLimitsAsync(station, recipe, rows, "tester", repo.Object, changes.Object));

        rows[0].UpperLimit = 48;
        var result = await StationRecipeLimitService.SaveStationRecipeLimitsAsync(
            station, recipe, rows, "tester", repo.Object, changes.Object);

        Assert.Equal(1, result.OverriddenCount);
        Assert.NotNull(savedLimits);
        Assert.Equal(2, savedLimits!.Count);
        Assert.Contains(savedLimits, l => l.TagId == 999 && l.UpperLimit == 5);
        Assert.Contains(savedLimits, l => l.TagId == 101 && l.UpperLimit == 48);
    }

    [Fact]
    public async Task Dialog_RendersMatrixAndSavesOverride()
    {
        var station = SampleStation();
        var recipe = new Recipe
        {
            Id = 1,
            Code = "R-A",
            Name = "型号A",
            Enabled = true,
            Limits = [new RecipeLimit { RecipeId = 1, TagId = 101, LowerLimit = 12, UpperLimit = 40 }]
        };
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations = [station],
            Recipes = [recipe],
            ActiveRecipe = recipe
        };

        var (provider, dialogs) = RenderDialogHost();
        await dialogs.ShowAsync<StationRecipeLimitsDialog>("型号限值覆盖", new DialogParameters
        {
            ["Station"] = station
        });

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("R-A", provider.Markup);
            Assert.Contains("12 ~ 40", provider.Markup);
        });

        var editTab = provider.FindAll(".mud-tab").Single(t => t.TextContent.Contains("按型号编辑覆写"));
        editTab.Click();

        provider.WaitForAssertion(() => Assert.Contains("保存本型号覆写", provider.Markup));

        var saveBtn = provider.FindAll("button").Single(b => b.TextContent.Contains("保存本型号覆写"));
        saveBtn.Click();

        provider.WaitForAssertion(() => Assert.Contains(nameof(IConfigRepository.SaveRecipeLimitsAsync), Config.Calls));
    }

    [Fact]
    public async Task Edit_matrix_inputs_include_station_tag_and_field_in_accessible_name()
    {
        var station = SampleStation();
        var recipe = new Recipe
        {
            Id = 1,
            Code = "R-A",
            Name = "型号A",
            Enabled = true
        };
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations = [station],
            Recipes = [recipe],
            ActiveRecipe = recipe
        };

        var (provider, dialogs) = RenderDialogHost();
        await dialogs.ShowAsync<StationRecipeLimitsDialog>("型号限值覆盖", new DialogParameters
        {
            ["Station"] = station
        });

        provider.WaitForAssertion(() => Assert.Contains("按型号编辑覆写", provider.Markup));
        provider.FindAll(".mud-tab").Single(t => t.TextContent.Contains("按型号编辑覆写")).Click();
        provider.WaitForAssertion(() => Assert.Contains("保存本型号覆写", provider.Markup));

        var names = provider.FindAll("input[aria-label]")
            .Select(input => input.GetAttribute("aria-label"))
            .Where(name => name is not null)
            .ToArray();
        Assert.Contains("OP10 压力 规格上限", names);
        Assert.Contains("OP10 压力 规格下限", names);
        Assert.Contains("OP10 压力 预警下限", names);
        Assert.Contains("OP10 压力 预警上限", names);
        Assert.Contains("OP10 压力 目标值", names);
    }

    [Fact]
    public void Stations_page_shows_recipe_limit_button_in_tags_tab()
    {
        var plc = new PlcConnection { Id = 1, Name = "PLC", Brand = PlcBrand.MitsubishiMc3E, Enabled = true };
        var station = SampleStation();
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [plc],
            Stations = [station]
        };
        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<AiAssistantUiState>();
        RenderPopoverHost();

        var cut = Context.Render<Stations>();
        var tagsTab = cut.FindAll(".mud-tab").Single(t => t.TextContent.Contains("点位"));
        tagsTab.Click();

        cut.WaitForAssertion(() => Assert.Contains("型号限值覆盖", cut.Markup));
    }
}
