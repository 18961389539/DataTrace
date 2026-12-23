using DataTrace.Application.Configuration;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>采集策略界面：工站工具栏入口、策略摘要、手动采集，以及数据记录对话框的事件前后记录展示与手动触发。</summary>
public class AcquisitionStrategyUiTests : WebTestBase
{
    private static PlcConnection SamplePlc() => new()
    {
        Id = 1,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static string EventStrategyJson()
    {
        var config = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.EventPrePost);
        config.PreSeconds = 10;
        config.PostSeconds = 5;
        config.EventOnNg = true;
        config.EventOnAlarm = true;
        return config.ToJson();
    }

    private static Station EventStation() => new()
    {
        Id = 10,
        PlcConnectionId = 1,
        Code = "OP20",
        Name = "压装工站",
        Sequence = 20,
        TriggerAddress = "D1000",
        TriggerValue = 1,
        PalletCodeAddress = "D1010",
        PalletCodeLength = 16,
        PositionCount = 1,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Enabled = true,
        AcquisitionStrategyJson = EventStrategyJson(),
        Tags =
        [
            new TagDefinition { Id = 1, StationId = 10, Name = "压力", Address = "D1100", DataType = PlcDataType.Float }
        ]
    };

    private IRenderedComponent<Stations> RenderStations(Station? station = null)
    {
        Audit
            .Setup(a => a.WriteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(Task.CompletedTask);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [SamplePlc()],
            Stations = [station ?? EventStation()]
        };
        RenderPopoverHost();
        return Context.Render<Stations>();
    }

    private static AcquisitionCaptureRecord EventCapture()
    {
        var at = new DateTime(2026, 12, 21, 10, 0, 0);
        return new AcquisitionCaptureRecord
        {
            StationId = 10,
            StationCode = "OP20",
            StationName = "压装工站",
            StrategyKind = AcquisitionStrategyKind.EventPrePost,
            TriggerReason = "设备 NG：压力 超限",
            StartedAt = at.AddSeconds(-10),
            TriggeredAt = at,
            CompletedAt = at.AddSeconds(5),
            ProductCode = "P-20-001",
            RecipeModel = "MODEL-A",
            PreSeconds = 10,
            PostSeconds = 5,
            Alarms =
            [
                new AcquisitionAlarmSnapshot
                {
                    Name = "压力 超限",
                    Source = "点位超限",
                    Description = "压力超出规格",
                    Value = 12,
                    Limit = 10
                }
            ],
            Curves =
            [
                new AcquisitionCurveSnapshot
                {
                    Code = "PRESS",
                    Name = "压力位移曲线",
                    PointCount = 3,
                    Series = [new AcquisitionCurveSeriesSnapshot { Name = "压力", Values = [1, 2, 3] }]
                }
            ],
            DeviceState = new Dictionary<string, string> { ["设备状态"] = "异常/不合格" },
            Samples =
            [
                new AcquisitionSample
                {
                    At = at.AddSeconds(-1),
                    Phase = "异常前",
                    Tags = [new AcquisitionTagSnapshot { Name = "压力", Display = "5.0", NumericValue = 5 }]
                },
                new AcquisitionSample
                {
                    At = at.AddSeconds(1),
                    Phase = "异常后",
                    Tags = [new AcquisitionTagSnapshot { Name = "压力", Display = "12.0", NumericValue = 12, OutOfLimit = true }]
                }
            ]
        };
    }

