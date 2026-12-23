using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Web.Tests;

public class ProjectSetupWizardTests : WebTestBase
{
    [Theory]
    [InlineData("tightening")]
    [InlineData("press_fit")]
    [InlineData("leak_test")]
    [InlineData("electrical_test")]
    [InlineData("vision")]
    [InlineData("vacuum_performance")]
    [InlineData("multi_station_line")]
    [InlineData("standalone_test")]
    public void Template_library_supports_all_eight_equipment_types(string templateKey)
    {
        var plc = new PlcConnection
        {
            Id = 1,
            Name = "测试 PLC",
            Brand = PlcBrand.MitsubishiMc3E,
            Host = "127.0.0.1",
            Port = 5000,
            Enabled = true
        };

        var blueprint = StationTemplateLibrary.Create(templateKey, plc, "ST10", "测试工站", 10, 1000);
        Assert.False(blueprint.HasBlockingIssue);
        Assert.NotEmpty(blueprint.Station.Tags);
        Assert.False(string.IsNullOrWhiteSpace(blueprint.Station.TriggerAddress));
        Assert.False(string.IsNullOrWhiteSpace(blueprint.Station.PalletCodeAddress));
    }

    [Fact]
    public void Multi_station_line_creates_four_non_conflicting_stations_with_roles()
    {
        var plc = new PlcConnection
        {
            Id = 1,
            Name = "装配线 PLC",
            Brand = PlcBrand.SiemensS7,
            Host = "192.168.1.20",
            Port = 102,
            Enabled = true
        };

        var blueprints = StationTemplateLibrary.CreateProjectBlueprints(
            "multi_station_line", plc, "OP", "A1 装配线", 10, 1000);

        Assert.Equal(4, blueprints.Count);
        Assert.True(blueprints[0].Station.IsFirstStation);
        Assert.False(blueprints[0].Station.IsLastStation);
        Assert.False(blueprints[^1].Station.IsFirstStation);
        Assert.True(blueprints[^1].Station.IsLastStation);

        var conflicts = StationAddressConflictScanner.ScanBatch(
            plc,
            blueprints.Select(bp => bp.Station).ToList(),
            []);
        Assert.Empty(conflicts);
    }

    [Fact]
    public void Generate_20_standard_tags_produces_20_non_conflicting_tags()
    {
        var plc = new PlcConnection
        {
            Id = 1,
            Name = "单工站 PLC",
            Brand = PlcBrand.MitsubishiMc3E,
            Host = "127.0.0.1",
            Port = 5000,
            Enabled = true
        };

        var blueprint = StationTemplateLibrary.Create("tightening", plc, "ST10", "拧紧工站", 10, 1000);
        blueprint.Station.Tags = StationTemplateLibrary.GenerateStandardTags("tightening", plc, 1000, 20).ToList();

        Assert.Equal(20, blueprint.Station.Tags.Count);
        var conflicts = StationAddressConflictScanner.Scan(plc, blueprint.Station, []);
        Assert.Empty(conflicts);
    }

    [Fact]
    public async Task ProvisionProjectAsync_creates_plc_stations_and_report()
    {
        var plc = new PlcConnection
        {
            Id = 0,
            Name = "吸尘器测试台 PLC",
            Brand = PlcBrand.Simulator,
            Host = "127.0.0.1",
            Port = 6000,
            Enabled = true
        };

        var blueprints = StationTemplateLibrary.CreateProjectBlueprints(
            "vacuum_performance", plc, "VAC", "吸尘器性能测试", 10, 1000);

        var result = await StationProvisioner.ProvisionProjectAsync(
            "吸尘器性能测试项目",
            "吸尘器性能测试设备",
            plc,
            blueprints,
            "engineer",
            "向导测试发布",
            Config,
            Context.Services.GetRequiredService<IConfigurationChanges>());

        Assert.True(result.Provision.Created);
        Assert.False(result.Provision.SubmittedForReview);
        Assert.Contains(nameof(IConfigRepository.SavePlcConnectionAsync), Config.Calls);
        Assert.True(plc.Enabled);
        Assert.Single(Config.SavedStations);
        Assert.Equal("吸尘器性能测试项目", result.Report.ProjectName);
        Assert.Contains("吸尘器性能测试项目", result.Report.ToMarkdown());
    }

