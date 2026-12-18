using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Components;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Components.Reports;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>8.6 曲线与报表：单位/采样频率/时间范围、原始曲线预览导出与报表采样间隔。</summary>
public class CurveReportEnhancementTests : WebTestBase
{
    private readonly Mock<ICurveTemplateService> _templates = new();
    private readonly Mock<ICurveBaselineCache> _cache = new();

    public CurveReportEnhancementTests()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 10,
                    Code = "ST010",
                    Name = "压装",
                    Curves =
                    [
                        new CurveDefinition
                        {
                            Id = 3,
                            StationId = 10,
                            Code = "ST010_PD",
                            Name = "位移压力曲线",
                            Series = [new CurveSeries { Name = "压力", Role = SeriesRole.Y }]
                        }
                    ]
                }
            ]
        };
        _cache.SetupGet(c => c.Current).Returns((CurveBaselineSnapshot?)null);
    }

    private static CurveBaselineReport Report(IReadOnlyList<CurveTemplateScore>? recent = null) => new()
    {
        CurveDefinitionId = 3,
        CurveCode = "ST010_PD",
        CurveName = "位移压力曲线",
        SeriesName = "压力",
        Unit = "mm",
        CurvePointCount = 501,
        FirstSampleTime = new DateTime(2026, 1, 10, 8, 0, 0),
        LastSampleTime = new DateTime(2026, 1, 10, 8, 5, 0),
        SampleIntervalMs = 2,
        SamplingFrequencyHz = 500,
        Recent = recent ?? [],
        Template = CurveTemplateBuilder.Build([]),
        Shadow = new CurveShadowComparison()
    };

    private IRenderedComponent<CurveBaseline> RenderBaseline()
    {
        Context.Services.AddSingleton(_templates.Object);
        Context.Services.AddSingleton(_cache.Object);
        Context.Render<MudBlazor.MudPopoverProvider>();
        return Context.Render<CurveBaseline>();
    }

    [Fact]
    public void Baseline_shows_unit_sampling_frequency_and_sample_time_range()
    {
        _templates
            .Setup(s => s.GetBaselineAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Report());

        var cut = RenderBaseline();
        cut.WaitForAssertion(() => Assert.Contains("采样频率：500 Hz（间隔 2 ms）", cut.Markup));

        Assert.Contains("单位：mm", cut.Markup);
        Assert.Contains("时间范围：2026-01-10 08:00:00 ~ 08:05:00", cut.Markup);
        Assert.Contains("每条波形 501 点", cut.Markup);
    }

    [Fact]
    public async Task Selecting_recent_sample_loads_preview_with_metadata_and_exports_single_series()
    {
        UseRole(AppRoles.Administrator);
        var report = Report(
        [
            new CurveTemplateScore
            {
                CurveRecordId = 101,
                Time = new DateTime(2026, 1, 10, 8, 3, 0),
                PalletCode = "P001",
                ActualJudgement = Judgement.Ok,
                Verdict = CurveTemplateVerdict.Normal,
                CurveFileRelativePath = "2026/01/c.png",
                CurveFileCrc32 = 123,
                DurationMs = 1000,
                PointCount = 501
            }
        ]);
        _templates
            .Setup(s => s.GetBaselineAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(report);
        CurveFiles
            .Setup(store => store.ReadAsync("2026/01/c.png", 123u, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CurvePayload
            {
                PointCount = 3,
                Series =
                [
                    new CurveSeriesPayload
                    {
                        Name = "压力",
                        Role = SeriesRole.Y,
                        Values = [10f, 20f, 15f]
                    }
                ]
            });

        var cut = RenderBaseline();
        cut.WaitForState(() => cut.Markup.Contains("P001"));

        var row = cut.FindAll("tr").Single(tr => tr.TextContent.Contains("P001"));
        row.Click();
        cut.WaitForState(() => cut.Markup.Contains("P001 的原始曲线"));
        cut.WaitForState(() => cut.Markup.Contains("导出数据"));

        Assert.Contains("采样频率 500 Hz（间隔 2 ms）", cut.Markup);
        Assert.Contains("单位 mm", cut.Markup);
        Assert.Contains("时间范围 2026-01-10 08:03:00", cut.Markup);
        Assert.Contains("每条波形 501 点", cut.Markup);

        ClickButton(cut, "导出数据");
        Audit.Verify(
            a => a.WriteAsync(
                "admin", "Export", "CurveDefinition", "baseline/101", null,
                It.Is<string>(s => s.Contains("series=压力") && s.Contains("points=3") && s.Contains("单位=mm")),
                It.IsAny<CancellationToken>(),
                "Success", "Blazor Server UI", null, null),
            Times.Once);
        Assert.Contains("已导出 3 个采样点", Toast.LastMessage);
    }

    [Fact]
    public void Single_series_export_is_available_when_explicitly_allowed()
    {
        UseRole(AppRoles.Administrator);
        var cut = Context.Render<CurveChart>(parameters => parameters
            .Add(p => p.Payload, new CurvePayload
            {
                PointCount = 2,
                Series = [new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [10f, 20f] }]
            })
            .Add(p => p.AllowSingleSeriesExport, true)
            .Add(p => p.Unit, "MPa")
            .Add(p => p.AuditKey, "baseline/1"));

        ClickButton(cut, "导出数据");

        Audit.Verify(
            a => a.WriteAsync(
                "admin", "Export", "CurveDefinition", "baseline/1", null,
                It.Is<string>(s => s.Contains("series=压力") && s.Contains("points=2")),
                It.IsAny<CancellationToken>(),
                "Success", "Blazor Server UI", null, null),
            Times.Once);
        Assert.Contains("已导出 2 个采样点", Toast.LastMessage);
    }

    [Fact]
    public void Trend_panel_shows_unit_and_median_sampling_interval()
    {
        var tag = new TagDefinition { Id = 1, Name = "压力", Unit = "MPa", DataType = PlcDataType.Float };
        var start = new DateTime(2026, 1, 10, 8, 0, 0);
        var points = new List<TrendPoint>
        {
            new() { Time = start, Value = 10 },
            new() { Time = start.AddSeconds(2), Value = 11 },
            new() { Time = start.AddSeconds(4), Value = 12 }
        };
        Context.Render<MudBlazor.MudPopoverProvider>();
        var cut = Context.Render<ReportsTrendPanel>(parameters => parameters
            .Add(p => p.Tags, [tag])
            .Add(p => p.TagId, 1)
            .Add(p => p.Points, points)
            .Add(p => p.Series, []));

        Assert.Contains("单位 MPa", cut.Markup);
        Assert.Contains("采样间隔中位 2 s（约 0.5 Hz）", cut.Markup);
    }
}
