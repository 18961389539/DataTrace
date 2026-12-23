using Bunit;
using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace DataTrace.Web.Tests;

public sealed class TrendPredictionPageTests : WebTestBase
{
    private static readonly DateTime T0 = new(2027, 1, 10, 8, 0, 0, DateTimeKind.Local);
    private readonly Mock<ITrendPredictionService> _predictions = new();

    public TrendPredictionPageTests()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 20, Code = "ST020", Name = "压装工位", Sequence = 1, Enabled = true,
                    Tags =
                    [
                        new TagDefinition
                        {
                            Id = 2, StationId = 20, Name = "压装压力", Unit = "kN",
                            Purpose = TagPurpose.QualityMeasurement, LowerLimit = 0, UpperLimit = 20, Enabled = true
                        }
                    ]
                },
                new Station
                {
                    Id = 30, Code = "ST030", Name = "压装二工位", Sequence = 2, Enabled = true,
                    Tags =
                    [
                        new TagDefinition
                        {
                            Id = 1, StationId = 30, Name = "压装压力", Unit = "kN",
                            Purpose = TagPurpose.QualityMeasurement, LowerLimit = 0, UpperLimit = 20, Enabled = true
                        }
                    ]
                }
            ],
            Recipes = [new Recipe { Id = 1, Code = "A01", Name = "电机控制器", Enabled = true }]
        };
    }

    [Fact]
    public void Page_renders_warning_cards_chart_signals_backtest_and_detail()
    {
        var requests = new List<TrendPredictionRequest>();
        _predictions.Setup(service => service.AnalyzeAsync(It.IsAny<TrendPredictionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TrendPredictionRequest, CancellationToken>((request, _) => requests.Add(request))
            .ReturnsAsync(BuildReport());
        Context.Services.AddSingleton(_predictions.Object);
        RenderPopoverHost();

        var cut = Context.Render<TrendPrediction>();
        cut.WaitForAssertion(() => Assert.Contains("自动分析摘要", cut.Markup));

        var firstRequest = Assert.Single(requests);
        Assert.Null(firstRequest.TagId);
        Assert.Null(firstRequest.StationCode);
        Assert.Null(firstRequest.RecipeCode);
        Assert.Equal(60, firstRequest.BucketMinutes);
        Assert.Equal(72, (firstRequest.To - firstRequest.From).TotalHours, 3);
        Assert.True(firstRequest.MaxBuckets >= 80);

        Assert.Contains("EWMA", cut.Find("[data-testid=trend-method-notice]").TextContent);
        Assert.Contains("CUSUM", cut.Find("[data-testid=trend-method-notice]").TextContent);
        Assert.Contains("线性回归预测", cut.Find("[data-testid=trend-method-notice]").TextContent);
        Assert.Contains("滑动标准差", cut.Find("[data-testid=trend-method-notice]").TextContent);
        Assert.Contains("变点检测", cut.Find("[data-testid=trend-method-notice]").TextContent);
        Assert.Contains("误报率", cut.Find("[data-testid=trend-method-notice]").TextContent);
        Assert.Contains("发现 2 个预警点位", cut.Find("[data-testid=trend-summary-text]").TextContent);
        Assert.Contains("预警 2", cut.Find("[data-testid=trend-warning-chip]").TextContent);
        Assert.Contains("紧急 1", cut.Find("[data-testid=trend-critical-chip]").TextContent);
        Assert.Contains("关注 0", cut.Find("[data-testid=trend-watch-chip]").TextContent);

        var cards = cut.FindAll("[data-testid=trend-warning-card]");
        Assert.Equal(2, cards.Count);
        Assert.Equal("Critical", cards[0].GetAttribute("data-level"));
        Assert.Equal("1", cards[0].GetAttribute("data-tag-id"));
        Assert.Equal("Warning", cards[1].GetAttribute("data-level"));
        Assert.Equal("2", cards[1].GetAttribute("data-tag-id"));

        Assert.Contains("ST030 压装二工位", cards[0].TextContent);
        Assert.Contains("已超出规格上限 20 kN", cards[0].QuerySelector("[data-testid=trend-alert-message]")!.TextContent);
        Assert.Contains("紧急", cards[0].QuerySelector("[data-testid=trend-level-chip]")!.TextContent);
        Assert.Contains("当前已越限", cards[0].QuerySelector("[data-testid=trend-eta]")!.TextContent);

        Assert.Contains("ST020 压装工位", cards[1].TextContent);
        Assert.Contains("连续上升", cards[1].QuerySelector("[data-testid=trend-alert-message]")!.TextContent);
        Assert.Contains("预计约 3.4 小时后接近规格上限 20 kN", cards[1].QuerySelector("[data-testid=trend-alert-message]")!.TextContent);
        Assert.Contains("约 3.4 小时", cards[1].QuerySelector("[data-testid=trend-eta]")!.TextContent);
        Assert.Contains("工装磨损", cards[1].QuerySelector("[data-testid=trend-recommendation]")!.TextContent);
        var warningAlgorithms = cards[1].QuerySelectorAll("[data-testid=trend-triggered-algo]").Select(node => node.TextContent).ToList();
        Assert.Contains("线性回归", warningAlgorithms);

        // 明细默认展示最高优先级点位（ST030 的越限点位），包含趋势图、五项算法和本点位回测事件。
        Assert.Contains("ST030 压装二工位", cut.Find("[data-testid=trend-detail]").TextContent);
        var chart = cut.Find("[data-testid=trend-chart]");
        Assert.Equal(20, chart.QuerySelectorAll("circle").Count);
        Assert.NotNull(chart.QuerySelector("polyline"));
        Assert.Contains("上限", cut.Find(".dt-trend-chart-legend").TextContent);

        var signals = cut.FindAll("[data-testid=trend-signal]");
        Assert.Equal(5, signals.Count);
        Assert.Equal(
            ["Ewma", "Cusum", "LinearRegression", "RollingStandardDeviation", "ChangePoint"],
            signals.Select(node => node.GetAttribute("data-algorithm") ?? "").ToArray());
        Assert.All(signals, node => Assert.True(node.TextContent.Length > 10));
        var linearSignal = signals.Single(node => node.GetAttribute("data-algorithm") == "LinearRegression");
        Assert.Equal("true", linearSignal.GetAttribute("data-triggered"));
        Assert.Contains("已触发", linearSignal.TextContent);

        var events = cut.FindAll("[data-testid=trend-backtest-event]");
        Assert.Equal(8, events.Count);
        Assert.Contains(events, row => row.GetAttribute("data-warning") == "true" && row.TextContent.Contains("是") && row.TextContent.Contains("4.0 小时"));
        Assert.Contains("误报率", cut.Find("[data-testid=trend-tag-backtest]").TextContent);
        Assert.Contains("平均提前 4.0 小时", cut.Find("[data-testid=trend-tag-backtest]").TextContent);

        var aggregate = cut.Find("[data-testid=trend-backtest]");
        Assert.Contains("滚动回测", aggregate.TextContent);
        Assert.Contains("4.0 小时", cut.Find("[data-testid=trend-lead-time]").TextContent);
        Assert.Contains("%", cut.Find("[data-testid=trend-false-alarm-rate]").TextContent);
        Assert.Empty(cut.FindAll("[data-testid=trend-backtest-unavailable]"));

        ClickButton(cut, "开始分析");
        cut.WaitForAssertion(() => Assert.Equal(2, requests.Count));
    }

    [Fact]
    public async Task Page_passes_filters_and_shows_no_warning_and_unavailable_backtest_states()
    {
        var normal = TrendPredictionEngine.Analyze(new TrendPredictionInput
        {
            TagId = 2,
            TagName = "压装压力",
            StationId = 20,
            StationCode = "ST020",
            StationName = "压装工位",
            Unit = "kN",
            Buckets = new[] { 15.0, 15.05, 14.95, 15.02, 14.98 }
                .Select((value, index) => new TrendBucket(T0.AddHours(index), value, 20, 0, 20)).ToList()
        });
        var report = new TrendPredictionReport
        {
            GeneratedAt = T0.AddHours(5),
            From = T0,
            To = T0.AddHours(5),
            BucketMinutes = 60,
            ScannedTagCount = 1,
            TagsWithDataCount = 1,
            Tags = [normal],
            Backtest = new TrendBacktestSummary { Evaluated = false, Note = "历史桶数不足：至少需要 12 个时间桶（训练 8 + 观察 4），当前仅 5 个。" },
            Summary = "共分析 1 个点位（1 个有数据），未发现进入预警窗口的趋势。"
        };
        var requests = new List<TrendPredictionRequest>();
        _predictions.Setup(service => service.AnalyzeAsync(It.IsAny<TrendPredictionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TrendPredictionRequest, CancellationToken>((request, _) => requests.Add(request))
            .ReturnsAsync(report);
        Context.Services.AddSingleton(_predictions.Object);
        RenderPopoverHost();

        var cut = Context.Render<TrendPrediction>();
        cut.WaitForAssertion(() => Assert.Contains("自动分析摘要", cut.Markup));
        Assert.NotNull(cut.Find("[data-testid=trend-no-warnings]"));
        Assert.Empty(cut.FindAll("[data-testid=trend-warning-card]"));
        Assert.Contains("历史桶数不足", cut.Find("[data-testid=trend-backtest-unavailable]").TextContent);
        var overview = cut.Find("[data-testid=trend-overview]").TextContent;
        Assert.Contains("当前范围暂不可回测", overview);
        Assert.Contains("—", overview);
        Assert.Equal(5, cut.FindAll("[data-testid=trend-signal]").Count);
        Assert.Contains("未发现显著趋势预警", cut.Find("[data-testid=trend-detail]").TextContent);

        var intSelects = cut.FindComponents<MudSelect<int>>();
        var windowSelect = intSelects.Single(component => component.Markup.Contains("历史范围", StringComparison.Ordinal));
        await windowSelect.InvokeAsync(() => windowSelect.Instance.ValueChanged.InvokeAsync(24));
        var bucketSelect = intSelects.Single(component => component.Markup.Contains("时间桶", StringComparison.Ordinal));
        await bucketSelect.InvokeAsync(() => bucketSelect.Instance.ValueChanged.InvokeAsync(30));
        var tagSelect = intSelects.Single(component => component.Markup.Contains("选择分析点位", StringComparison.Ordinal));
        await tagSelect.InvokeAsync(() => tagSelect.Instance.ValueChanged.InvokeAsync(2));
        var stringSelects = cut.FindComponents<MudSelect<string>>();
        Assert.Equal(2, stringSelects.Count);
        await stringSelects[0].InvokeAsync(() => stringSelects[0].Instance.ValueChanged.InvokeAsync("ST020"));
        await stringSelects[1].InvokeAsync(() => stringSelects[1].Instance.ValueChanged.InvokeAsync("A01"));
        cut.Render();

        ClickButton(cut, "开始分析");
        cut.WaitForAssertion(() => Assert.Equal(2, requests.Count));
        var filtered = requests[^1];
        Assert.Equal(24, (filtered.To - filtered.From).TotalHours, 3);
        Assert.Equal(30, filtered.BucketMinutes);
        Assert.Equal("ST020", filtered.StationCode);
        Assert.Equal("A01", filtered.RecipeCode);
        Assert.Equal(2, filtered.TagId);
        Assert.True(filtered.MaxBuckets >= 60);
    }

    [Fact]
    public void Page_maps_prediction_failure_to_safe_message_without_raw_exception_text()
    {
        _predictions.Setup(service => service.AnalyzeAsync(It.IsAny<TrendPredictionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLITE_ERROR: secret trend stack detail"));
        Context.Services.AddSingleton(_predictions.Object);
        RenderPopoverHost();

        var cut = Context.Render<TrendPrediction>();
        cut.WaitForAssertion(() => Assert.Contains("趋势分析失败", cut.Markup));

        var error = cut.Find("[data-testid=trend-error]").TextContent;
        Assert.Contains("趋势分析失败", error);
        Assert.DoesNotContain("SQLITE_ERROR", error);
        Assert.DoesNotContain("secret trend", error);
        Assert.NotNull(cut.Find("[data-testid=trend-error]").QuerySelector("button"));
    }

    private static TrendPredictionReport BuildReport()
    {
        var criticalValues = new[]
        {
            10.0, 10.1, 9.9, 10.0, 10.1, 9.9, 10.0, 10.0,
            12.0, 12.1, 12.0, 10.0, 10.0, 10.1, 9.9,
            13.0, 15.0, 17.0, 19.0, 21.0
        };
        var critical = TrendPredictionEngine.Analyze(new TrendPredictionInput
        {
            TagId = 1,
            TagName = "压装压力",
            StationId = 30,
            StationCode = "ST030",
            StationName = "压装二工位",
            Unit = "kN",
            Buckets = criticalValues.Select((value, index) => new TrendBucket(T0.AddHours(index), value, 20, 0, 20)).ToList()
        }, new TrendPredictionOptions
        {
            AnalysisWindowBuckets = 16,
            BacktestMinTrainBuckets = 8,
            BacktestHorizonBuckets = 4
        });
        var warning = TrendPredictionEngine.Analyze(new TrendPredictionInput
        {
            TagId = 2,
            TagName = "压装压力",
            StationId = 20,
            StationCode = "ST020",
            StationName = "压装工位",
            Unit = "kN",
            Buckets = new[] { 15.2, 15.8, 16.4, 17.1, 17.8 }
                .Select((value, index) => new TrendBucket(T0.AddHours(index), value, 30, 0, 20)).ToList()
        });
        var normal = TrendPredictionEngine.Analyze(new TrendPredictionInput
        {
            TagId = 3,
            TagName = "拧紧扭矩",
            StationId = 20,
            StationCode = "ST020",
            StationName = "压装工位",
            Unit = "N·m",
            Buckets = new[] { 25.0, 25.1, 24.9, 25.0, 25.05 }
                .Select((value, index) => new TrendBucket(T0.AddHours(index), value, 30, 10, 50)).ToList()
        });
        var backtest = TrendPredictionEngine.CombineBacktests([critical.Backtest]);
        return new TrendPredictionReport
        {
            GeneratedAt = T0.AddHours(20),
            From = T0,
            To = T0.AddHours(20),
            BucketMinutes = 60,
            ScannedTagCount = 3,
            TagsWithDataCount = 3,
            Tags = [critical, warning, normal],
            Backtest = backtest,
            Summary = "发现 2 个预警点位，其中 1 个为紧急：ST030 压装压力、ST020 压装压力。建议优先核查趋势最快的点位，并结合下方算法与历史回测确认。"
        };
    }
}
