using Bunit;
using DataTrace.Application.Reporting;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Components.Reports;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// 报表指标展示组件：统一指标模型的口径渲染、离散/连续图表的区分、以及“空数据也要说清楚”。
/// </summary>
public class ReportMetricViewTests
{
    private static readonly DateTimeOffset CalculatedAt = new(2026, 9, 20, 8, 30, 0, TimeSpan.FromHours(8));

    private static TestContext CreateContext()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        return ctx;
    }

    [Fact]
    public void Metric_card_renders_value_counts_and_full_caliber()
    {
        var context = new MetricContext(
            new DateTime(2026, 9, 13), new DateTime(2026, 9, 19, 23, 59, 59),
            3, 8, 12, "A100", CalculatedAt);
        var metric = ReportMetricFactory.PieceYield(context, ok: 38, ng: 2, none: 3, qualityNg: 1, collectNg: 1);

        var cut = CreateContext().Render<ReportMetricCard>(parameters => parameters.Add(p => p.Metric, metric));
        var markup = cut.Markup;

        Assert.Contains("平均直通率", markup);
        Assert.Contains("95 %", markup);
        Assert.Contains("样本 40", markup);
        Assert.Contains("排除 3", markup);
        Assert.Contains("缺失 1", markup);
        Assert.Contains("异常 1", markup);
        Assert.Contains("统计口径", markup);
        Assert.Contains("时间范围", markup);
        Assert.Contains("2026-09-13 00:00 ~ 2026-09-19 23:59", markup);
        Assert.Contains("班次规则", markup);
        Assert.Contains("每班 12 小时", markup);
        Assert.Contains("计算公式", markup);
        Assert.Contains("OK ÷ (OK + NG)", markup);
        Assert.Contains("配方版本", markup);
        Assert.Contains("配置 v3", markup);
        Assert.Contains("统计版本", markup);
        Assert.Contains("yield-fpy-v1", markup);
        Assert.Contains("原始样本", markup);
        Assert.Contains("data-metric-key=\"yield.fpy\"", markup);
        Assert.DoesNotContain("_yield", markup);
    }

    [Fact]
    public void Metric_card_shows_error_reason_instead_of_a_fake_value()
    {
        var metric = new MetricResult("均值", null, "kN", 0, CalculatedAt, false, "区间内没有采样数据");

        var cut = CreateContext().Render<ReportMetricCard>(parameters => parameters.Add(p => p.Metric, metric));

        Assert.Contains("区间内没有采样数据", cut.Markup);
        Assert.Contains("样本 0", cut.Markup);
    }

    [Fact]
    public void Pareto_chart_uses_all_out_of_spec_counts_as_denominator_and_draws_cumulative_line()
    {
        IssueTopItem[] items =
        [
            new() { Name = "ST010 压装力", Count = 6 },
            new() { Name = "ST010 位移", Count = 3 },
            new() { Name = "ST020 温度", Count = 1 }
        ];

        var cut = CreateContext().Render<ReportParetoChart>(parameters => parameters
            .Add(p => p.Items, items)
            .Add(p => p.Total, 20));
        var markup = cut.Markup;

        Assert.Contains("aria-label=\"不良帕累托图\"", markup);
        Assert.Contains("超规格次数 Top 3，总次数 20", markup);
        Assert.Equal(3, cut.FindAll("rect").Count);
        // 6 / 20 = 30.0%：分母是区间全部超规格次数，不是榜内合计 10。
        Assert.Contains("占 30.0%", markup);
        Assert.Contains("占 15.0%", markup);
        Assert.Contains("占 5.0%", markup);
        Assert.Single(cut.FindAll("polyline"));
        Assert.Contains("累计 50", markup);
    }

    [Fact]
    public void Pareto_chart_explains_empty_state()
    {
        var cut = CreateContext().Render<ReportParetoChart>(parameters => parameters.Add(p => p.Items, []));

        Assert.Contains("区间内没有可绘制帕累托图的超规格次数", cut.Markup);
    }

    [Fact]
    public void Discrete_timeline_marks_events_and_does_not_connect_them_as_a_trend_line()
    {
        TrendPoint[] points =
        [
            new() { Time = new DateTime(2026, 9, 19, 8, 0, 0), Value = 1, PalletCode = "P0001" },
            new() { Time = new DateTime(2026, 9, 19, 8, 10, 0), Value = 2, PalletCode = "P0002" },
            new() { Time = new DateTime(2026, 9, 19, 8, 20, 0), Value = 1, PalletCode = "P0003" },
            new() { Time = new DateTime(2026, 9, 19, 8, 30, 0), Value = 1, PalletCode = "P0004" }
        ];

        var cut = CreateContext().Render<ReportDiscreteEventTimeline>(parameters => parameters
            .Add(p => p.Points, points));
        var markup = cut.Markup;

        Assert.Contains("aria-label=\"离散事件时间线\"", markup);
        Assert.Contains("不连接成普通趋势折线", markup);
        Assert.Equal(4, cut.FindAll("circle").Count);
        Assert.Empty(cut.FindAll("polyline"));
        Assert.Contains("1 · 3 次", markup);
        Assert.Contains("2 · 1 次", markup);
        Assert.Contains("P0003", markup);
        Assert.DoesNotContain("均值", markup);
    }

    [Fact]
    public void Distribution_charts_render_histogram_and_box_plot_for_continuous_points()
    {
        TrendPoint[] points = [.. Enumerable.Range(0, 8).Select(i => new TrendPoint
        {
            Time = new DateTime(2026, 9, 19, 8, i, 0),
            Value = 10 + i * 0.5
        })];

        var cut = CreateContext().Render<ReportDistributionCharts>(parameters => parameters
            .Add(p => p.Points, points)
            .Add(p => p.TagName, "压装力")
            .Add(p => p.Unit, "kN"));
        var markup = cut.Markup;

        Assert.Contains("aria-label=\"直方图\"", markup);
        Assert.Contains("aria-label=\"箱线图\"", markup);
        Assert.Contains("直方图 · 压装力", markup);
        Assert.Contains("箱线图 · 压装力", markup);
        Assert.Contains("data-count=", markup);
        Assert.Contains("中位", markup);
        Assert.Contains("最小", markup);
        Assert.Contains("最大", markup);
    }

    [Fact]
    public void Distribution_charts_explain_when_there_are_no_continuous_values()
    {
        var cut = CreateContext().Render<ReportDistributionCharts>(parameters => parameters
            .Add(p => p.Points, []));

        Assert.Contains("当前区间没有可用于分布的连续测量值", cut.Markup);
    }
}