    [Fact]
    public async Task Wizard_completes_9_steps_with_20_tags_and_publishes_project()
    {
        Config.Snapshot = new AppConfigurationSnapshot { Version = 1 };
        RenderPopoverHost();
        var cut = Context.Render<ProjectSetupWizard>();

        cut.WaitForAssertion(() => Assert.Contains("第一步：选择设备类型", cut.Markup));
        Assert.Contains("拧紧设备", cut.Markup);
        Assert.Contains("吸尘器性能测试设备", cut.Markup);
        Assert.Contains("多工站装配线", cut.Markup);

        // Step 1 -> Step 2 (PLC 品牌)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第二步：选择 PLC 品牌", cut.Markup));

        // Step 2 -> Step 3 (输入 IP 并测试连接)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第三步：输入 IP 地址并测试通信能力", cut.Markup));
        ClickButton(cut, "测试连接并识别能力");
        cut.WaitForAssertion(() => Assert.Contains("连接成功", cut.Markup));

        // Step 3 -> Step 4 (点表导入 / 生成 20 个标准点位)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第四步：导入 PLC 点表或配置点位", cut.Markup));
        ClickButton(cut, "生成 20 个标准点位");
        cut.WaitForAssertion(() => Assert.Contains("20 个标准点位", cut.Markup));

        // Step 4 -> Step 5 (采集方式)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第五步：设置采集方式与触发握手", cut.Markup));

        // Step 5 -> Step 6 (质量标准)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第六步：设置质量标准与报警草稿", cut.Markup));
        ClickButton(cut, "批量生成判定与报警草稿");

        // Step 6 -> Step 7 (联合试读)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第七步：联合试读与地址校验", cut.Markup));
        ClickButton(cut, "执行联合试读");
        cut.WaitForAssertion(() => Assert.Contains("静态规则与地址冲突检查通过", cut.Markup));

        // Step 7 -> Step 8 (模拟运行)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第八步：模拟运行验证采集与追溯", cut.Markup));
        ClickButton(cut, "运行模拟采集与追溯");
        cut.WaitForAssertion(() => Assert.Contains("全流程预演完成", cut.Markup));

        // Step 8 -> Step 9 (发布配置)
        ClickButton(cut, "下一步");
        cut.WaitForAssertion(() => Assert.Contains("第九步：生成配置报告并按权限发布", cut.Markup));
        Assert.Contains("配置报告预览", cut.Markup);
        cut.FindAll("button").Last(b => b.TextContent.Contains("发布配置")).Click();

        cut.WaitForAssertion(() => Assert.Single(Config.SavedStations));
        Assert.Contains(nameof(IConfigRepository.SavePlcConnectionAsync), Config.Calls);
        Assert.Equal(20, Config.SavedTags.Count);
        Assert.Contains("前往工站配置继续编辑", cut.Markup);
    }

    [Fact]
    public async Task Wizard_supports_draft_restore_after_exit()
    {
        Config.Snapshot = new AppConfigurationSnapshot { Version = 1 };
        var savedDraft = new ProjectWizardDraft
        {
            CurrentStep = 4,
            TemplateKey = "electrical_test",
            ProjectName = "恢复的电性能项目",
            CodePrefix = "EL",
            StationCount = 1,
            Stations =
            [
                new WizardStationDraft
                {
                    Code = "EL10",
                    Name = "恢复的电性能项目",
                    Sequence = 10,
                    TriggerAddress = "D1000",
                    PalletCodeAddress = "D1010",
                    OccupiedAddress = "D1030"
                }
            ]
        };

        var mockDrafts = new InMemoryDraftStore();
        await mockDrafts.SaveAsync(ProjectWizardDraftHelper.DraftKey, ProjectWizardDraftHelper.Serialize(savedDraft));
        Context.Services.AddSingleton<IConfigDraftStore>(mockDrafts);

        RenderPopoverHost();
        var cut = Context.Render<ProjectSetupWizard>();

        cut.WaitForAssertion(() => Assert.Contains("继续上次配置", cut.Markup));
        ClickButton(cut, "继续上次配置");

        cut.WaitForAssertion(() => Assert.Contains("第五步：设置采集方式与触发握手", cut.Markup));
        Assert.Contains("EL10", cut.Markup);
    }

    [Fact]
    public void PlcConfig_and_Stations_expose_wizard_entry_link()
    {
        Config.Snapshot = new AppConfigurationSnapshot { Version = 1 };
        RenderPopoverHost();

        var plcPage = Context.Render<PlcConfig>();
        plcPage.WaitForAssertion(() => Assert.Contains("/config/wizard", plcPage.Markup));

        var stationsPage = Context.Render<Stations>();
        stationsPage.WaitForAssertion(() => Assert.Contains("/config/wizard", stationsPage.Markup));
    }

    private sealed class InMemoryDraftStore : IConfigDraftStore
    {
        private readonly Dictionary<string, ConfigLocalDraft> _store = new(StringComparer.Ordinal);

        public Task<ConfigLocalDraft?> LoadAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(_store.TryGetValue(key, out var draft) ? draft : null);

        public Task SaveAsync(string key, string json, CancellationToken cancellationToken = default)
        {
            _store[key] = new ConfigLocalDraft(json, DateTime.Now);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }

        public Task<bool> HasAnyAsync(string keyPrefix, CancellationToken cancellationToken = default)
            => Task.FromResult(_store.Keys.Any(k => k.StartsWith(keyPrefix, StringComparison.Ordinal)));
    }
}
