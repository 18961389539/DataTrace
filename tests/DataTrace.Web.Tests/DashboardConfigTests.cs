using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public class DashboardConfigTests : WebTestBase
{
    [Fact]
    public void FileDashboardLayoutStore_NormalizesLegacyAndInvalidValues_AndPersistsPerUser()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "dt-layout-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileDashboardLayoutStore(tempDir);

            var saved = store.Save("operator.1", new DashboardLayoutConfig
            {
                CardOrder = ["spool", "unknown-card", "stations", "spool"],
                Columns = 12,
                StationIds = [2, 0, -1, 2, 1],
                TimeRange = "invalid-range",
                AlarmFilter = "unknown",
                RefreshSeconds = 1,
                Metrics = ["yield", "YIELD", ""],
                ColorRules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["normal"] = "#16a34a"
                },
                BigScreenMode = true
            });

            Assert.Equal(["spool", "stations"], saved.CardOrder);
            Assert.Equal(3, saved.Columns);
            Assert.Equal([2, 1], saved.StationIds);
            Assert.Equal("shift", saved.TimeRange);
            Assert.Equal("all", saved.AlarmFilter);
            Assert.Equal(5, saved.RefreshSeconds);
            Assert.Equal(["yield"], saved.Metrics);
            Assert.True(saved.BigScreenMode);

            var loaded = store.Load("operator.1");
            Assert.Equal(saved.CardOrder, loaded.CardOrder);
            Assert.Equal(3, loaded.Columns);
            Assert.Equal("#16a34a", loaded.ColorRules["normal"]);

            store.Reset("operator.1");
            var afterReset = store.Load("operator.1");
            Assert.Equal("shift", afterReset.TimeRange);
            Assert.False(afterReset.BigScreenMode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void DashboardConfigPage_RendersStations_SavesNormalizedConfig_AndResets()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station { Id = 1, Code = "OP10", Name = "压装工站", Sequence = 1 },
                new Station { Id = 2, Code = "OP20", Name = "测试工站", Sequence = 2 }
            ]
        };

        DashboardLayouts.Save("admin", new DashboardLayoutConfig
        {
            Columns = 4,
            RefreshSeconds = 30,
            BigScreenMode = true,
            AlarmFilter = "critical",
            StationIds = [1]
        });

        RenderPopoverHost();
        var cut = Context.Render<DashboardConfig>();

        Assert.Contains("OP10 · 压装工站", cut.Markup);
        Assert.Contains("OP20 · 测试工站", cut.Markup);
        Assert.DoesNotContain("12 列", cut.Markup);
        Assert.Contains("当前账号：admin", cut.Markup);

        cut.Find("button:contains('保存配置')").Click();
        var saved = DashboardLayouts.Load("admin");
        Assert.Equal(4, saved.Columns);
        Assert.Equal(30, saved.RefreshSeconds);
        Assert.True(saved.BigScreenMode);
        Assert.Equal("critical", saved.AlarmFilter);

        cut.Find("button:contains('恢复默认')").Click();
        var reset = DashboardLayouts.Load("admin");
        Assert.Equal(3, reset.Columns);
        Assert.False(reset.BigScreenMode);
        Assert.Equal("all", reset.AlarmFilter);
    }

    [Fact]
    public void Dashboard_AppliesBigScreenMode_CardOrder_AlarmFilter_AndColorRules()
    {
        DashboardLayouts.Save("admin", new DashboardLayoutConfig
        {
            CardOrder = ["stations", "throughput"],
            BigScreenMode = true,
            AlarmFilter = "critical",
            ColorRules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["normal"] = "#16a34a",
                ["warning"] = "#eab308",
                ["critical"] = "#dc2626"
            }
        });

        var hub = new Mock<IRuntimeStatusHub>();
        hub.SetupGet(s => s.Stations).Returns(
        [
            new StationRuntimeStatus
            {
                StationId = 1,
                StationCode = "OP10",
                StationName = "工站 1",
                Sequence = 1,
                State = StationRuntimeState.Idle
            }
        ]);
        hub.SetupGet(s => s.Plcs).Returns([]);
        hub.SetupGet(s => s.Recent).Returns([]);
        hub.SetupGet(s => s.OpenSessions).Returns([]);
        hub.SetupGet(s => s.InProcessRecipes).Returns([]);
        hub.SetupGet(s => s.LastCollectorAt).Returns(DateTime.Now);
        hub.SetupGet(s => s.ActiveRecipeCode).Returns("");

        var reports = new Mock<IReportService>();
        reports.Setup(r => r.GetPieceYieldAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PieceYieldReport());
        reports.Setup(r => r.GetShiftStopsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShiftStopReport());
        reports.Setup(r => r.GetStationJudgementsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<StationJudgementCount>());

        var spool = new Mock<ISpoolStore>();
        spool.Setup(s => s.DescribeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new SpoolBacklog(0, null));

        // 注入一条 Info 级别报警：当 AlarmFilter = "critical" 时应被过滤掉
        AlarmBoard.Replace(new LineAlarmSnapshot([
            new LineAlarm(
                Key: "consecutive-ng:1",
                Kind: LineAlarmKind.ConsecutiveNg,
                Message: "工站 OP10 连续 NG",
                StationId: 1,
                Severity: AlarmSeverity.Info)
        ]));

        Context.Services.AddSingleton(hub.Object);
        Context.Services.AddSingleton(reports.Object);
        Context.Services.AddSingleton(spool.Object);
        RenderPopoverHost();

        var cut = Context.Render<Dashboard>(p => p.AddCascadingValue("ShopFloor", false));

        // BigScreenMode = true 时隐藏筛选栏和最近采集
        Assert.DoesNotContain("dt-station-filters", cut.Markup);
        Assert.DoesNotContain("最近采集", cut.Markup);

        // CardOrder = ["stations", "throughput"] 时工站概况在整线汇总之前，且不包含 KPI 栏
        var stationsIdx = cut.Markup.IndexOf("工站概况", StringComparison.Ordinal);
        var summaryIdx = cut.Markup.IndexOf("整线汇总", StringComparison.Ordinal);
        Assert.True(stationsIdx >= 0 && summaryIdx > stationsIdx);
        Assert.DoesNotContain("dt-kpi-card", cut.Markup);

        // ColorRules 自定义颜色通过 CSS 变量输出
        Assert.Contains("--mud-palette-success:#16a34a", cut.Markup);

        // AlarmFilter = "critical" 过滤掉 Info 报警，因此报警工站数为 0，且卡片不显示报警提示
        Assert.DoesNotContain("dt-line-metric-alert", cut.Markup);
        Assert.DoesNotContain("连续 NG", cut.Markup);
    }
}
