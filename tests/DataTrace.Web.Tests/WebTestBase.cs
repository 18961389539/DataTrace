using System.Security.Claims;
using DataTrace.Application.Acquisition;
using DataTrace.Application.Alarms;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Storage;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Operations;
using DataTrace.Plc.Simulator;
using DataTrace.Web.Options;
using DataTrace.Web.Services;
using DataTrace.Contracts;
using DataTrace.Export;
using DataTrace.FileDialogs;
using DataTrace.Globalization;
using DataTrace.Presentation;
using DataTrace.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using MudBlazor.Services;
using AngleSharp.Dom;

namespace DataTrace.Web.Tests;

/// <summary>给 bUnit 装配本应用页面所需的服务替身。</summary>
public abstract class WebTestBase : IAsyncLifetime
{
    protected TestContext Context { get; }

    protected FakeConfigRepository Config { get; }

    protected LineAlarmBoard AlarmBoard { get; private set; } = null!;

    protected FakeLineSimulator Simulator { get; }

    protected ToastSpy Toast { get; }

    protected DialogSpy Dialogs { get; }

    protected FakeJsonFileDialog FileDialog { get; }

    /// <summary>曲线文件读取替身：基线页预览原始波形时从这里取数据。</summary>
    protected Mock<ICurveFileStore> CurveFiles { get; } = new();

    /// <summary>工站试读替身。页面新增依赖后，任何渲染工站配置页的测试都要有它。</summary>
    protected FakeStationTrialReader Trial { get; } = new();

    /// <summary>采集策略手动入口替身：默认返回成功，不访问 PLC。</summary>
    protected FakeAcquisitionStrategyOperations StrategyOperations { get; } = new();

    /// <summary>采集记录存档替身：保存对话框读取与手动触发写入的记录。</summary>
    protected FakeAcquisitionCaptureStore CaptureStore { get; } = new();

    /// <summary>PLC 连接读取测试替身。对话框渲染时从这里取结果。</summary>
    protected FakePlcConnectionProbe PlcProbe { get; } = new();

    /// <summary>工程师 PLC 地址保留区替身：用例可预先登记，验证推荐地址与空闲查找会避开。</summary>
    protected MemoryPlcAddressReserveStore AddressReserves { get; } = new();

    /// <summary>自定义工站模板替身：保存在内存，供模板保存与实例化测试使用。</summary>
    protected MemoryCustomStationTemplateStore CustomTemplates { get; } = new();

    /// <summary>试读并发闸门：用例可预先占用它以模拟"已有试读在途"。</summary>
    protected TrialRequestGate TrialRequests { get; } = new();

    /// <summary>非生产工作闸门：默认放行；用例可设置节流原因模拟"正式采集优先"。</summary>
    protected FakeNonProductionWorkGate NonProductionGate { get; } = new();

    /// <summary>popover 宿主只渲染一次：重复渲染会让同一批浮层挂到两个 provider 上。</summary>
    private bool _popoverHostRendered;

    /// <summary>审计写库替身：页面上的关键动作都会经过它。</summary>
    protected Mock<IAuditLogger> Audit { get; } = new();

    /// <summary>MCP 令牌替身：用户页统计 Token 数量时读取它。</summary>
    protected Mock<IMcpTokenStore> McpTokens { get; } = new();

    protected Mock<IDatabaseBackupService> Backup { get; } = new();

    /// <summary>品牌与部署身份。页面拿它显示厂名/版本/环境，测试里给一份空配置即可。</summary>
    protected CustomerBrandingStore Branding { get; }

    /// <summary>页面与断言共用同一个模拟 PLC 目录，便于回读寄存器。</summary>
    protected SimulatorCatalog Simulators { get; } = new();

    protected RuntimeStatusHub RuntimeStatus { get; }

