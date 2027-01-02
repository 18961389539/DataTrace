using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>
/// 工站配置页的「试读一次」：一个只读的配置验证入口。
/// </summary>
/// <remarks>
/// 它存在的意义是"保存之前先看看地址配对没有"。所以页面要保证两件事：
/// 读得到的时候把值如实摊开；读不到的时候把原因说清楚，而不是给一个点不动的按钮。
/// </remarks>
public class StationsTrialTests : WebTestBase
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

    private static Station Station() => new()
    {
        Id = 10,
        PlcConnectionId = 1,
        Code = "ST010",
        Name = "上料工站",
        Sequence = 10,
        TriggerAddress = "D1000",
        TriggerValue = 1,
        PalletCodeAddress = "D1010",
        PalletCodeLength = 4,
        PositionCount = 1,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Enabled = true
    };

    private IRenderedComponent<Stations> Render(Station[]? stations = null, IStationTrialReader? reader = null)
    {
        // 审计要显式返回已完成的任务：页面 await 它，返回 null 会直接炸在页面上。
        Audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);

        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [Mitsubishi()],
            Stations = stations ?? [Station()]
        };

        if (reader is not null)
            Context.Services.AddSingleton(reader);
        RenderPopoverHost();
        return Context.Render<Stations>();
    }

    [Fact]
    public void Trial_button_is_reachable_by_an_accessible_name()
    {
        var cut = Render();

        var button = cut.FindAll("button").Single(b => b.TextContent.Contains("试读一次"));
        var label = button.GetAttribute("aria-label");
        Assert.NotNull(label);
        Assert.Contains("ST010", label);
    }

    [Fact]
    public void Trial_and_save_actions_share_the_station_toolbar()
    {
        var cut = Render();

        var toolbar = cut.Find(".dt-station-actions");

        Assert.Contains("试读一次", toolbar.TextContent);
        Assert.Contains("保存 ST010", toolbar.TextContent);
    }

    [Fact]
    public async Task Compact_station_picker_filters_options_and_focuses_the_selected_editor()
    {
        var other = Station();
        other.Id = 20;
        other.Code = "ST020";
        other.Name = "检测工站";
        other.Sequence = 20;
        var cut = Render([Station(), other]);

        Assert.Equal(2, cut.FindAll(".station-list-item-select").Count);
        Assert.NotNull(cut.Find(".dt-station-picker"));

        TypeInto(cut, "搜索工站", "not-a-station");
        var picker = cut.Find("select[aria-label='选择工站']");
        // 无匹配时下拉为空：筛选按编码/名称，不再保留占位 option。
        Assert.Empty(picker.QuerySelectorAll("option"));
        Assert.DoesNotContain("ST020", picker.TextContent);
        Assert.DoesNotContain("ST010", picker.TextContent);

        TypeInto(cut, "搜索工站", "ST020");
        Assert.Contains("ST020", picker.TextContent);

        await picker.ChangeAsync("20");

        Assert.Equal("20", picker.GetAttribute("value"));
        Assert.Contains("ST020 检测工站", cut.Find(".dt-station-editor-heading").TextContent);
    }

    [Fact]
    public async Task Trial_renders_the_values_it_read()
    {
        Trial.Result = Result();
        var cut = Render();

        await ClickButtonAsync(cut, "试读一次");

        Assert.Equal(1, Trial.CallCount);
        Assert.Contains("试读结果", cut.Markup);
        Assert.Contains("12.4 kPa", cut.Markup);
        Assert.Contains("PLT-000123", cut.Markup);
        // 原始字是判断字序问题的唯一线索，必须出现在结果里。
        Assert.Contains("0x000C", cut.Markup);
    }

    [Fact]
    public async Task Trigger_mismatch_and_unreadable_tag_are_called_out()
    {
        Trial.Result = Result() with
        {
            Trigger = new StationTrialTrigger("D1000", 1, 7, false, null),
            Tags =
            [
                new StationTrialTag("压力", "D1030", false, "0x000C", "12.4 kPa", false, false, false, "10–20"),
                new StationTrialTag("温度", "D1040", false, "", "—", true, false, false, "不判定")
            ]
        };

        var cut = Render();
        await ClickButtonAsync(cut, "试读一次");

        // "不匹配"与"未读到"是两种不同的问题，页面必须分别说清楚。
        Assert.Contains("不匹配", cut.Markup);
        Assert.Contains("未读到", cut.Markup);
    }

    [Fact]
    public void Unavailable_trial_is_disabled_and_explains_why()
    {
        Trial.Unavailable = "采集已关闭：PLC 连接未建立，无法试读。请先开启采集。";
        var cut = Render();

        var button = cut.FindAll("button").Single(b => b.TextContent.Contains("试读一次"));
        Assert.True(button.HasAttribute("disabled"));
        // 光禁用不说原因，用户只会以为页面坏了。
        Assert.Contains("采集已关闭", cut.Markup);
    }

    [Fact]
    public async Task Trial_failure_is_shown_instead_of_breaking_the_page()
    {
        Trial.Result = Result() with { Error = "点位地址非法: 这不是地址", Tags = [], Curves = [] };
        var cut = Render();

        await ClickButtonAsync(cut, "试读一次");

        Assert.Contains("点位地址非法", cut.Markup);
        Assert.Contains("试读结果", cut.Markup);
    }

    [Fact]
    public async Task Trial_is_audited()
    {
        Trial.Result = Result();
        var cut = Render();

        await ClickButtonAsync(cut, "试读一次");

        Audit.Verify(
            a => a.WriteAsync(
                "admin", "Trial", "Station", "ST010", null, It.IsAny<string>(),
                It.IsAny<CancellationToken>(), "Success", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Once);
    }

    [Fact]
    public async Task Switching_stations_clears_the_completed_trial()
    {
        var other = Station();
        other.Id = 20;
        other.Code = "ST020";
        other.Sequence = 20;
        Trial.Result = Result();
        var cut = Render([Station(), other]);
        await ClickButtonAsync(cut, "试读一次");

        await cut.InvokeAsync(() => cut.FindAll(".station-list-item-select")[1].Click());

        Assert.Contains("保存 ST020", cut.Markup);
        Assert.DoesNotContain("试读结果", cut.Markup);
        Assert.DoesNotContain("PLT-000123", cut.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Switching_stations_discards_a_late_trial_even_after_switching_back(bool switchBack)
    {
        var other = Station();
        other.Id = 20;
        other.Code = "ST020";
        other.Sequence = 20;
        var pending = new TaskCompletionSource<StationTrialResult>();
        var reader = new Mock<IStationTrialReader>();
        reader.Setup(service => service.ReadAsync(It.IsAny<Station>(), It.IsAny<PlcConnection>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = Render([Station(), other], reader.Object);
        var reading = cut.FindAll("button").Single(button => button.TextContent.Contains("试读一次")).ClickAsync();
        reader.Verify(service => service.ReadAsync(It.IsAny<Station>(), It.IsAny<PlcConnection>(), It.IsAny<CancellationToken>()), Times.Once);
        await cut.InvokeAsync(() => cut.FindAll(".station-list-item-select")[1].Click());
        if (switchBack)
            await cut.InvokeAsync(() => cut.FindAll(".station-list-item-select")[0].Click());

        await cut.InvokeAsync(() => pending.SetResult(Result()));
        await reading;

        Assert.DoesNotContain("试读结果", cut.Markup);
        Assert.DoesNotContain("PLT-000123", cut.Markup);
        Audit.Verify(service => service.WriteAsync("admin", "Trial", "Station", "ST010", null,
            It.IsAny<string>(), It.IsAny<CancellationToken>(), "Success", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Editing_addresses_marks_the_trial_stale_and_keeps_the_read_snapshot(bool editWhileReading)
    {
        var pending = new TaskCompletionSource<StationTrialResult>();
        Station? captured = null;
        var reader = new Mock<IStationTrialReader>();
        reader.Setup(service => service.ReadAsync(It.IsAny<Station>(), It.IsAny<PlcConnection>(), It.IsAny<CancellationToken>()))
            .Callback<Station, PlcConnection, CancellationToken>((station, connection, token) => captured = station)
            .Returns(pending.Task);
        var station = Station();
        station.Positions.First().OccupiedAddress = "D1020";
        var cut = Render([station], reader.Object);
        var reading = cut.FindAll("button").Single(button => button.TextContent.Contains("试读一次")).ClickAsync();
        if (!editWhileReading)
        {
            await cut.InvokeAsync(() => pending.SetResult(Result()));
            await reading;
        }
        await cut.InvokeAsync(() => cut.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "托盘码地址")
            .Instance.ValueChanged.InvokeAsync("D2010"));
        await cut.InvokeAsync(() => cut.FindComponents<MudTextField<string>>().Single(field => field.Instance.Label == "有料地址")
            .Instance.ValueChanged.InvokeAsync("D2020"));
        if (editWhileReading)
        {
            await cut.InvokeAsync(() => pending.SetResult(Result()));
            await reading;
        }

        Assert.Equal("D1010", captured!.PalletCodeAddress);
        Assert.Equal("D1020", captured.Positions.First().OccupiedAddress);
        var panel = cut.Find(".dt-trial-panel");
        Assert.Contains("已过期", panel.TextContent);
        Assert.Contains("ST010", panel.TextContent);
        Assert.Contains("D1010", panel.TextContent);
        Assert.Contains("D1020", panel.TextContent);
        Assert.DoesNotContain("D2010", panel.TextContent);
        Assert.DoesNotContain("D2020", panel.TextContent);

        reader.Setup(service => service.ReadAsync(It.IsAny<Station>(), It.IsAny<PlcConnection>(), It.IsAny<CancellationToken>()))
            .Callback<Station, PlcConnection, CancellationToken>((station, connection, token) => captured = station)
            .ReturnsAsync(Result());
        await ClickButtonAsync(cut, "试读一次");
        Assert.Equal("D2010", captured.PalletCodeAddress);
        Assert.Equal("D2020", captured.Positions.First().OccupiedAddress);
        panel = cut.Find(".dt-trial-panel");
        Assert.DoesNotContain("已过期", panel.TextContent);
        Assert.Contains("D2010", panel.TextContent);
        Assert.Contains("D2020", panel.TextContent);
    }

    [Fact]
    public async Task Device_state_address_field_validates_bit_address_and_renders_trial_state()
    {
        var station = Station();
        station.DeviceStateAddress = "D100";
        Trial.Result = Result() with
        {
            DeviceStateAddress = "D100",
            DeviceStateCode = (short)StationDeviceState.Running,
            DeviceState = StationDeviceState.Running,
            DeviceStateRawText = "0x0001",
            DeviceStateText = "1 · 自动运行"
        };

        var cut = Render([station]);
        Assert.Contains("0=离线/未就绪", cut.Markup);
        Assert.Contains("6=急停", cut.Markup);
        Assert.Contains("自定义 PLC 码到软件七态的映射", cut.Markup);
        Assert.DoesNotContain("填入标准七态", cut.Markup);
        await ClickButtonAsync(cut, "自定义 PLC 码到软件七态的映射");
        Assert.Contains("填入标准七态", cut.Markup);
        Assert.Contains("填入 1运行/2停止/3报警/4初始化", cut.Markup);

        await ClickButtonAsync(cut, "试读一次");
        var panel = cut.Find(".dt-trial-panel");
        Assert.Contains("设备状态", panel.TextContent);
        Assert.Contains("D100", panel.TextContent);
        Assert.Contains("1 · 自动运行", panel.TextContent);

        // 位地址（M100）必须被实时校验拦截。
        await cut.InvokeAsync(() => cut.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "设备状态地址（可选）")
            .Instance.ValueChanged.InvokeAsync("M100"));
        Assert.Contains("不支持位地址", cut.Markup);
    }

    [Fact]
    public async Task Direct_plc_alarm_renders_in_station_tab_trial_panel_and_edit_dialog()
    {
        var station = Station();
        station.Alarms =
        [
            new StationAlarmDefinition
            {
                Id = 1,
                StationId = station.Id,
                Name = "电机过热",
                Enabled = true,
                PlcAddress = "M10",
                TriggerWhenTrue = true,
                Severity = AlarmSeverity.Critical,
                SampleIntervalMs = 1000
            }
        ];
        Trial.Result = Result() with
        {
            DeviceAlarms =
            [
                new StationTrialDeviceAlarm("电机过热", "M10", true, true, "True (1)", null)
            ]
        };

        var cut = Render([station]);
        await cut.InvokeAsync(() => cut.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains("报警")).Click());
        Assert.Contains("PLC：M10", cut.Markup);
        Assert.Contains("= True（非0）", cut.Markup);
        Assert.Contains("紧急", cut.Markup);

        await ClickButtonAsync(cut, "试读一次");
        var panel = cut.Find(".dt-trial-panel");
        Assert.Contains("报警 · 电机过热", panel.TextContent);
        Assert.Contains("M10", panel.TextContent);
        Assert.Contains("True (1)", panel.TextContent);
        Assert.Contains("已触发", panel.TextContent);
    }

    [Fact]
    public async Task Direct_plc_alarm_edit_dialog_validates_bit_address_and_rejects_invalid_address()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();

        var reference = await dialogs.ShowAsync<DataTrace.Web.Components.Dialogs.StationAlarmEditDialog>("新增报警", new DialogParameters
        {
            ["Alarm"] = new StationAlarmDefinition
            {
                Name = "电机过热",
                PlcAddress = "M10",
                TriggerWhenTrue = true,
                Severity = AlarmSeverity.Critical,
                SampleIntervalMs = 1000
            },
            ["IsNew"] = true,
            ["Brand"] = PlcBrand.MitsubishiMc3E
        });
        provider.Render();

        Assert.DoesNotContain("地址写法不对", provider.Markup);

        await provider.InvokeAsync(() => provider.FindComponents<MudTextField<string>>()
            .Single(field => field.Instance.Label == "PLC 报警地址")
            .Instance.ValueChanged.InvokeAsync("BAD_ADDR"));

        Assert.Contains("地址写法不对", provider.Markup);
        Assert.False(reference.Result.IsCompleted);
    }

    [Fact]
    public async Task Device_state_recommend_button_fills_free_register_and_shows_occupancy_hint()
    {
        var station = Station();
        station.TriggerAddress = "D1000";
        station.PalletCodeAddress = "D1010";
        station.PalletCodeLength = 4;

        var cut = Render([station]);
        await ClickButtonAsync(cut, "推荐空闲地址");

        Assert.False(string.IsNullOrWhiteSpace(station.DeviceStateAddress));
        Assert.NotEqual("D1000", station.DeviceStateAddress);
        Assert.Contains("已推荐", cut.Markup);
        Assert.Contains("个寄存器", cut.Markup);
    }

    [Fact]
    public async Task Alarm_edit_dialog_supports_presets_single_bit_probe_and_save_and_next()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        PlcProbe.BitResult = new PlcBitProbeResult(DateTime.Now, 3, "M10", false, "False (0)", false, null);
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();

        var reference = await dialogs.ShowAsync<DataTrace.Web.Components.Dialogs.StationAlarmEditDialog>("新增报警", new DialogParameters
        {
            ["Alarm"] = new StationAlarmDefinition
            {
                PlcAddress = "M10",
                TriggerWhenTrue = true,
                SampleIntervalMs = 2000
            },
            ["IsNew"] = true,
            ["Brand"] = PlcBrand.MitsubishiMc3E,
            ["Connection"] = Mitsubishi(),
            ["Station"] = Station()
        });
        provider.Render();

        // 点击「安全光栅遮挡」预设：自动填入名称、常闭(False)电平、紧急级别与 500ms 周期
        await provider.InvokeAsync(() => provider.FindAll(".mud-chip")
            .First(c => c.TextContent.Contains("安全光栅遮挡"))
            .Click());
        Assert.Contains("500", provider.Markup);

        // 点击「试读此地址」：读回 False (0) 与常闭触发结果
        await provider.InvokeAsync(() => provider.FindAll("button")
            .First(b => b.TextContent.Contains("试读此地址"))
            .Click());
        Assert.Equal(1, PlcProbe.BitCallCount);
        Assert.Contains("False (0)", provider.Markup);
        Assert.Contains("报警触发中", provider.Markup);

        // 点击「保存并新增下一条」：返回 StationAlarmSaveAndNextRequest
        await provider.InvokeAsync(() => provider.FindAll("button")
            .First(b => b.TextContent.Contains("保存并新增下一条"))
            .Click());
        var dialogResult = await reference.Result;
        var nextReq = Assert.IsType<DataTrace.Web.Services.StationAlarmSaveAndNextRequest>(dialogResult?.Data);
        Assert.Equal("安全光栅遮挡", nextReq.Alarm.Name);
        Assert.False(nextReq.Alarm.TriggerWhenTrue);
        Assert.Equal(AlarmSeverity.Critical, nextReq.Alarm.Severity);
        Assert.Equal("M10", nextReq.Alarm.PlcAddress);
    }

    [Fact]
    public async Task Alarm_batch_dialog_generates_consecutive_free_bit_addresses_and_skips_occupied()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();

        var station = Station();
        station.Alarms =
        [
            new StationAlarmDefinition { Id = 1, StationId = station.Id, Name = "已占M11", Enabled = true, PlcAddress = "M11" }
        ];

        var reference = await dialogs.ShowAsync<DataTrace.Web.Components.Dialogs.StationAlarmBatchDialog>("批量生成", new DialogParameters
        {
            ["Brand"] = PlcBrand.MitsubishiMc3E,
            ["InitialStartAddress"] = "M10",
            ["Station"] = station,
            ["Connection"] = Mitsubishi(),
            ["Siblings"] = station.Alarms.ToList()
        });
        provider.Render();

        await provider.InvokeAsync(() => provider.FindComponents<MudTextField<string>>()
            .Single(f => f.Instance.Label == "报警名称列表（每行一条）")
            .Instance.ValueChanged.InvokeAsync("电机过热,紧急,常开\n安全门打开,紧急,常闭"));

        // M10 可用，M11 已被占跳过，第二条自动落到 M12
        Assert.Contains("M10", provider.Markup);
        Assert.Contains("M12", provider.Markup);

        await provider.InvokeAsync(() => provider.FindAll("button")
            .First(b => b.TextContent.Contains("批量创建"))
            .Click());
        var dialogResult = await reference.Result;
        var batch = Assert.IsAssignableFrom<IReadOnlyList<StationAlarmDefinition>>(dialogResult?.Data);
        Assert.Equal(2, batch.Count);
        Assert.Equal("M10", batch[0].PlcAddress);
        Assert.True(batch[0].TriggerWhenTrue);
        Assert.Equal("M12", batch[1].PlcAddress);
        Assert.False(batch[1].TriggerWhenTrue);
    }

    [Fact]
    public async Task Device_state_single_probe_and_live_alarm_badge_work_in_station_config_page()
    {
        var station = Station();
        station.DeviceStateAddress = "D1050";
        station.Alarms =
        [
            new StationAlarmDefinition
            {
                Id = 1,
                StationId = station.Id,
                Name = "电机过热",
                Enabled = true,
                PlcAddress = "M10",
                TriggerWhenTrue = true,
                Severity = AlarmSeverity.Critical
            }
        ];

        PlcProbe.Result = new PlcProbeResult(
            DateTime.Now, 4, "D1050", PlcDataType.Int16, "0x0005", "5", false, null)
        {
            Words = [5]
        };

        RuntimeStatus.UpsertStation(new DataTrace.Application.Realtime.StationRuntimeStatus
        {
            StationId = station.Id,
            StationCode = station.Code,
            StationName = station.Name,
            State = StationRuntimeState.Idle,
            LiveDeviceAlarms =
            [
                new DataTrace.Application.Realtime.StationLiveDeviceAlarm(
                    1, "电机过热", "M10", Active: true, "True (1)", DateTime.Now)
            ]
        });

        var cut = Render([station]);
        await ClickButtonAsync(cut, "试读状态");
        Assert.Contains("5 · 设备故障", cut.Markup);

        await cut.InvokeAsync(() => cut.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains("报警")).Click());
        Assert.Contains("实时：报警中 (True (1))", cut.Markup);
    }

    [Fact]
    public async Task Alarm_table_inline_probe_and_copy_work_for_direct_plc_alarms()
    {
        var station = Station();
        station.Alarms =
        [
            new StationAlarmDefinition
            {
                Id = 1,
                StationId = station.Id,
                Name = "电机过热",
                Enabled = true,
                PlcAddress = "M10",
                TriggerWhenTrue = true,
                Severity = AlarmSeverity.Critical
            }
        ];

        PlcProbe.BitResult = new PlcBitProbeResult(DateTime.Now, 2, "M10", true, "True (1)", false, null);
        var cut = Render([station]);
        await cut.InvokeAsync(() => cut.FindAll(".mud-tab").Single(tab => tab.TextContent.Contains("报警")).Click());

        // 行内单点试读（无运行态数据时显示行内试读结果芯片）
        await cut.InvokeAsync(() => cut.FindAll("button")
            .First(b => b.GetAttribute("aria-label") == "试读报警 电机过热")
            .Click());
        Assert.Contains("试读：触发 (True (1))", cut.Markup);

        // 点击行内「复制」按钮：打开新增对话框，预填「电机过热_复制」与自动推荐的下一位 M11
        await cut.InvokeAsync(() => cut.FindAll("button")
            .First(b => b.GetAttribute("aria-label") == "复制报警 电机过热")
            .Click());
        var opened = Assert.Single(Dialogs.Shown);
        Assert.Equal("新增报警", opened.Title);
        var copied = Assert.IsType<StationAlarmDefinition>(opened.Parameters["Alarm"]);
        Assert.Equal("电机过热_复制", copied.Name);
        Assert.Equal("M11", copied.PlcAddress);
    }

    private static StationTrialResult Result() => new(
        new DateTime(2026, 9, 30, 10, 0, 0),
        ElapsedMs: 47,
        BlockCount: 3,
        WordCount: 64,
        Trigger: new StationTrialTrigger("D1000", 1, 1, true, null),
        PalletCode: "PLT-000123",
        Occupied: true,
        Tags:
        [
            new StationTrialTag("压力", "D1030", false, "0x000C", "12.4 kPa", false, false, false, "10–20")
        ],
        Curves: [],
        Error: null);
}
