using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Web.Tests;

/// <summary>
/// PLC 通信性能分析页：指标表、读取优化建议与整站地址批量测试。
/// </summary>
public class PlcPerformancePageTests : WebTestBase
{
    [Fact]
    public async Task Shows_metrics_suggestion_and_runs_station_batch_test()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections =
            [
                new PlcConnection
                {
                    Id = 2,
                    Name = "PLC02",
                    Brand = PlcBrand.KeyenceKv,
                    Host = "192.168.10.22",
                    Port = 8501,
                    TimeoutMs = 1000,
                    MergeGapWords = 0,
                    Enabled = true
                }
            ],
            Stations =
            [
                new Station
                {
                    Id = 10,
                    PlcConnectionId = 2,
                    Code = "ST010",
                    Name = "压装站",
                    Sequence = 1,
                    TriggerAddress = "DM1000",
                    TriggerValue = 1,
                    PalletCodeAddress = "DM2000",
                    PalletCodeDataType = PlcDataType.Int16,
                    PalletCodeLength = 1,
                    Enabled = true,
                    Tags = Enumerable.Range(0, 11)
                        .Select(index => new TagDefinition
                        {
                            Id = 100 + index,
                            StationId = 10,
                            Name = $"压力{index}",
                            Address = $"DM{index * 10}",
                            DataType = PlcDataType.Int16,
                            Length = 1,
                            Enabled = true
                        })
                        .ToList()
                }
            ]
        };

        var diagnostics = new CollectorDiagnostics();
        diagnostics.PublishPlcTraffic(new PlcTrafficView(
            2,
            "PLC02",
            TotalCount: 100,
            FailureCount: 1,
            LastDurationMs: 35,
            MaxDurationMs: 120,
            LastSuccessAt: DateTime.Now,
            Recent: [],
            RecentFailures: [],
            AverageDurationMs: 35,
            P95DurationMs: 50,
            P99DurationMs: 68,
            TimeoutCount: 1,
            DisconnectCount: 2,
            ReconnectCount: 1));
        Context.Services.AddSingleton<ICollectorDiagnostics>(diagnostics);
        Trial.Result = new StationTrialResult(
            DateTime.Now,
            12,
            1,
            12,
            new StationTrialTrigger("DM1000", 1, 1, true, null),
            null,
            null,
            [
                new StationTrialTag("压力0", "DM0", false, "0001", "1", false, false, false, "—")
            ],
            [],
            null);
        RenderPopoverHost();

        var cut = Context.Render<PlcPerformance>();
        cut.WaitForAssertion(() => Assert.Contains("PLC 通信性能汇总", cut.Markup), TimeSpan.FromSeconds(5));

        Assert.Contains("PLC02", cut.Markup);
        Assert.Contains("35 ms", cut.Markup);
        Assert.Contains("68 ms", cut.Markup);
        Assert.Contains("1.00%", cut.Markup);
        Assert.Contains("断线 2 · 重连 1", cut.Markup);
        Assert.Contains("当前读取需要 12 次通信", cut.Markup);
        Assert.Contains("实际效果需通过试读验证", cut.Markup);
        Assert.Contains("批量测试整站", cut.Markup);

        var button = cut.FindAll("button").Single(b => b.GetAttribute("aria-label") == "批量测试整站 ST010");
        await button.ClickAsync(new());
        cut.WaitForAssertion(() => Assert.Contains("通过：点位 1/1 可读", cut.Markup), TimeSpan.FromSeconds(5));
        Assert.Equal(1, Trial.CallCount);
    }

    [Fact]
    public void Empty_state_explains_missing_plc_and_stations()
    {
        Context.Services.AddSingleton<ICollectorDiagnostics>(new CollectorDiagnostics());
        RenderPopoverHost();

        var cut = Context.Render<PlcPerformance>();
        cut.WaitForAssertion(() => Assert.Contains("PLC 通信性能汇总", cut.Markup), TimeSpan.FromSeconds(5));

        Assert.Contains("还没有 PLC 连接配置", cut.Markup);
        Assert.Contains("配置 PLC 与工站点位后", cut.Markup);
        Assert.Contains("还没有关联 PLC 的工站", cut.Markup);
    }
}