    protected WebTestBase()
    {
        Context = new TestContext();
        Config = new FakeConfigRepository();
        Simulator = new FakeLineSimulator();
        Toast = new ToastSpy();
        Dialogs = new DialogSpy();
        FileDialog = new FakeJsonFileDialog();
        Branding = new CustomerBrandingStore(
            // 全限定：本文件同时引了 DataTrace.Web.Options 命名空间，裸写 Options 会解析成命名空间。
            Microsoft.Extensions.Options.Options.Create(new CustomerOptions()),
            new StubWebHostEnvironment(),
            NullLogger<CustomerBrandingStore>.Instance);

        Backup.Setup(b => b.GetStatus()).Returns(new BackupStatusSnapshot());
        Backup
            .Setup(b => b.RunBackupAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackupRunResult { Success = true });

        Context.JSInterop.Mode = JSRuntimeMode.Loose;
        Context.Services.AddMudServices();
        Context.Services.AddSingleton<IConfigRepository>(Config);
        RuntimeStatus = new RuntimeStatusHub();
        RuntimeStatus.SetCollectionReadiness(ready: true);
        Context.Services.AddSingleton<IRuntimeStatusHub>(RuntimeStatus);
        AlarmBoard = new LineAlarmBoard();
        Context.Services.AddSingleton<ILineAlarmBoard>(AlarmBoard);
        Context.Services.AddSingleton<QueueCapacityRegistry>();
        Context.Services.AddSingleton<IConfigurationAuthorizer, AllowConfigurationAuthorizer>();
        Context.Services.AddSingleton<IConfigurationChanges>(sp =>
            new ConfigurationChangeService(sp.GetRequiredService<IConfigRepository>(), sp.GetRequiredService<IAuditLogger>()));
        Context.Services.AddSingleton<ISettingsSave>(sp =>
            new SettingsSaveService(sp.GetRequiredService<IConfigRepository>(), sp.GetRequiredService<IConfigurationChanges>()));
        Context.Services.AddSingleton<ILineSimulator>(Simulator);
        Context.Services.AddSingleton(Simulators);
        Context.Services.AddSingleton<IMesSimulationController, MesSimulationController>();
        Context.Services.AddSingleton(Mock.Of<IHistoricalSimulationService>());
        Context.Services.AddSingleton<ISnackbar>(Toast.Mock.Object);
        Context.Services.AddSingleton<IDialogService>(Dialogs.Mock.Object);
        Context.Services.AddSingleton<IJsonFileDialog>(FileDialog);
        Context.Services.AddSingleton(new JsonUploadService(Path.Combine(Path.GetTempPath(), "dt-web-tests-uploads")));
        CurveFiles.Setup(store => store.ReadAsync(It.IsAny<string>(), It.IsAny<uint?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CurvePayload { PointCount = 0, Series = [] });
        Context.Services.AddSingleton(CurveFiles.Object);
        Context.Services.AddSingleton<IConfigDraftStore, BrowserConfigDraftStore>();
        Context.Services.AddSingleton<ITagMappingTemplateStore, BrowserTagMappingTemplateStore>();
        Context.Services.AddSingleton<ITagEditorModeStore, BrowserTagEditorModeStore>();
        Context.Services.AddSingleton<IPlcAddressReserveStore>(AddressReserves);
        Context.Services.AddSingleton<ICustomStationTemplateStore>(CustomTemplates);
        Context.Services.AddSingleton<IStationTrialReader>(Trial);
        Context.Services.AddSingleton<IAcquisitionStrategyOperations>(StrategyOperations);
        Context.Services.AddSingleton<IAcquisitionCaptureStore>(CaptureStore);
        Context.Services.AddSingleton<IPlcConnectionProbe>(PlcProbe);
        // 单点试读用真身包住探针替身：解码/判定/闸门都走真实实现，只有底层读寄存器被替身接管。
        Context.Services.AddSingleton<INonProductionWorkGate>(NonProductionGate);
        Context.Services.AddSingleton<ITagTrialReader>(_ => new TagTrialReader(
            PlcProbe,
            NullLogger<TagTrialReader>.Instance,
            NonProductionGate,
            TrialRequests));
        Context.Services.AddSingleton(Branding);
        Context.Services.AddSingleton(Audit.Object);
        // 审计默认返回已完成任务：页面与弹窗都会 await 它，替身返回 null 会炸在组件里。
        Audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);
        McpTokens.Setup(store => store.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Context.Services.AddSingleton(McpTokens.Object);
        Context.Services.AddSingleton(Backup.Object);
        // 页面里有 @inject AuthenticationStateProvider 与 <AuthorizeView>；后者只认级联的
        // Task<AuthenticationState>，所以用 bUnit 的测试授权（它把服务与级联值一起备齐）。
        // 默认管理员；要按角色分档的用例自己再注册一个 AuthenticationStateProvider，后注册的生效。
        Context.AddAuthorization().SetAuthorized("admin").SetRoles(AppRoles.Administrator);
        // <AuthorizeView> 还要策略提供者与授权服务，否则它自己就构造不出来。
        Context.Services.AddAuthorizationCore();
        // DtToast 只做"按严重度分档 + 同文案去重"，这里用真身，顺带把它对 ISnackbar 的用法一起测了。
        Context.Services.AddSingleton<DtToast>();
        Context.Services.AddSingleton<IQueryPresetStore, MemoryQueryPresetStore>();
        Context.Services.AddSingleton<IDashboardLayoutStore>(DashboardLayouts);
        Context.Services.AddSingleton(new DataTrace.Application.AiAssistant.AiAssistantOptions());
        Context.Services.AddSingleton<AiAssistantUiState>();
        Context.Services.AddSingleton(Mock.Of<DataTrace.Application.AiAssistant.IAiChatClient>());
        var aiTestRoot = Path.Combine(Path.GetTempPath(), "dt-web-tests-ai");
        Context.Services.AddSingleton(new AiOptionsStore(aiTestRoot, new ProductionSecretStore(aiTestRoot)));
        var networkClockMock = new Mock<DataTrace.Application.Diagnostics.INetworkAndClockDiagnosticsStore>();
        networkClockMock.Setup(n => n.GetSnapshot()).Returns(DataTrace.Application.Diagnostics.NetworkAndClockSnapshot.Empty);
        Context.Services.AddSingleton(networkClockMock.Object);
        Context.Services.AddSingleton(Mock.Of<IConfigurationPostPublishVerifier>());
        var assetServiceMock = new Mock<DataTrace.Application.Assets.IAssetManagementService>();
        assetServiceMock.Setup(a => a.ListDueRemindersAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Context.Services.AddSingleton(assetServiceMock.Object);
        Context.Services.AddSingleton<RoleWorkspaceService>();
        Context.Services.AddScoped<WorkbenchTodoService>();
        Context.Services.AddSingleton(sp => new AiShiftBriefingHostedService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AiShiftBriefingHostedService>.Instance));
        Context.Services.AddSingleton(sp => new AiAlarmPreDiagnosisHostedService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AiAlarmPreDiagnosisHostedService>.Instance));
    }