    [Fact]
    public void Station_toolbar_shows_acquisition_strategy_and_entry_buttons()
    {
        var cut = RenderStations();

        var toolbar = cut.Find(".dt-station-actions");
        Assert.Contains("事件前后（前10s/后5s）", cut.Markup);
        Assert.Contains("采集策略", toolbar.TextContent);
        Assert.Contains("手动采集", toolbar.TextContent);
        Assert.Contains("数据记录", toolbar.TextContent);
        Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("aria-label")?.Contains("配置工站 OP20 的采集策略") == true);
        Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("aria-label")?.Contains("手动采集工站 OP20") == true);
        Assert.Contains(cut.FindAll("button"), b => b.GetAttribute("aria-label")?.Contains("查看工站 OP20 的采集数据记录") == true);
    }

    [Fact]
    public void Manual_capture_button_calls_strategy_operations_and_reports_result()
    {
        StrategyOperations.ManualResult = new AcquisitionCaptureOutcome(true, "手动采集完成");
        var cut = RenderStations();

        ClickButton(cut, "手动采集");

        cut.WaitForAssertion(() => Assert.Equal(1, StrategyOperations.ManualCalls));
        cut.WaitForAssertion(() => Assert.Contains("手动采集", cut.Find(".dt-station-actions").TextContent));
    }

    [Fact]
    public async Task Strategy_dialog_renders_event_defaults_and_high_speed_polling_warning()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();
        var station = EventStation();

        await dialogs.ShowAsync<StationAcquisitionStrategyDialog>(
            "采集策略",
            new DialogParameters
            {
                ["Station"] = station,
                ["AllStations"] = new[] { station },
                ["StrategyJson"] = EventStrategyJson()
            },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("事件前后数据记录（推荐）", provider.Markup);
            Assert.Contains("异常前保留", provider.Markup);
            Assert.Contains("异常后保留", provider.Markup);
            Assert.Contains("点位超限（NG）触发", provider.Markup);
            Assert.Contains("保存产品编号与型号", provider.Markup);
            Assert.Contains("应用并保存工站", provider.Markup);
        });

        // 再打开高速连续策略：普通 PLC 轮询精度提示必须显著展示。
        var highSpeed = AcquisitionStrategyCatalog.DefaultConfig(AcquisitionStrategyKind.HighSpeedContinuous).ToJson();
        await dialogs.ShowAsync<StationAcquisitionStrategyDialog>(
            "采集策略",
            new DialogParameters
            {
                ["Station"] = station,
                ["AllStations"] = new[] { station },
                ["StrategyJson"] = highSpeed
            },
            new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("普通 PLC 网络轮询的采样精度受设备与通信周期限制", provider.Markup);
            Assert.Contains("曲线来自设备侧缓存/专用采集设备", provider.Markup);
            Assert.Contains("单次采集时长", provider.Markup);
        });
    }

    [Fact]
    public async Task Capture_dialog_lists_event_pre_post_record_and_can_trigger_manual_event()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();
        var record = EventCapture();
        CaptureStore.Records.Add(record);
        StrategyOperations.EventResult = new AcquisitionCaptureOutcome(true, "事件前后记录已保存", record);

        var parameters = new DialogParameters
        {
            ["StationId"] = 10,
            ["StationCode"] = "OP20",
            ["StrategyJson"] = EventStrategyJson()
        };
        await dialogs.ShowAsync<AcquisitionCaptureDialog>("采集数据记录", parameters, new DialogOptions
        {
            MaxWidth = MaxWidth.ExtraLarge,
            FullWidth = true
        });

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("事件前后采集", provider.Markup);
            Assert.Contains("设备 NG：压力 超限", provider.Markup);
            Assert.Contains("异常前 10 秒 / 异常后 5 秒", provider.Markup);
            Assert.Contains("P-20-001", provider.Markup);
            Assert.Contains("MODEL-A", provider.Markup);
            Assert.Contains("压力 超限", provider.Markup);
            Assert.Contains("压力位移曲线", provider.Markup);
            Assert.Contains("异常前", provider.Markup);
            Assert.Contains("异常后", provider.Markup);
            Assert.Contains("当时设备状态", provider.Markup);
        });

        ClickButton(provider, "手动触发事件记录");
        provider.WaitForAssertion(() => Assert.Equal(1, StrategyOperations.EventCalls));
        provider.WaitForAssertion(() => Assert.Contains("事件前后记录已保存", provider.Markup));
    }
}
