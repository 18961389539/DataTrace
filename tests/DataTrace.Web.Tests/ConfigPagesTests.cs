using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Web.Tests;

/// <summary>8.5 配置页：草稿/发布状态、保存前摘要、停采集提示、删除影响范围与连接测试。</summary>
public class ConfigPagesTests : WebTestBase
{
    private static PlcConnection Plc(int id = 1, string host = "192.168.1.10") => new()
    {
        Id = id,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = host,
        Port = 5000,
        Enabled = true
    };

    private static Station Station(int plcId = 1) => new()
    {
        Id = 10,
        PlcConnectionId = plcId,
        Code = "ST010",
        Name = "上料工站",
        Sequence = 10,
        TriggerAddress = "D1000",
        TriggerValue = 1,
        PalletCodeAddress = "D1010",
        PalletCodeLength = 16,
        PositionCount = 1,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Enabled = true
    };

    private static TagDefinition Tag(int id, string name) => new()
    {
        Id = id,
        StationId = 10,
        Name = name,
        DataType = PlcDataType.Float,
        LowerLimit = 5,
        UpperLimit = 20,
        Enabled = true
    };

    private static ConfigurationRevisionSummary PublishedRevision(int version) => new(
        1, version, DateTime.Now, "admin", "seed", "Publish", "Snapshot", null, "Passed", null, "{}");

    /// <summary>OnInitializedAsync 选中工站之前，保存、草稿和删除都会直接返回或点到过期节点。</summary>
    private static void WaitForStationEditor(IRenderedFragment cut, string code = "ST010")
    {
        cut.WaitForAssertion(() =>
        {
            Assert.Contains($"保存 {code}", cut.Markup);
            Assert.Contains("删除工站", cut.Markup);
        });
    }

    /// <summary>按可见文字点击当前渲染树里的按钮，点击前重新查找。</summary>
    private static void ClickFreshButton(IRenderedFragment cut, string text)
    {
        cut.WaitForAssertion(() =>
            Assert.Contains(cut.FindAll("button"), b => b.TextContent.Contains(text)));
        cut.FindAll("button").First(b => b.TextContent.Contains(text)).Click();
    }