    protected InMemoryDashboardLayoutStore DashboardLayouts { get; } = new();

    protected sealed class InMemoryDashboardLayoutStore : IDashboardLayoutStore
    {
        private readonly Dictionary<string, DashboardLayoutConfig> _store = new(StringComparer.OrdinalIgnoreCase);

        public DashboardLayoutConfig Load(string userName)
            => _store.TryGetValue(userName, out var config)
                ? config.Normalize()
                : new DashboardLayoutConfig();

        public DashboardLayoutConfig Save(string userName, DashboardLayoutConfig config)
        {
            var normalized = (config ?? new DashboardLayoutConfig()).Normalize();
            _store[userName] = normalized;
            return normalized;
        }

        public void Reset(string userName) => _store.Remove(userName);
    }

    /// <summary>只有环境名与内容根会被品牌存储读到，其余成员用不到。</summary>
    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";

        public string ApplicationName { get; set; } = "DataTrace.Web.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public string WebRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>只读 Name 与角色声明的身份，够页面判断角色用。</summary>
    private sealed class StubAuthenticationStateProvider(string role) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var identity = new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "admin"),
                    new Claim(ClaimTypes.Role, role)
                ],
                authenticationType: "test");

            return Task.FromResult(new AuthenticationState(new ClaimsPrincipal(identity)));
        }
    }

    /// <summary>按角色重设身份，覆盖基类默认的管理员。
    /// 页面读的是注入的 AuthenticationStateProvider，后注册的同类型服务生效。</summary>
    protected void UseRole(string role)
        => Context.Services.AddSingleton<AuthenticationStateProvider>(new StubAuthenticationStateProvider(role));

    /// <summary>
    /// 渲染 popover 宿主。
    /// </summary>
    /// <remarks>
    /// MudTooltip / MudSelect / MudDatePicker 这些组件要把浮层挂进 MudPopoverProvider，
    /// 真实应用由 MainLayout 提供；bUnit 里没有布局，渲染带这些组件的页面之前必须自己补一个，
    /// 否则组件初始化就抛 "Missing &lt;MudPopoverProvider /&gt;"。
    /// 幂等，可以放心放在各测试类的渲染辅助方法里。
    /// </remarks>
    protected void RenderPopoverHost()
    {
        if (_popoverHostRendered)
        {
            return;
        }

        Context.Render<MudPopoverProvider>();
        _popoverHostRendered = true;
    }

    /// <summary>工站编辑区字段会在首屏后再校验一次，等页签和删除按钮都出来再点。</summary>
    protected static void WaitForStationEditor(IRenderedFragment cut)
        => cut.WaitForAssertion(() =>
        {
            Assert.Contains("删除工站", cut.Markup);
            Assert.NotEmpty(cut.FindAll(".mud-tab"));
        });

    /// <summary>等工站页稳定后重新查找页签再点，避免点到重绘前的过期节点。</summary>
    protected static void ClickStationTab(IRenderedFragment cut, string text)
    {
        WaitForStationEditor(cut);
        cut.InvokeAsync(() => cut.FindAll(".mud-tab").First(tab => tab.TextContent.Contains(text)).Click())
            .GetAwaiter().GetResult();
    }

    /// <summary>等工站页稳定后重新查找按钮再点，避免点到重绘前的过期节点。</summary>
    protected static void ClickStationButton(IRenderedFragment cut, string text)
    {
        WaitForStationEditor(cut);
        cut.InvokeAsync(() =>
        {
            var button = FindButtonByVisibleText(cut, text);
            button.Click();
        }).GetAwaiter().GetResult();
    }

    /// <summary>按可见文字点击按钮，避开 Material 类名随版本漂移的问题。</summary>
    protected void ClickButton(IRenderedFragment cut, string text)
    {
        var button = FindButtonByVisibleText(cut, text);
        // 不用 ClickAsync：打开模态对话框的处理器会一直等到对话框关闭。
        button.Click();
    }

    /// <summary>按可见文字点击按钮并等待异步事件处理完成。</summary>
    protected Task ClickButtonAsync(IRenderedFragment cut, string text)
        => FindButtonByVisibleText(cut, text).ClickAsync();

    /// <summary>
    /// 优先精确匹配可见文字。页面上同时存在「保存」和「保存 AI 配置」、
    /// 「编辑」和「批量编辑」、「暂停」和「已暂停」时，Contains 会点到错误按钮。
    /// </summary>
    protected static AngleSharp.Dom.IElement FindButtonByVisibleText(IRenderedFragment cut, string text)
    {
        var buttons = cut.FindAll("button");
        var exact = buttons.Where(b => string.Equals(b.TextContent.Trim(), text, StringComparison.Ordinal)).ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        if (exact.Count > 1)
        {
            Assert.Fail($"找到多个可见文字为「{text}」的按钮。");
        }

        var partial = buttons.Where(b => b.TextContent.Contains(text)).ToList();
        var button = partial.SingleOrDefault();
        Assert.NotNull(button);
        return button!;
    }

    /// <summary>向带 Label 的输入框打字。Immediate 的 MudInput 绑 oninput、其余绑 onchange，两种都照顾到。</summary>
    protected void TypeInto(IRenderedFragment cut, string label, string value)
    {
        var input = InputForLabel(cut, label);
        try
        {
            input.InputAsync(value).GetAwaiter().GetResult();
        }
        catch (MissingEventHandlerException)
        {
            input.ChangeAsync(value).GetAwaiter().GetResult();
        }
    }

    /// <summary>按 Label 文本定位输入框（MudInput 会把 label 的 for 指到 input 的 id）。</summary>
    protected IElement InputForLabel(IRenderedFragment cut, string label)
    {
        var found = cut.FindAll("label").SingleOrDefault(l => l.TextContent.Contains(label));
        Assert.NotNull(found);
        var id = found.GetAttribute("for");
        Assert.False(string.IsNullOrEmpty(id));
        return cut.Find($"#{id}");
    }

    /// <summary>
    /// 按 aria-label 定位输入框。设置页的说明文字是普通 div（不是 label[for]），
    /// 那些字段只有 aria-label 这一个可访问名，也只能按它找。
    /// </summary>
    protected IElement InputForAriaLabel(IRenderedFragment cut, string label)
    {
        var found = cut.FindAll($"input[aria-label=\"{label}\"]").FirstOrDefault();
        Assert.NotNull(found);
        return found;
    }

    /// <summary>向带 aria-label 的输入框打字；Immediate 的 MudInput 绑 oninput、其余绑 onchange。</summary>
    protected void TypeIntoAriaLabel(IRenderedFragment cut, string label, string value)
    {
        var input = InputForAriaLabel(cut, label);
        try
        {
            input.InputAsync(value).GetAwaiter().GetResult();
        }
        catch (MissingEventHandlerException)
        {
            input.ChangeAsync(value).GetAwaiter().GetResult();
        }
    }

    /// <summary>把第 n 个开关拨到目标值（MudSwitch 的 input 只监听 onchange，没有 onclick）。</summary>
    protected void ToggleSwitch(IRenderedFragment cut, bool value, int index = 0)
    {
        var switches = cut.FindAll("input[type=checkbox]");
        Assert.True(index < switches.Count, $"页面上只有 {switches.Count} 个开关，取不到第 {index} 个");
        switches[index].ChangeAsync(value).GetAwaiter().GetResult();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public virtual async Task DisposeAsync() => await Context.DisposeAsync();

    /// <summary>测试用内存查询方案存储。</summary>
    internal sealed class MemoryQueryPresetStore : IQueryPresetStore
    {
        private readonly Dictionary<string, IReadOnlyList<QueryPreset>> _store = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<QueryPreset>> ListAsync(string account, CancellationToken cancellationToken = default)
            => Task.FromResult(_store.TryGetValue(account, out var list) ? list : Array.Empty<QueryPreset>());

        public Task SaveAllAsync(string account, IReadOnlyList<QueryPreset> presets, CancellationToken cancellationToken = default)
        {
            _store[account] = presets.ToList();
            return Task.CompletedTask;
        }
    }

}
