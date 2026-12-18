using DataTrace.Web.Components.Shared;
using DataTrace.Contracts;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Presentation;
using DataTrace.Security;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// 折线图组件的接线。抽稀算法本身在 <see cref="ChartUtil.SampleEnvelope"/> 有直接单测
/// （ChartUtil 在 DataTrace.Presentation，DataTrace.Tests 直接引用该工程），这里只守住一件事：
/// 组件确实把真实极值显示出来了，而不是抽稀之后的近似值。
/// </summary>
public class LineChartTests
{
    private static IRenderedComponent<LineChart> Render(float[] values, int maxPoints)
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);

        return ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[] { new LineSeries { Name = "压力", Values = values } })
            .Add(p => p.MaxPoints, maxPoints)
            .Add(p => p.ShowLegend, true));
    }

    private static void SetupJs(TestContext ctx)
    {
        var module = ctx.JSInterop.SetupModule(LineChart.ModulePath);
        module.SetupVoid("update", _ => true);
        module.SetupVoid("dispose", _ => true);
    }

    [Fact]
    public void LegendShowsTrueExtremesEvenWhenTheSpikeFallsBetweenSamples()
    {
        // 尖峰在 517：等间隔取点命不中它。旧实现在这里会显示 "10.0 ~ 10.0"。
        var values = Enumerable.Repeat(10f, 1000).ToArray();
        values[517] = 999f;

        var legend = Render(values, 20).Find(".dt-legend").TextContent;

        Assert.Contains("10.0 ~ 999", legend);
    }

    [Fact]
    public void LegendOfAShortSeriesIsPassedThroughUnchanged()
    {
        var legend = Render(new[] { 3f, 1f, 4f, 1f, 5f }, 20).Find(".dt-legend").TextContent;

        Assert.Contains("1.0 ~ 5.0", legend);
    }

    [Fact]
    public void AxisChartRendersAnAccessibleEChartsContainer()
    {
        var cut = Render(new[] { 3f, 1f, 4f }, 20);

        var chart = cut.Find("div.dt-chart");
        Assert.Equal("img", chart.GetAttribute("role"));
        Assert.Contains("X 折线图：压力", chart.GetAttribute("aria-label"));
        Assert.Empty(cut.FindAll("svg.dt-chart"));
        Assert.Contains("展开数值表", cut.Markup);
        Assert.Empty(cut.FindAll("table[aria-label='图表采样点数值表']"));
    }

    [Fact]
    public void Expanded_data_table_provides_keyboard_accessible_sample_values()
    {
        var cut = Render(new[] { 3f, 1f, 4f }, 20);

        cut.Find("button[aria-controls]").Click();

        var table = cut.Find("table[aria-label='图表采样点数值表']");
        Assert.Contains("原始点序号", table.TextContent);
        Assert.Contains("1.0", table.TextContent);
        Assert.Contains("4.0", table.TextContent);
        Assert.Equal("true", cut.Find("button[aria-controls]").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void Uses_only_supplied_timestamps_in_the_data_table_and_announces_time_axis()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[]
            {
                new LineSeries
                {
                    Name = "压力",
                    Values = [10f, 20f],
                    TimeValues = [new DateTime(2026, 10, 11, 8, 0, 0), new DateTime(2026, 10, 11, 8, 1, 0)]
                }
            })
            .Add(p => p.SeriesAxisName, "时间"));

        cut.Find("button[aria-controls]").Click();

        Assert.Contains("横轴使用实际采集时间", cut.Markup);
        Assert.Contains("2026-10-11 08:00:00.000", cut.Find("table").TextContent);
        Assert.Contains("2026-10-11 08:01:00.000", cut.Find("table").TextContent);
    }

    [Fact]
    public void Discrete_series_is_identified_as_an_event_step_chart()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[]
            {
                new LineSeries { Name = "结果码", Values = [0f, 1f, 1f], IsDiscrete = true }
            }));

        Assert.Contains("X 离散状态阶梯图：结果码", cut.Find("div.dt-chart").GetAttribute("aria-label"));
        Assert.Contains("离散状态以阶梯线表示", cut.Markup);
    }

    [Fact]
    public void SparklineUsesTheSameEChartsContainerWithoutTheLegend()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[] { new LineSeries { Name = "压力", Values = new[] { 1f, 2f } } })
            .Add(p => p.ShowAxis, false)
            .Add(p => p.ShowLegend, false)
            .Add(p => p.ShowPoints, false));

        Assert.Single(cut.FindAll("div.dt-chart"));
        Assert.Empty(cut.FindAll(".dt-legend"));
        Assert.Empty(cut.FindAll("button[aria-controls]"));
    }

    [Fact]
    public void Loading_state_shows_progress_without_empty_placeholder()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, Array.Empty<LineSeries>())
            .Add(p => p.Loading, true));

        var state = cut.Find(".dt-chart-state--loading");
        Assert.Contains("加载中", state.TextContent);
        Assert.DoesNotContain("暂无曲线数据", cut.Markup);
        Assert.Equal("true", cut.Find(".dt-chart-box").GetAttribute("aria-busy"));
        Assert.Contains("加载中", cut.Find("div.dt-chart").GetAttribute("aria-label"));
    }

    [Fact]
    public void Stale_state_keeps_chart_but_marks_it_as_stale()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[] { new LineSeries { Name = "压力", Values = new[] { 1f, 2f, 3f } } })
            .Add(p => p.Stale, true));

        var state = cut.Find(".dt-chart-state--stale");
        Assert.Contains("数据已过期", state.TextContent);
        Assert.Contains("dt-chart--stale", cut.Find("div.dt-chart").GetAttribute("class"));
        Assert.Contains("数据已过期", cut.Find("div.dt-chart").GetAttribute("aria-label"));
    }

    [Fact]
    public void Abnormal_values_are_flagged_and_skipped_in_table_and_tooltip()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[]
            {
                new LineSeries { Name = "压力", Values = new[] { 1f, float.NaN, 3f } }
            })
            .Add(p => p.MaxPoints, 20));

        var alert = cut.Find(".dt-chart-state--abnormal");
        Assert.Contains("数据异常", alert.TextContent);
        Assert.Contains("1 个数据点异常", alert.TextContent);
        Assert.Contains("1.0 ~ 3.0", cut.Find(".dt-legend").TextContent);
        Assert.Contains("dt-chart--abnormal", cut.Find("div.dt-chart").GetAttribute("class"));

        cut.Find("button[aria-controls]").Click();
        var table = cut.Find("table[aria-label='图表采样点数值表']");
        Assert.Contains("数据异常（非有限数值）", table.TextContent);
    }

    [Fact]
    public void Explicit_data_issue_is_surfaced_in_abnormal_state()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[] { new LineSeries { Name = "压力", Values = new[] { 1f, 2f } } })
            .Add(p => p.DataIssue, "曲线文件解析失败"));

        Assert.Contains("曲线文件解析失败", cut.Find(".dt-chart-state--abnormal").TextContent);
    }

    [Fact]
    public void Unit_is_shown_in_legend_aria_label_and_data_table()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[]
            {
                new LineSeries { Name = "压力", Unit = "MPa", Values = new[] { 1f, 2f } }
            }));

        Assert.Contains("压力（MPa）", cut.Find(".dt-legend").TextContent);
        Assert.Contains("单位：MPa", cut.Find("div.dt-chart").GetAttribute("aria-label"));

        cut.Find("button[aria-controls]").Click();
        Assert.Contains("1.0 MPa", cut.Find("table[aria-label='图表采样点数值表']").TextContent);
    }

    [Fact]
    public void Guidance_and_keyboard_shortcuts_cover_touch_drag_and_extended_keys()
    {
        var cut = Render(new[] { 1f, 2f, 3f }, 20);

        var chart = cut.Find("div.dt-chart");
        Assert.Contains("Home", chart.GetAttribute("aria-keyshortcuts"));
        Assert.Contains("End", chart.GetAttribute("aria-keyshortcuts"));
        Assert.NotNull(chart.GetAttribute("aria-describedby"));
        Assert.Contains("触屏", cut.Markup);
        Assert.Contains("+ / -", cut.Markup);
    }

    [Fact]
    public void ShowDataTable_false_hides_the_table_toggle()
    {
        var ctx = new TestContext();
        ctx.Services.AddMudServices();
        SetupJs(ctx);
        var cut = ctx.Render<LineChart>(parameters => parameters
            .Add(p => p.Series, new[] { new LineSeries { Name = "压力", Values = new[] { 1f, 2f } } })
            .Add(p => p.ShowDataTable, false));

        Assert.Empty(cut.FindAll("button[aria-controls]"));
    }
}
