using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>
/// 配置页的地址校验：位地址解析得出来但采集读不到，必须在保存前拦住。
/// </summary>
/// <remarks>
/// 采集侧此前对位地址是静默跳过：点位恒读 0、Bool 恒 false、工站永不触发。
/// 现场只会怀疑"设备/程序不对"，所以配置页要把话说在前面。
/// </remarks>
public class AddressValidationPageTests : WebTestBase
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

    private static PlcConnection Siemens() => new()
    {
        Id = 2,
        Name = "西门子主 PLC",
        Brand = PlcBrand.SiemensS7,
        Host = "192.168.1.20",
        Port = 102,
        Enabled = true
    };

    private static Station Station(int plcId, int id = 10, string code = "ST010", string name = "上料工站", int sequence = 10) => new()
    {
        Id = id,
        PlcConnectionId = plcId,
        Code = code,
        Name = name,
        Sequence = sequence,
        TriggerAddress = "D1000",
        TriggerValue = 1,
        PalletCodeAddress = "D1010",
        PalletCodeLength = 16,
        PositionCount = 1,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Enabled = true
    };

    private IRenderedComponent<Stations> RenderStations()
    {
        Context.Render<MudBlazor.MudPopoverProvider>();
        return Context.Render<Stations>();
    }

    private static Task ClickTabAsync(IRenderedFragment cut, string text)
        => cut.InvokeAsync(() => cut.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains(text)).Click());

    private void SeedStationPage(PlcConnection? plc = null, params Station[] extraStations)
    {
        var connection = plc ?? Mitsubishi();
        var station = Station(connection.Id);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [connection],
            Stations = [station, .. extraStations]
        };
    }

    [Fact]
    public async Task Bit_trigger_address_shows_error_and_blocks_saving()
    {
        SeedStationPage();
        var cut = RenderStations();

        TypeInto(cut, "触发 / 回写地址", "M100");

        // 报错要说明"为什么不行"和"改成什么"，而不是只说一句非法。
        Assert.Contains("位地址暂不支持", cut.Markup);
        Assert.Contains("非 0 即 true", cut.Markup);

        // 保存按钮仍然可点，但点下去不能落库。
        await ClickButtonAsync(cut, "保存");
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public async Task Correct_trigger_address_saves()
    {
        SeedStationPage();
        var cut = RenderStations();

        TypeInto(cut, "触发 / 回写地址", "D1200");
        await ClickButtonAsync(cut, "保存");

        Assert.Contains(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
        Assert.DoesNotContain("位地址暂不支持", cut.Markup);
    }

    [Fact]
    public async Task Failed_save_opens_the_error_tab_and_focuses_the_first_invalid_field()
    {
        SeedStationPage();
        Context.JSInterop.Setup<bool>("dtFocusValidation", _ => true).SetResult(true);
        var cut = RenderStations();
        TypeInto(cut, "触发 / 回写地址", "M100");
        await ClickTabAsync(cut, "曲线");
        await ClickButtonAsync(cut, "保存");
        Assert.Contains("工站未保存：1 项需要修正", cut.Markup);
        Assert.Equal(0, cut.FindComponent<MudTabs>().Instance.ActivePanelIndex);
        Assert.Equal("trigger", Context.JSInterop.Invocations["dtFocusValidation"].Last().Arguments[0]);
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public async Task Error_summary_links_focus_the_selected_field_and_disappear_after_correction()
    {
        SeedStationPage();
        Context.JSInterop.Setup<bool>("dtFocusValidation", _ => true).SetResult(true);
        var cut = RenderStations();
        TypeInto(cut, "触发 / 回写地址", "M100");
        TypeInto(cut, "托盘码地址", "M200");
        await ClickButtonAsync(cut, "保存");
        cut.WaitForAssertion(() => Assert.Contains("工站未保存：2 项需要修正", cut.Markup));
        await cut.FindAll("button").Single(button => button.TextContent.Contains("托盘码地址：")).ClickAsync();
        cut.WaitForAssertion(() => Assert.Equal("pallet", Context.JSInterop.Invocations["dtFocusValidation"].Last().Arguments[0]));
        TypeInto(cut, "触发 / 回写地址", "D1000");
        TypeInto(cut, "托盘码地址", "D1010");
        cut.WaitForAssertion(() => Assert.DoesNotContain("工站未保存：", cut.Markup));
    }

    [Fact]
    public async Task Bit_pallet_code_address_is_rejected()
    {
        SeedStationPage();
        var cut = RenderStations();

        TypeInto(cut, "托盘码地址", "M200");

        Assert.Contains("位地址暂不支持", cut.Markup);
        await ClickButtonAsync(cut, "保存");
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public async Task Address_is_validated_against_the_brand_of_the_selected_plc()
    {
        var siemens = new PlcConnection
        {
            Id = 2,
            Name = "西门子主 PLC",
            Brand = PlcBrand.SiemensS7,
            Host = "192.168.1.20",
            Port = 102,
            Enabled = true
        };
        // 这条工站是按三菱写的（触发与托盘码都是 D 区），挂到西门子上就是两条非法配置。
        SeedStationPage(siemens);
        var cut = RenderStations();

        // 老配置不该"看着没事"：进页面按所属 PLC 的品牌重算一遍，并给出该品牌的写法。
        Assert.Contains("地址写法不对", cut.Markup);
        Assert.Contains("西门子请写 DB1.DBW100", cut.Markup);

        // 改好触发地址但托盘码还非法时仍不能保存。
        TypeInto(cut, "触发 / 回写地址", "DB1.DBW0");
        await ClickButtonAsync(cut, "保存");
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);

        // 两个地址都改成西门子写法即可保存。
        TypeInto(cut, "托盘码地址", "DB1.DBW20");
        await ClickButtonAsync(cut, "保存");
        Assert.Contains(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public void Handshake_tab_groups_its_fields_into_labeled_sections()
    {
        SeedStationPage();
        var cut = RenderStations();

        // 握手页签默认就是当前页签，不需要切。
        // 三段分组：平铺九宫格看不出"哪几个字段是一件事"。
        Assert.Contains("握手（触发与回写）", cut.Markup);
        Assert.Contains("托盘码与产品位", cut.Markup);
        Assert.Contains("线体角色", cut.Markup);

        // 关键边界要写在页面上：托盘码与有料信号始终走 PLC，与点位来源无关。
        Assert.Contains("这两项始终从 PLC 读", cut.Markup);
        // 点位取值来源属于点位，不该再出现在这一页。
        Assert.DoesNotContain("点位取值来源", cut.Markup);
    }

    [Fact]
    public async Task Point_tab_says_what_a_file_source_point_does_not_affect()
    {
        // 有文件源点位时，这一页的说明必须点明"曲线仍按 PLC 地址读"，
        // 否则用户会以为整站都不读 PLC 了（托盘码与有料地址其实也还走 PLC）。
        var station = Station(Mitsubishi().Id);
        station.DataFilePath = "D:/data/result.json";
        var tag = new TagDefinition
        {
            Id = 31,
            StationId = station.Id,
            Name = "压力",
            Address = "force",
            DataType = PlcDataType.Float,
            Source = TagDataSource.JsonFile,
            IsRequired = true,
            Enabled = true,
            PositionIndex = 1
        };
        station.Tags = [tag];
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Mitsubishi()],
            Stations = [station]
        };
        var cut = RenderStations();
        await ClickTabAsync(cut, "点位");
        cut.WaitForAssertion(() => Assert.Contains("曲线仍按 PLC 地址读取", cut.Markup));

        Assert.Contains("1 个取自 JSON 文件", cut.Markup);
        // 来源是按点位标的：同一张表里能看出哪些走文件、哪些走 PLC。
        Assert.Contains("JSON 文件", cut.Markup);
        Assert.Contains("force", cut.Markup);
    }

    [Fact]
    public async Task Trigger_value_cannot_be_a_write_back_code()
    {
        SeedStationPage();
        var cut = RenderStations();

        // 触发与回写共用一个寄存器：取 2 会让触发位永远清不掉、工站被反复触发。
        TypeInto(cut, "触发值", "2");

        Assert.Contains("响应码", cut.Markup);
        await ClickButtonAsync(cut, "保存");
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public async Task Duplicate_sequence_is_rejected_and_line_without_last_station_is_flagged()
    {
        SeedStationPage(extraStations: Station(1, id: 11, code: "ST020", name: "压装工站", sequence: 20));

        var cut = RenderStations();

        // 没配末站：保存前后都要能看到后果说明（只提示、不拦保存）。
        Assert.Contains("没有任何启用的末站", cut.Markup);

        TypeInto(cut, "产线顺序", "20");

        Assert.Contains("已被工站 ST020 占用", cut.Markup);
        await ClickButtonAsync(cut, "保存");
        Assert.DoesNotContain(nameof(IConfigRepository.SaveStationAsync), Config.Calls);
    }

    [Fact]
    public async Task Station_form_exposes_occupancy_and_tag_visibility()
    {
        SeedStationPage();
        var cut = RenderStations();

        // 有料地址：界面可配（留空即恒为有料），保存时随工站一起下发。
        TypeInto(cut, "有料地址", "D1099");
        await ClickButtonAsync(cut, "保存");

        var station = Assert.Single(Config.SavedStations);
        Assert.Equal("D1099", station.Positions.Single().OccupiedAddress);

        // 这条种子工站没有点位：列表要给"还没有点位"的出口，而不是留一片空白。
        await ClickTabAsync(cut, "点位");
        cut.WaitForAssertion(() => Assert.Contains("还没有点位", cut.Markup));
        Assert.Contains("还没有点位", cut.Markup);
        Assert.Contains("新增点位", cut.Markup);
    }

    /// <summary>
    /// 审计写不进去时整笔回滚：配置与审计同事务，不存在"工站改了但没留痕"这种中间态。
    /// </summary>
    /// <remarks>
    /// 页面行为在这里断言（失败提示 + 没有成功提示）；真的回滚由 DataTrace.Tests
    /// 用真 SQLite 配置库验证（替身不建真事务）。
    /// </remarks>
    [Fact]
    public async Task Audit_failure_rolls_the_save_back_instead_of_keeping_an_untraced_change()
    {
        SeedStationPage();
        Audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                "Success", "Blazor Server UI", null, null))
            .ThrowsAsync(new InvalidOperationException("审计库不可用"));

        var cut = RenderStations();
        await ClickButtonAsync(cut, "保存");

        Assert.Contains(Toast.Messages, m => m.Contains("审计库不可用"));
        // 报成功的话，现场会以为工站改动生效了，实际整笔回滚了。
        Assert.DoesNotContain(Toast.Messages, m => m.Contains("已保存并下发采集器"));
    }

    [Fact]
    public async Task New_plc_connection_starts_without_a_heartbeat_address()
    {
        Context.Render<MudBlazor.MudPopoverProvider>();
        var cut = Context.Render<PlcConfig>();

        await ClickButtonAsync(cut, "新增连接");

        // 心跳是写给某一台 PLC 的地址：预填 D0 换个品牌（西门子/Modbus）就是一条必然写不进去的配置。
        var (title, parameters) = Assert.Single(Dialogs.Shown);
        Assert.Equal("新增 PLC 连接", title);
        Assert.Equal("", parameters.Get<string>("HeartbeatAddress"));
    }

    [Fact]
    public async Task Read_test_opens_for_the_saved_connection()
    {
        var plc = Mitsubishi();
        plc.Heartbeat = new HeartbeatSettings { Address = "D10", Enabled = true, IntervalMs = 1000 };
        Config.Snapshot = new AppConfigurationSnapshot { PlcConnections = [plc] };
        Context.Render<MudBlazor.MudPopoverProvider>();
        var cut = Context.Render<PlcConfig>();

        await ClickButtonAsync(cut, "读取测试");

        var (title, parameters) = Assert.Single(Dialogs.Shown);
        Assert.Equal("读取测试", title);
        Assert.Same(plc, parameters.Get<PlcConnection>("Connection"));
    }
}

