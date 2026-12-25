using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>PLC 仿真页：工站筛选与排序、托盘码校验、按钮互斥、触发前是否绑定模拟 PLC。</summary>
public class SimulatePageTests : WebTestBase
{
    private static Station St(int id, string code, int sequence, int plcId, bool enabled = true) => new()
    {
        Id = id,
        Code = code,
        Name = code,
        Sequence = sequence,
        PlcConnectionId = plcId,
        Enabled = enabled,
        TriggerAddress = "D200",
        TriggerValue = 1,
        PalletCodeAddress = "D100",
        PalletCodeLength = 16,
        PalletCodeDataType = PlcDataType.String
    };

    private static PlcConnection Plc(int id, PlcBrand brand) => new()
    {
        Id = id,
        Name = $"PLC{id}",
        Brand = brand,
        Enabled = true
    };

    private IRenderedComponent<Simulate> Render(
        IEnumerable<Station>? stations = null,
        IEnumerable<PlcConnection>? plcs = null,
        SystemSettings? settings = null)
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations = (stations ?? [St(1, "ST010", 1, 1)]).ToList(),
            PlcConnections = (plcs ?? [Plc(1, PlcBrand.Simulator)]).ToList(),
            Settings = settings ?? new SystemSettings()
        };

        // 页面上有 ⓘ（MudTooltip）——浮层宿主由基类统一补。
        RenderPopoverHost();
        return Context.Render<Simulate>();
    }

    [Fact]
    public void ShowsTriggerButtonsForEnabledStationsInSequenceOrder()
    {
        var cut = Render(
            stations:
            [
                St(1, "ST030", 2, 1),
                St(2, "ST010", 1, 1),
                St(3, "ST090", 3, 1, enabled: false)
            ]);

        var buttons = cut.FindAll("button")
            .Where(b => b.TextContent.Contains("触发"))
            .Select(b => b.TextContent.Trim())
            .ToList();

        Assert.Equal(["触发 ST010", "触发 ST030"], buttons);
    }

    [Fact]
    public void PromptsForStationSetupWhenNothingEnabled()
    {
        var cut = Render(stations: [St(1, "ST010", 1, 1, enabled: false)]);

        Assert.Contains("还没有启用的工站", cut.Markup);
        Assert.DoesNotContain("触发 ST010", cut.Markup);
    }

    [Fact]
    public void StatusChipFollowsSimulatorRunningFlag()
    {
        Simulator.Status = new LineSimulatorStatus { Running = true, CurrentPallet = "P0007" };

        var cut = Render();

        Assert.Contains("自动跑线中", cut.Markup);
        Assert.Contains("P0007", cut.Markup);
    }

    [Fact]
    public void StatusChipShowsPendingWriteBackBlockAndLinksToDiagnostics()
    {
        Simulator.Status = new LineSimulatorStatus
        {
            Running = false,
            PausedByPendingWriteBack = true,
            LastMessage = "自动仿真已暂停：工站 OP30 存在待人工核对的回写留证，请在诊断页解除留证后再开自动仿真"
        };

        var cut = Render(settings: new SystemSettings { SimulatorAutoRun = true });

        Assert.Contains("已启用 · 等待解除留证", cut.Markup);
        Assert.Contains("去诊断页解除留证", cut.Markup);
        Assert.Contains("/diagnostics#diag-manual", cut.Markup);
    }

    [Fact]
    public void EmptyPalletCodeBlocksRunAndExplainsWhy()
    {
        var cut = Render();

        TypeInto(cut, "指定托盘码", "   ");
        ClickButton(cut, "走完一条线");

        Assert.Contains("托盘码不能为空", cut.Markup);
        Assert.Empty(Simulator.RunRequests);
    }

    [Fact]
    public void OverlongPalletCodeIsRejectedBeforeHittingTheLine()
    {
        var cut = Render();

        TypeInto(cut, "指定托盘码", new string('P', 65));
        ClickButton(cut, "走完一条线");

        Assert.Contains("托盘码最长 64 个字符", cut.Markup);
        Assert.Empty(Simulator.RunRequests);
    }

    [Fact]
    public void RunTrimsPalletCodeAndReportsSuccess()
    {
        Simulator.RunResult = new LineRunResult(true, null, false, "托盘 P0007 已走完全线");
        var cut = Render();

        TypeInto(cut, "指定托盘码", "  P0007  ");
        ClickButton(cut, "走完一条线");

        Assert.Equal(new[] { "P0007" }, Simulator.RunRequests);
        Assert.Equal(Severity.Success, Toast.LastSeverity);
        Assert.Contains("P0007 已走完全线", Toast.LastMessage);
    }

    [Fact]
    public void RunThatStopsMidLineIsReportedAsAWarning()
    {
        // 采集停用/地址配错时会在某一站等回写超时：这时只走了半条线，不能再报"已仿真走线"。
        Simulator.RunResult = new LineRunResult(
            false, "ST020", true, "托盘 P0007 在 ST020 等待上位机回写超时，未走完；请确认采集已启用、该工站地址与扫描间隔是否正确");
        var cut = Render();

        TypeInto(cut, "指定托盘码", "P0007");
        ClickButton(cut, "走完一条线");

        Assert.Equal(Severity.Warning, Toast.LastSeverity);
        Assert.Contains("未走完", Toast.LastMessage);
        Assert.Contains("ST020", Toast.LastMessage);
    }

    [Fact]
    public void ClearingIntervalBlocksTheSaveInsteadOfFallingToTheMinimum()
    {
        var cut = Render();

        // 清空后落下限 500ms 会让写库频率翻几倍，而提示却是"仿真参数已保存"。
        TypeInto(cut, "托盘间隔(ms)", "");
        ClickButton(cut, "保存参数");

        Assert.Empty(Config.SavedSettings);
        Assert.Contains("托盘间隔不能为空", cut.Markup);
        Assert.Equal(Severity.Warning, Toast.LastSeverity);
    }

    [Fact]
    public void ClearingPalletPoolBlocksTheSave()
    {
        var cut = Render();

        // 落下限 1 会让每轮都用同一个托盘码，报表里按托盘分不开。
        TypeInto(cut, "托盘池数量(复用)", "");
        ClickButton(cut, "保存参数");

        Assert.Empty(Config.SavedSettings);
        Assert.Contains("托盘池数量不能为空", cut.Markup);
    }

    [Fact]
    public void UnsavedOptionsAreFlaggedInTheHeader()
    {
        var cut = Render();

        Assert.DoesNotContain("有未保存的参数", cut.Markup);

        TypeInto(cut, "托盘间隔(ms)", "1000");

        Assert.Contains("有未保存的参数", cut.Markup);
    }

    [Fact]
    public void NonFirstStationTriggerAsksBeforeWritingAJumpRecord()
    {
        var cut = Render(stations: [St(1, "ST020", 2, 1)]);

        // 非首站触发会让采集端把这条记成"跳站异常"，先确认。
        ClickButton(cut, "触发 ST020");
        var box = Assert.Single(Dialogs.MessageBoxes);
        Assert.Contains("不是首站", box.Message);
        Assert.Contains("跳站", box.Message);
        Assert.Contains("跳站", box.Acknowledge);

        Dialogs.MessageBoxResult = false;
        ClickButton(cut, "触发 ST020");
        Assert.Empty(Simulator.RunRequests);
    }

    [Fact]
    public void FirstStationTriggerNeedsNoConfirmation()
    {
        var station = St(1, "ST010", 1, 1);
        station.IsFirstStation = true;
        var cut = Render(stations: [station]);

        ClickButton(cut, "触发 ST010");

        Assert.Empty(Dialogs.MessageBoxes);
        Assert.True(Simulators.TryGet(1, out var driver));
        Assert.Equal(1, (short)driver!.GetWord("D200"));
    }

    [Fact]
    public void SimulatorActionsAreAudited()
    {
        var cut = Render(settings: new SystemSettings { SimulatorAutoRun = false });

        ClickButton(cut, "触发 ST010");
        ClickButton(cut, "走完一条线");
        ClickButton(cut, "保存参数");
        ToggleSwitch(cut, true);

        foreach (var action in new[] { "TriggerStation", "RunPallet", "SaveOptions", "Enable" })
        {
            Audit.Verify(
                a => a.WriteAsync(It.IsAny<string>(), action, "LineSimulator", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                    "Success", "Blazor Server UI", null, null),
                Times.Once,
                $"动作 {action} 应留下审计记录");
        }
    }

    [Fact]
    public void AuditFailureIsReportedWithoutHidingTheAction()
    {
        Audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>(),
                "Success", "Blazor Server UI", null, null))
            .ThrowsAsync(new InvalidOperationException("审计库只读"));

        var cut = Render();
        ClickButton(cut, "走完一条线");

        Assert.Contains(Toast.Messages, m => m.Contains("审计记录失败") && m.Contains("审计库只读"));
        Assert.Contains(Toast.Messages, m => m.Contains("已走完全线"));
    }

    [Fact]
    public void RunFailureBecomesToastInsteadOfBreakingTheCircuit()
    {
        Simulator.FailRunWith = () => new InvalidOperationException("PLC 未连接");
        var cut = Render();

        ClickButton(cut, "走完一条线");

        Assert.Equal(Severity.Error, Toast.LastSeverity);
        Assert.Contains("PLC 未连接", Toast.LastMessage);
    }

    [Fact]
    public void AutoRunSwitchStartsLineAndPersistsSetting()
    {
        // 默认就是 true，先落到关闭态，拨到开才有"变化"可言。
        var cut = Render(settings: new SystemSettings { SimulatorAutoRun = false });

        ToggleSwitch(cut, true);

        Assert.Equal(new[] { true }, Simulator.RunningChanges);
        Assert.Contains(nameof(IConfigRepository.SaveSettingsAsync), Config.Calls);
        // 断言落库的那一份：库里的快照要等真保存才变，界面上的开关只改页面值。
        Assert.True(Assert.Single(Config.SavedSettings).SimulatorAutoRun);
    }

    [Fact]
    public void TriggerRefusesStationsNotBoundToSimulatorPlc()
    {
        var cut = Render(
            stations: [St(1, "ST010", 1, plcId: 7)],
            plcs: [Plc(7, PlcBrand.MitsubishiMc3E)]);

        ClickButton(cut, "触发 ST010");

        Assert.Equal(Severity.Warning, Toast.LastSeverity);
        Assert.Contains("该工站未绑定模拟 PLC", Toast.LastMessage);
        Assert.False(Simulators.TryGet(7, out _));
    }

    [Fact]
    public void TriggerLoadsCycleIntoSimulatorMemory()
    {
        var cut = Render();

        ClickButton(cut, "触发 ST010");

        Assert.Equal(Severity.Success, Toast.LastSeverity);
        Assert.Contains("已触发 ST010", Toast.LastMessage);
        Assert.True(Simulators.TryGet(1, out var driver));
        Assert.Equal(1, (short)driver!.GetWord("D200"));
    }

    [Fact]
    public void DisposingPageUnsubscribesFromSimulatorEvents()
    {
        var cut = Render();

        cut.Dispose();

        // 已释放的组件再收到回调会抛异常；这里必须安静地什么都不做。
        Simulator.RaiseChanged();
    }

    [Fact]
    public void SaveFailureKeepsButtonUsableAndWarns()
    {
        var cut = Render(settings: new SystemSettings { SimulatorAutoRun = false });
        Config.FailWith = () => new InvalidOperationException("配置库锁定");

        ToggleSwitch(cut, true);

        Assert.Equal(Severity.Error, Toast.LastSeverity);
        Assert.Contains("自动跑线配置保存失败，运行状态未改变：配置库锁定", Toast.LastMessage);
        Assert.Empty(Simulator.RunningChanges);
        Assert.Empty(Config.SavedSettings);
    }

    [Fact]
    public async Task SimulatorInjectsSevenStateDeviceStatusAndDirectBitAlarmIntoDriverMemory()
    {
        var station = St(1, "ST010", 1, plcId: 1);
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
                TriggerWhenTrue = true
            }
        ];

        var cut = Render(stations: [station]);

        Assert.Contains("设备状态与位报警联调", cut.Markup);
        await cut.InvokeAsync(() => cut.FindAll("button").First(b => b.TextContent.Contains("5:设备故障")).Click());
        Assert.True(Simulators.TryGet(1, out var driver));
        Assert.Equal((short)5, (short)driver!.GetWord("D1050"));

        await cut.InvokeAsync(() => cut.FindComponents<MudBlazor.MudSwitch<bool>>()
            .Single(s => (s.Instance.Label ?? "").Contains("电机过热"))
            .Instance.ValueChanged.InvokeAsync(true));
        Assert.True(driver.GetBit("M10"));
    }

    [Fact]
    public async Task FaultProfilePanelMutatesAndResetsSimulatorDriverFaults()
    {
        var cut = Render();

        Assert.Contains("通讯与协议故障注入（SimulatorFaultProfile）", cut.Markup);

        await cut.InvokeAsync(() => cut.FindComponents<MudBlazor.MudSwitch<bool>>()
            .Single(s => (s.Instance.Label ?? "").Contains("回写失败"))
            .Instance.ValueChanged.InvokeAsync(true));

        Assert.True(Simulators.TryGet(1, out var driver));
        Assert.True(driver!.Faults.FailWriteBack);
        Assert.Contains("故障注入中", cut.Markup);

        ClickButton(cut, "一键恢复正常");
        Assert.True(Simulators.TryGet(1, out driver));
        Assert.True(driver!.Faults.IsClean);
    }

    [Fact]
    public async Task MesSimulationAndHistoricalSeedControlsRenderAndWork()
    {
        var cut = Render();

        Assert.Contains("MES 仿真与历史分析样本", cut.Markup);
        Assert.Contains("生成 60 条历史样本", cut.Markup);

        await cut.InvokeAsync(() => cut.FindComponents<MudBlazor.MudSwitch<bool>>()
            .Single(s => (s.Instance.Label ?? "").Contains("本地 MES 仿真"))
            .Instance.ValueChanged.InvokeAsync(true));

        var mesSim = Context.Services.GetRequiredService<IMesSimulationController>();
        Assert.True(mesSim.Enabled);
    }
}