    [Fact]
    public void Plc_save_shows_change_summary_with_stop_collection_reasons()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 3,
            PlcConnections = [Plc()],
            Stations = [],
            Settings = new SystemSettings { CollectEnabled = true }
        };
        Config.RevisionHistory.Add(PublishedRevision(3));
        RenderPopoverHost();
        var cut = Context.Render<PlcConfig>();

        Assert.Contains("已发布 v3", cut.Markup);
        Assert.Contains("最近修订：已发布", cut.Markup);

        var edited = Plc(host: "192.168.1.99");
        Dialogs.DialogResult = DialogResult.Ok(edited);
        ClickButton(cut, "编辑");

        var summary = Assert.Single(Dialogs.Summaries);
        Assert.Equal("保存 PLC 连接", summary.Title);
        var preview = Assert.IsType<ConfigurationPreview>(summary.Parameters.Get<ConfigurationPreview>("Preview"));
        Assert.Contains(preview.Changes, change => change.Path.Contains("host", StringComparison.OrdinalIgnoreCase));
        Assert.True(preview.Impact.RequiresCollectionStop);
        Assert.Contains(preview.Impact.CollectionStopReasons, reason => reason.Contains("停止采集"));
        Assert.Contains(nameof(IConfigRepository.SavePlcConnectionAsync), Config.Calls);
    }

    [Fact]
    public void Plc_page_status_reflects_pending_local_draft()
    {
        var drafts = new FakeConfigDraftStore();
        Context.Services.AddSingleton<IConfigDraftStore>(drafts);
        drafts.Values["plc:1"] = new ConfigLocalDraft("{}", DateTime.Now);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 2,
            PlcConnections = [Plc()],
            Stations = []
        };
        RenderPopoverHost();
        var cut = Context.Render<PlcConfig>();

        Assert.Contains("草稿：有未发布改动", cut.Markup);
        Assert.Contains("存在未发布的本机草稿", cut.Markup);
    }

    [Fact]
    public void Plc_delete_is_blocked_with_station_impact_scope()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Plc()],
            Stations = [Station()]
        };
        RenderPopoverHost();
        var cut = Context.Render<PlcConfig>();

        ClickButton(cut, "删除");

        var prompt = Assert.Single(Dialogs.Prompts);
        Assert.Equal("无法删除 PLC 连接", prompt.Title);
        Assert.Contains("影响范围：1 个工站引用", prompt.Message);
        Assert.Contains("ST010 上料工站", prompt.Message);
        Assert.DoesNotContain(nameof(IConfigRepository.DeletePlcConnectionAsync), Config.Calls);
    }

    [Fact]
    public void Station_save_shows_summary_and_cancel_aborts_publish()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 4,
            PlcConnections = [Plc()],
            Stations = [Station()],
            Settings = new SystemSettings { CollectEnabled = true }
        };
        Config.RevisionHistory.Add(PublishedRevision(4));
        Dialogs.SummaryConfirmed = false;
        RenderPopoverHost();
        var cut = Context.Render<Stations>();
        WaitForStationEditor(cut);

        Assert.Contains("已发布 v4", cut.Markup);
        TypeIntoAriaLabel(cut, "工站编码", "ST099");
        cut.WaitForAssertion(() => Assert.Contains("草稿：有未发布改动", cut.Markup));

        ClickFreshButton(cut, "保存");
        cut.WaitForAssertion(() => Assert.Single(Dialogs.Summaries));

        var summary = Assert.Single(Dialogs.Summaries);
        Assert.Equal("保存工站 ST099", summary.Title);
        var preview = Assert.IsType<ConfigurationPreview>(summary.Parameters.Get<ConfigurationPreview>("Preview"));
        Assert.Contains(preview.Changes, change => change.Path.Contains("code", StringComparison.OrdinalIgnoreCase));
        Assert.True(preview.Impact.RequiresCollectionStop);
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public void Station_draft_can_be_saved_without_publishing()
    {
        var drafts = new FakeConfigDraftStore();
        Context.Services.AddSingleton<IConfigDraftStore>(drafts);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Plc()],
            Stations = [Station()]
        };
        RenderPopoverHost();
        var cut = Context.Render<Stations>();
        WaitForStationEditor(cut);

        TypeIntoAriaLabel(cut, "工站名称", "草稿工站名");
        ClickFreshButton(cut, "存为草稿");
        cut.WaitForAssertion(() => Assert.Contains("station:10", drafts.Values.Keys));

        Assert.Contains("station:10", drafts.Values.Keys);
        Assert.Contains("草稿已保存于", cut.Markup);
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public void Station_local_draft_can_be_restored_without_publishing()
    {
        var drafts = new FakeConfigDraftStore();
        Context.Services.AddSingleton<IConfigDraftStore>(drafts);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Plc()],
            Stations = [Station()]
        };
        var draftStation = Station();
        draftStation.Name = "草稿工站名";
        var payload = JsonSerializer.Serialize(new { Station = draftStation, OccupiedAddress = "" });
        drafts.Values["station:10"] = new ConfigLocalDraft(payload, DateTime.Now.AddMinutes(-5));
        RenderPopoverHost();
        var restored = Context.Render<Stations>();

        restored.WaitForAssertion(() => Assert.Contains("发现工站 ST010 的本机草稿", restored.Markup));
        ClickButton(restored, "恢复草稿");
        restored.WaitForAssertion(() =>
            Assert.Equal("草稿工站名", restored.Find("input[aria-label='工站名称']").GetAttribute("value")));
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public void Station_delete_dialog_lists_tags_curves_alarms_recipe_overrides_and_pallets()
    {
        var station = Station();
        station.Tags = [Tag(1, "温度")];
        station.Curves = [new CurveDefinition { Id = 1, StationId = 10, Code = "C1", Name = "温度曲线" }];
        station.Alarms = [new StationAlarmDefinition { Id = 1, StationId = 10, Name = "温度过高" }];
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Plc()],
            Stations = [station],
            Recipes =
            [
                new Recipe
                {
                    Id = 7,
                    Code = "A100",
                    Name = "演示型号",
                    Limits = [new RecipeLimit { Id = 1, RecipeId = 7, TagId = 1, UpperLimit = 18 }]
                }
            ]
        };
        RenderPopoverHost();
        var cut = Context.Render<Stations>();
        WaitForStationEditor(cut);

        ClickFreshButton(cut, "删除工站");
        cut.WaitForAssertion(() => Assert.Single(Dialogs.MessageBoxes));

        var confirm = Assert.Single(Dialogs.MessageBoxes);
        Assert.Contains("影响范围：1 个点位、1 条曲线、1 个报警条目", confirm.Message);
        Assert.Contains("型号限值覆盖：1 项（涉及型号：A100）", confirm.Message);
        Assert.Contains("在制托盘：", confirm.Message);
    }

    [Fact]
    public void Recipe_save_shows_change_summary()
    {
        var station = Station();
        station.Tags = [Tag(1, "温度")];
        var recipe = new Recipe
        {
            Id = 7,
            Code = "A100",
            Name = "演示型号",
            Limits = [new RecipeLimit { Id = 1, RecipeId = 7, TagId = 1, UpperLimit = 18 }]
        };
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 5,
            PlcConnections = [Plc()],
            Stations = [station],
            Recipes = [recipe],
            ActiveRecipe = recipe
        };
        Config.WorkOrders.Add(new WorkOrder { Id = 1, Code = "WO-1", RecipeId = 7, Status = WorkOrderStatus.Pending });
        Config.RevisionHistory.Add(PublishedRevision(5));
        Dialogs.DialogResult = DialogResult.Ok(new RecipeEditDialog.RecipeEditResult
        {
            Code = "A100",
            Name = "新名称",
            Model = "M1"
        });
        RenderPopoverHost();
        var cut = Context.Render<Recipes>();

        Assert.Contains("已发布 v5", cut.Markup);
        ClickButton(cut, "编辑");

        var summary = Assert.Single(Dialogs.Summaries);
        Assert.Equal("保存型号 新名称", summary.Title);
        var preview = Assert.IsType<ConfigurationPreview>(summary.Parameters.Get<ConfigurationPreview>("Preview"));
        Assert.Contains(preview.Changes, change => change.Path.Contains("name", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(nameof(IConfigRepository.SaveRecipeAsync), Config.Calls);
    }

    [Fact]
    public void Recipe_delete_dialog_lists_impact_scope()
    {
        var station = Station();
        station.Tags = [Tag(1, "温度")];
        var recipe = new Recipe
        {
            Id = 7,
            Code = "A100",
            Name = "演示型号",
            Limits = [new RecipeLimit { Id = 1, RecipeId = 7, TagId = 1, UpperLimit = 18 }]
        };
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Plc()],
            Stations = [station],
            Recipes = [recipe],
            ActiveRecipe = recipe
        };
        Config.WorkOrders.Add(new WorkOrder { Id = 1, Code = "WO-1", RecipeId = 7, Status = WorkOrderStatus.Pending });
        var host = Context.Render<MudPopoverProvider>();
        var cut = Context.Render<Recipes>();

        cut.FindAll("button").Single(button =>
            button.GetAttribute("aria-label")?.StartsWith("更多型号操作", StringComparison.Ordinal) == true).Click();
        host.WaitForAssertion(() => Assert.Contains("删除型号", host.Markup));
        var menuItem = host.FindAll("[role='menuitem'], .mud-menu-item, .mud-list-item")
            .FirstOrDefault(item => item.TextContent.Contains("删除型号"))
            ?? host.FindAll("div, button, li")
                .Where(item => item.TextContent.Trim() == "删除型号")
                .OrderBy(item => item.ChildElementCount)
                .First();
        menuItem.Click();

        var confirm = Assert.Single(Dialogs.MessageBoxes);
        Assert.Contains("限值覆盖：1 项（涉及工站：ST010）", confirm.Message);
        Assert.Contains("关联工单：1 张（WO-1）", confirm.Message);
        Assert.Contains("在制托盘：", confirm.Message);
    }

    [Fact]
    public void WorkOrder_save_shows_field_change_summary()
    {
        Config.WorkOrders.Add(new WorkOrder
        {
            Id = 1,
            Code = "WO-1",
            Model = "M1",
            Status = WorkOrderStatus.Pending,
            PlannedQuantity = 10
        });
        Dialogs.DialogResult = DialogResult.Ok(new WorkOrderEditDialog.WorkOrderEditResult
        {
            Code = "WO-1",
            Model = "M1",
            Status = WorkOrderStatus.InProgress,
            PlannedQuantity = 20
        });
        RenderPopoverHost();
        var cut = Context.Render<WorkOrders>();

        ClickButton(cut, "编辑");

        var summary = Assert.Single(Dialogs.Summaries);
        Assert.Equal("保存工单 WO-1", summary.Title);
        var lines = Assert.IsAssignableFrom<IReadOnlyList<ConfigSaveSummaryDialog.SummaryLine>>(
            summary.Parameters.Get<IReadOnlyList<ConfigSaveSummaryDialog.SummaryLine>>("Lines"));
        Assert.Contains(lines, line => line.Label == "计划数量" && line.Before == "10" && line.After == "20");
        Assert.Contains(lines, line => line.Label == "状态");
        Assert.Contains(nameof(IConfigRepository.SaveWorkOrderAsync), Config.Calls);
    }

    [Fact]
    public async Task Plc_read_test_dialog_provides_connection_test_and_diagnostics()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var connection = Plc();
        connection.Heartbeat = new HeartbeatSettings { Enabled = true, Address = "D200", IntervalMs = 500 };
        PlcProbe.ConnectResult = new PlcConnectTestResult(DateTime.Now, 12, false, null);
        await Context.Services.GetRequiredService<IDialogService>().ShowAsync<PlcReadTestDialog>(
            "连接测试", new DialogParameters
            {
                ["Connection"] = connection,
                ["InitialTab"] = 0,
                ["Title"] = "连接测试"
            });
        provider.Render();

        ClickButton(provider, "测试连接");
        provider.WaitForAssertion(() => Assert.Contains("连接成功", provider.Markup));
        Assert.Equal(1, PlcProbe.ConnectCallCount);

        provider.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains("诊断信息")).Click();
        provider.WaitForAssertion(() => Assert.Contains("连接参数", provider.Markup));
        Assert.Contains("192.168.1.10:5000", provider.Markup);
        Assert.Contains("D200", provider.Markup);

        provider.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains("读取测试")).Click();
        provider.WaitForAssertion(() => Assert.NotNull(provider.Find("input[aria-label='读取测试地址']")));
    }

    [Fact]
    public async Task Recipe_limit_matrix_groups_by_station_and_filters_overridden_vs_edited()
    {
        var temperature = Tag(1, "ST010_TEMP");
        temperature.UpperLimit = 60;
        var pressure = Tag(2, "ST010_P1");
        pressure.Unit = "MPa";
        var flow = Tag(3, "ST020_FLOW");
        var stations = new List<Station>
        {
            new() { Id = 1, Code = "ST010", Name = "一号站", Sequence = 1, Tags = [temperature, pressure] },
            new() { Id = 2, Code = "ST020", Name = "二号站", Sequence = 2, Tags = [flow] }
        };
        var recipe = new Recipe
        {
            Id = 7,
            Code = "A100",
            Name = "演示型号",
            Limits = [new RecipeLimit { Id = 11, RecipeId = 7, TagId = 1, WarningUpperLimit = 45 }]
        };
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        await Context.Services.GetRequiredService<IDialogService>().ShowAsync<RecipeLimitDialog>(
            "型号限值", new DialogParameters { ["Recipe"] = recipe, ["Stations"] = stations });
        provider.Render();

        Assert.Contains(provider.FindAll("tr"), row => row.TextContent.Contains("ST010 一号站"));
        Assert.Contains(provider.FindAll("tr"), row => row.TextContent.Contains("ST020 二号站"));
        Assert.Contains("已覆盖 1", provider.Markup);
        Assert.Contains("已修改 0", provider.Markup);

        provider.Find("input[aria-label='只看已覆盖']").Change(true);
        provider.Render();
        Assert.Contains(provider.FindAll("tr"), row => row.TextContent.Contains("ST010_TEMP"));
        Assert.DoesNotContain(provider.FindAll("tr"), row => row.TextContent.Contains("ST010_P1"));
        Assert.DoesNotContain(provider.FindAll("tr"), row => row.TextContent.Contains("ST020_FLOW"));

        provider.Find("input[aria-label='只看已覆盖']").Change(false);
        var search = provider.Find("input[aria-label='按工站或点位搜索']");
        search.Input("ST020");
        provider.Render();
        var flowLower = provider.FindComponents<MudNumericField<double?>>()[0];
        await provider.InvokeAsync(() => flowLower.Instance.ValueChanged.InvokeAsync(9d));
        provider.Render();
        Assert.Contains("已编辑 1", provider.Markup);
        Assert.Contains("已修改 1", provider.Markup);

        provider.Find("input[aria-label='只看已修改']").Change(true);
        search.Input("");
        provider.Render();
        Assert.Contains(provider.FindAll("tr"), row => row.TextContent.Contains("ST020_FLOW"));
        Assert.DoesNotContain(provider.FindAll("tr"), row => row.TextContent.Contains("ST010_TEMP"));
    }

    [Fact]
    public async Task Recipe_limit_error_alert_lists_each_invalid_row_with_locate_button()
    {
        var flow = Tag(3, "ST020_FLOW");
        var stations = new List<Station>
        {
            new() { Id = 2, Code = "ST020", Name = "二号站", Sequence = 1, Tags = [flow] }
        };
        var recipe = new Recipe { Id = 7, Code = "A100", Name = "演示型号" };
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        await Context.Services.GetRequiredService<IDialogService>().ShowAsync<RecipeLimitDialog>(
            "型号限值", new DialogParameters { ["Recipe"] = recipe, ["Stations"] = stations });
        provider.Render();

        var fields = provider.FindComponents<MudNumericField<double?>>();
        await provider.InvokeAsync(() => fields[0].Instance.ValueChanged.InvokeAsync(20d));
        await provider.InvokeAsync(() => fields[1].Instance.ValueChanged.InvokeAsync(10d));
        ClickButton(provider, "保存");
        provider.Render();

        Assert.Contains("限值互相矛盾", provider.Markup);
        var locate = provider.FindAll("button").Single(button =>
            button.GetAttribute("aria-label")?.StartsWith("定位错误 ST020", StringComparison.Ordinal) == true);
        Assert.Contains("ST020 · ST020_FLOW", locate.TextContent);
    }

    [Fact]
    public void Station_inputs_have_explicit_accessible_names()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Plc()],
            Stations = [Station()]
        };
        RenderPopoverHost();
        var cut = Context.Render<Stations>();

        var names = cut.FindAll("input[aria-label]").Select(input => input.GetAttribute("aria-label")).ToHashSet();
        Assert.Contains("搜索工站", names);
        Assert.Contains("工站编码", names);
        Assert.Contains("工站名称", names);
        Assert.Contains("产线顺序", names);
        Assert.Contains("触发 / 回写地址", names);
        Assert.Contains("托盘码地址", names);
    }

    /// <summary>内存草稿存储替身，便于验证“存为草稿→重新打开→恢复”的完整路径。</summary>
    private sealed class FakeConfigDraftStore : IConfigDraftStore
    {
        public Dictionary<string, ConfigLocalDraft> Values { get; } = [];

        public Task<ConfigLocalDraft?> LoadAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(Values.GetValueOrDefault(key));

        public Task SaveAsync(string key, string json, CancellationToken cancellationToken = default)
        {
            Values[key] = new ConfigLocalDraft(json, DateTime.Now);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            Values.Remove(key);
            return Task.CompletedTask;
        }

        public Task<bool> HasAnyAsync(string keyPrefix, CancellationToken cancellationToken = default)
            => Task.FromResult(Values.Keys.Any(key => key.StartsWith(keyPrefix, StringComparison.Ordinal)));
    }
}
