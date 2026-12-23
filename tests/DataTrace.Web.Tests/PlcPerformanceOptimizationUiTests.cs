using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class PlcPerformanceOptimizationUiTests : WebTestBase
{
    private readonly MemoryPlcPerformanceBaselineStore _baselines = new();

    private static (PlcConnection Connection, Station Station) BuildTopology()
    {
        var connection = new PlcConnection
        {
            Id = 2,
            Name = "PLC02",
            Brand = PlcBrand.KeyenceKv,
            Host = "192.168.10.22",
            Port = 8501,
            TimeoutMs = 1000,
            MergeGapWords = 0,
            Enabled = true
        };
        var station = new Station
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
        };
        return (connection, station);
    }

    private static PlcTrafficView Traffic(double averageMs = 96, double p95Ms = 145, int total = 100)
        => new(
            2,
            "PLC02",
            TotalCount: total,
            FailureCount: 0,
            LastDurationMs: (long)averageMs,
            MaxDurationMs: (long)p95Ms,
            LastSuccessAt: DateTime.Now,
            Recent: [],
            RecentFailures: [],
            AverageDurationMs: averageMs,
            P95DurationMs: p95Ms,
            P99DurationMs: p95Ms,
            TimeoutCount: 0,
            DisconnectCount: 0,
            ReconnectCount: 0);

    private void Seed(PlcConnection connection, Station station, PlcTrafficView traffic)
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            PlcConnections = [connection],
            Stations = [station]
        };
        var diagnostics = new CollectorDiagnostics();
        diagnostics.PublishPlcTraffic(traffic);
        Context.Services.AddSingleton<ICollectorDiagnostics>(diagnostics);
        Context.Services.AddSingleton<IPlcPerformanceBaselineStore>(_baselines);
    }

    [Fact]
    public async Task Optimization_page_shows_candidates_brand_limits_and_runs_controlled_verification()
    {
        var (connection, station) = BuildTopology();
        var traffic = Traffic();
        Seed(connection, station, traffic);
        var analysis = PlcReadOptimizationAnalyzer.Analyze(connection, [station], traffic);

        var policy = new PlcReadPerformanceTestPolicy(
            WindowSeconds: 30, MaxRequests: 64, MaxTotalWords: 16384,
            MaxCandidatePlans: 3, RequestIntervalMs: 0, CooldownSeconds: 0);
        IReadOnlyList<PlcReadPlanCandidate>? passedCandidates = null;
        bool? passedConfirmed = null;
        var verifier = new Mock<IPlcReadPerformanceVerifier>();
        verifier.SetupGet(item => item.Policy).Returns(policy);
        verifier.Setup(item => item.UnavailableReason(2)).Returns((string?)null);
        verifier.Setup(item => item.VerifyAsync(
                It.IsAny<PlcConnection>(), It.IsAny<IReadOnlyList<Station>>(),
                It.IsAny<IReadOnlyList<PlcReadPlanCandidate>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PlcConnection _, IReadOnlyList<Station> _, IReadOnlyList<PlcReadPlanCandidate> candidates, bool confirmed, CancellationToken _) =>
            {
                passedCandidates = candidates.ToList();
                passedConfirmed = confirmed;
                var baseline = candidates.First(item => item.Key == analysis.Baseline.Key);
                var recommended = candidates.First(item => item.Key == analysis.Recommended.Key);
                return new PlcReadPlanVerificationResult(
                    2, "PLC02", DateTime.Now, DateTime.Now.AddSeconds(2), true, false, null,
                    [
                        new PlcCandidateVerificationResult(
                            baseline.Key, baseline.Name, true, baseline.BlockCount, baseline.TotalWordsRead,
                            1152, 96, 145, 150, Enumerable.Repeat(96L, baseline.BlockCount).ToList(), null),
                        new PlcCandidateVerificationResult(
                            recommended.Key, recommended.Name, true, recommended.BlockCount, recommended.TotalWordsRead,
                            76, 38, 56, 60, Enumerable.Repeat(38L, recommended.BlockCount).ToList(), null)
                    ],
                    "受控窗口 10:00:00–10:00:02：完成 2/2 个候选，共 14 次只读请求 / 114 字，全部为低优先级只读、无写入。");
            });
        Context.Services.AddSingleton(verifier.Object);
        RenderPopoverHost();

        var cut = Context.Render<PlcPerformance>();
        cut.WaitForAssertion(() => Assert.Contains("智能 PLC 通信优化", cut.Markup), TimeSpan.FromSeconds(5));

        var card = cut.Find("[data-testid=plc-optimization-2]");
        Assert.Contains("品牌通信限制：基恩士 KV 上位链路", card.TextContent);
        Assert.Contains("单次最多 160 字", card.TextContent);
        Assert.Contains("只读", card.TextContent);
        Assert.Contains("我确认当前处于受控调试窗口", card.TextContent);
        Assert.Contains("低优先级", card.TextContent);

        Assert.True(cut.FindAll("[data-testid=plc-candidates-2] tbody tr").Count >= 6);
        Assert.Equal(3, cut.FindAll("[data-testid=plc-block-size-comparison-2] tbody tr").Count);
        Assert.Contains("读取空闲地址额外成本", cut.Find("[data-testid=plc-idle-cost-2]").TextContent);
        Assert.Contains("空闲", cut.Find("[data-testid=plc-idle-cost-2]").TextContent);
        Assert.Contains("额外成本", cut.Find("[data-testid=plc-idle-cost-2]").TextContent);
        Assert.Contains("预计", cut.Find("[data-testid=plc-plan-compare-2]").TextContent);
        Assert.Contains("预计 96 ms", cut.Find("[data-testid=plc-plan-compare-2]").TextContent);

        var verifyButton = cut.Find("[data-testid=plc-verify-button-2]");
        Assert.True(verifyButton.HasAttribute("disabled"));
        cut.Find("[data-testid=plc-window-confirm-2]").Change(true);
        cut.WaitForAssertion(() => Assert.False(cut.Find("[data-testid=plc-verify-button-2]").HasAttribute("disabled")));
        cut.Find("[data-testid=plc-verify-button-2]").Click();

        cut.WaitForAssertion(() =>
            Assert.NotNull(cut.FindAll("[data-testid=plc-verification-result-2]").FirstOrDefault()), TimeSpan.FromSeconds(5));
        var verification = cut.Find("[data-testid=plc-verification-result-2]");
        Assert.Contains("完成 2/2", verification.TextContent);
        Assert.Contains("38", verification.TextContent);
        Assert.Contains("实测", cut.Find("[data-testid=plc-plan-compare-2]").TextContent);
        Assert.Contains("实测参数推荐", cut.Find("[data-testid=plc-measured-recommendation-2]").TextContent);
        Assert.Contains("推荐采用合并间隙", cut.Find("[data-testid=plc-measured-recommendation-2]").TextContent);
        Assert.Contains("本页只给建议，不会自动修改配置", cut.Find("[data-testid=plc-measured-recommendation-2]").TextContent);

        Assert.True(passedConfirmed);
        Assert.Equal(analysis.Baseline.Key, passedCandidates![0].Key);
        Assert.Equal(analysis.Recommended.Key, passedCandidates[1].Key);
        Assert.Equal(3, passedCandidates.Count);

        cut.WaitForAssertion(() =>
            Assert.Contains("性能稳定", cut.Find("[data-testid=plc-regression-2]").TextContent));
        Assert.Equal("性能稳定", cut.Find("[data-testid=plc-regression-status-2]").TextContent.Trim());
        var saved = await _baselines.GetAsync(2);
        Assert.NotNull(saved);
        Assert.Equal(12, saved.BlockCount);
        Assert.Equal(96, saved.AverageDurationMs);
        Assert.Equal(145, saved.P95DurationMs);
    }

    [Fact]
    public async Task Regression_monitor_shows_degraded_status_for_stored_baseline_and_slow_live_traffic()
    {
        var (connection, station) = BuildTopology();
        var analysis = PlcReadOptimizationAnalyzer.Analyze(connection, [station], Traffic());
        var measured = new PlcCandidateVerificationResult(
            analysis.Baseline.Key, analysis.Baseline.Name, true,
            analysis.Baseline.BlockCount, analysis.Baseline.TotalWordsRead,
            1152, 96, 145, 150, Enumerable.Repeat(96L, analysis.Baseline.BlockCount).ToList(), null);
        var baseline = PlcPerformanceRegressionAnalyzer.CreateBaseline(analysis, measured, "engineer", DateTime.Now.AddHours(-1));
        await _baselines.SaveAsync(baseline);
        Seed(connection, station, Traffic(135, 195, 120));
        RenderPopoverHost();

        var cut = Context.Render<PlcPerformance>();
        cut.WaitForAssertion(() =>
            Assert.Contains("性能退化", cut.Find("[data-testid=plc-regression-2]").TextContent), TimeSpan.FromSeconds(5));

        Assert.Equal("性能退化", cut.Find("[data-testid=plc-regression-status-2]").TextContent.Trim());
        var regression = cut.Find("[data-testid=plc-regression-2]").TextContent;
        Assert.Contains("检测到优化后性能退化", regression);
        Assert.Contains("实时平均耗时", regression);
        Assert.Contains("实时 P95", regression);
        Assert.Contains("实测基线", regression);
    }
}
