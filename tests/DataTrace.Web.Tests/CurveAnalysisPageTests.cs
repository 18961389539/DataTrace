using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>曲线分析页面：叠加图、OK/NG 对比、可拖动判定窗口、测量、缩放、特征、分段、聚类与批量重新判定。</summary>
public class CurveAnalysisPageTests : WebTestBase
{
    private static readonly double[] Baseline = [0, 2, 4, 6, 8, 10, 8, 6, 4, 2, 0];
    private static readonly double[] Spike = [0, 2, 4, 6, 30, 10, 8, 6, 4, 2, 0];
    private readonly Mock<ICurveAnalysisService> _analysis = new();
    private readonly List<CurveAnalysisQuery> _queries = [];

    private static CurveAnalysisSampleInput Input(long id, string pallet, Judgement judgement, double[] values)
        => new()
        {
            CurveRecordId = id,
            Time = new DateTime(2026, 12, 20, 9, 0, 0).AddMinutes(-id),
            PalletCode = pallet,
            RecipeCode = "R1",
            ActualJudgement = judgement,
            DurationMs = 1000,
            X = CurveAnalysisMath.Range(values.Length),
            Y = values
        };

    private CurveAnalysisReport BuildReport()
    {
        var context = new CurveAnalysisContext
        {
            CurveDefinitionId = 100,
            CurveCode = "CURVE_PRESS",
            CurveName = "压装力曲线",
            StationCode = "ST010",
            StationName = "压装工站",
            SeriesName = "压力",
            SeriesRole = SeriesRole.Y,
            Unit = "N",
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2026, 12, 20),
            RecipeCode = "R1",
            GeneratedAt = new DateTime(2026, 12, 20, 10, 0, 0)
        };
        var inputs = new List<CurveAnalysisSampleInput>
        {
            Input(1, "P-OK1", Judgement.Ok, Baseline),
            Input(2, "P-OK2", Judgement.Ok, Baseline.Select(v => v + 0.1).ToArray()),
            Input(3, "P-NG-SPIKE", Judgement.Ng, Spike),
            Input(4, "P-NG-NORMAL", Judgement.Ng, Baseline.Select(v => v * 1.01).ToArray())
        };
        return CurveAnalysisEngine.Analyze(context, inputs, new CurveAnalysisOptions
        {
            TolerancePercent = 10,
            AutoAlign = false,
            SlidingWindowSize = 5,
            SlidingWindowSigma = 2,
            DerivativeSigma = 2,
            PeakRadius = 1,
            PeakProminenceRatio = 0.05,
            ClusterCount = 2
        });
    }

    private void Configure()
    {
        UseRole(AppRoles.Administrator);
        var curve = new CurveDefinition
        {
            Id = 100,
            Code = "CURVE_PRESS",
            Name = "压装力曲线",
            Enabled = true,
            PointCount = 11,
            PositionIndex = 0,
            Series = [new CurveSeries { Id = 1001, Name = "压力", Role = SeriesRole.Y, Unit = "N" }]
        };
        var station = new Station
        {
            Id = 10,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            Enabled = true,
            Curves = [curve]
        };
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations = [station],
            Recipes = [new Recipe { Id = 1, Code = "R1", Name = "型号一", Enabled = true }],
            ActiveRecipe = new Recipe { Id = 1, Code = "R1", Name = "型号一", Enabled = true }
        };

        var report = BuildReport();
        _analysis.Setup(x => x.AnalyzeAsync(It.IsAny<CurveAnalysisQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CurveAnalysisQuery query, CancellationToken _) =>
            {
                _queries.Add(query);
                return report;
            });
        _analysis.Setup(x => x.RejudgeAsync(It.IsAny<CurveAnalysisQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CurveBatchRejudgeResult
            {
                ExecutedAt = new DateTime(2026, 12, 21, 9, 30, 0),
                TolerancePercent = 10,
                Total = report.BatchRejudge.Total,
                PassCount = report.BatchRejudge.PassCount,
                FailCount = report.BatchRejudge.FailCount,
                WouldChangeCount = report.BatchRejudge.WouldChangeCount,
                OriginalOkCount = report.BatchRejudge.OriginalOkCount,
                OriginalNgCount = report.BatchRejudge.OriginalNgCount,
                Items = report.BatchRejudge.Items
            });
        Context.Services.AddSingleton(_analysis.Object);
        RenderPopoverHost();
    }

    [Fact]
    public void Curve_analysis_page_renders_sections_and_supports_interactions()
    {
        Configure();
        var cut = Context.Render<CurveAnalysis>();
        cut.WaitForAssertion(() => Assert.Contains("多产品曲线叠加与 OK / NG 对比", cut.Markup));

        foreach (var heading in new[]
                 {
                     "标准曲线自动生成",
                     "多产品曲线叠加与 OK / NG 对比",
                     "自动标记异常区段",
                     "曲线分段分析（工艺阶段独立判定）",
                     "特征值自动计算（当前样本）",
                     "历史曲线聚类（识别不同故障模式）",
                     "曲线批量重新判定"
                 })
        {
            Assert.Contains(heading, cut.Markup);
        }

        // SVG 交互图：叠加曲线、判定窗口把手、异常与标准曲线包络带。
        Assert.Contains("<polyline", cut.Markup);
        Assert.Contains("data-handle=\"start\"", cut.Markup);
        Assert.Contains("data-handle=\"end\"", cut.Markup);
        Assert.Contains("data-window=\"move\"", cut.Markup);
        Assert.Contains("标准曲线", cut.Markup);
        Assert.Contains("P-OK1", cut.Markup);
        Assert.Contains("P-NG-SPIKE", cut.Markup);

        // 切换当前样本。
        var viewButtons = cut.FindAll("button").Where(b => b.TextContent.Contains("查看")).ToList();
        Assert.True(viewButtons.Count >= 2);
        viewButtons[1].Click();
        cut.WaitForAssertion(() => Assert.Contains("当前样本 P-OK2", cut.Markup));

        // 任意位置测量：输入采样索引并点击测量。
        cut.Find("input[aria-label=\"测量采样索引\"]").Change("3");
        ClickButton(cut, "测量");
        cut.WaitForAssertion(() => Assert.Contains("索引 3", cut.Markup));

        // 局部放大与重置。
        ClickButton(cut, "放大");
        cut.WaitForAssertion(() => Assert.DoesNotContain("局部放大 0% ~ 100%", cut.Markup));
        ClickButton(cut, "重置缩放");
        cut.WaitForAssertion(() => Assert.Contains("局部放大 0% ~ 100%", cut.Markup));
        ClickButton(cut, "聚焦异常");

        // 仅 NG 过滤与显示全部。
        ClickButton(cut, "仅 NG");
        cut.WaitForAssertion(() => Assert.DoesNotContain("P-OK1（OK）", cut.Markup));
        ClickButton(cut, "显示全部");
        cut.WaitForAssertion(() => Assert.Contains("P-OK1（OK）", cut.Markup));

        // 拖动判定窗口的数字回退输入触发重新分析并传入新窗口。
        cut.Find("input[aria-label=\"判定窗口起点百分比\"]").Change("20");
        cut.WaitForAssertion(() => Assert.Contains(_queries, q => Math.Abs(q.Options.DecisionStartRatio - 0.2) < 1e-6));

        // 批量重新判定。
        var before = _queries.Count;
        ClickButton(cut, "批量重新判定");
        cut.WaitForAssertion(() => Assert.Contains("2026-12-21 09:30:00", cut.Markup));
        _analysis.Verify(x => x.RejudgeAsync(It.IsAny<CurveAnalysisQuery>(), It.IsAny<CancellationToken>()), Times.Once);

        // 重新生成标准曲线会重新分析。
        ClickButton(cut, "重新生成标准曲线");
        cut.WaitForAssertion(() => Assert.True(_queries.Count > before));
    }
}
