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

public sealed class DefectCauseAnalysisPageTests : WebTestBase
{
    private readonly Mock<IDefectCauseAnalysisService> _analysis = new();

    public DefectCauseAnalysisPageTests()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station { Id = 10, Code = "ST010", Name = "上料", Sequence = 1, Enabled = true },
                new Station { Id = 30, Code = "ST030", Name = "压装工站", Sequence = 2, Enabled = true }
            ],
            Recipes =
            [
                new Recipe { Id = 1, Code = "A01", Name = "电机控制器", Enabled = true },
                new Recipe { Id = 2, Code = "A02", Name = "旧型号", Enabled = false }
            ]
        };
    }

    [Fact]
    public void Page_renders_summary_findings_sample_sizes_raw_links_and_verified_root_causes()
    {
        DefectCauseAnalysisRequest? captured = null;
        _analysis.Setup(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DefectCauseAnalysisRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(BuildReport());
        Context.Services.AddSingleton(_analysis.Object);
        RenderPopoverHost();

        var cut = Context.Render<DefectCauseAnalysis>();
        cut.WaitForAssertion(() => Assert.Contains("自动分析摘要", cut.Markup));

        Assert.NotNull(captured);
        Assert.Equal(30, (captured!.To - captured.From).TotalDays, 3);
        Assert.Null(captured.StationCode);
        Assert.Null(captured.RecipeCode);
        _analysis.Verify(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()), Times.Once);

        Assert.Contains("不等同于已验证根因", cut.Find("[data-testid=defect-association-notice]").TextContent);
        Assert.Contains("对照组 = 同一分析窗口内除当前组以外的其余判定记录", cut.Find("[data-testid=defect-baseline-note]").TextContent);
        Assert.Contains("本次不良主要集中在零部件批次 B024 和 ST030 压装设备", cut.Find("[data-testid=defect-summary-text]").TextContent);
        Assert.Contains("建议优先核对批次 B024", cut.Find("[data-testid=defect-summary]").TextContent);
        Assert.Contains("样本 800 条", cut.Find("[data-testid=defect-sample-chip]").TextContent);
        Assert.Contains("不良 22 条", cut.Find("[data-testid=defect-rate-chip]").TextContent);
        Assert.Contains("高优先级 2", cut.Find("[data-testid=defect-high-chip]").TextContent);

        var rows = cut.FindAll("[data-testid=defect-finding-row]");
        Assert.Equal(4, rows.Count);
        Assert.Equal(["High", "High", "Medium", "Low"], rows.Select(row => row.GetAttribute("data-priority") ?? "").ToArray());

        var batchRow = rows.Single(row => row.GetAttribute("data-dimension") == nameof(DefectAnalysisDimension.ComponentBatch));
        Assert.Contains("高", batchRow.QuerySelector("[data-testid=finding-priority]")!.TextContent);
        Assert.Contains("零部件批次", batchRow.TextContent);
        Assert.Contains("B024", batchRow.TextContent);
        Assert.Contains("12.5%", batchRow.TextContent);
        Assert.Contains("1.7%", batchRow.TextContent);
        Assert.Contains("10/80", batchRow.TextContent);
        Assert.Contains("12/720", batchRow.TextContent);
        Assert.Contains("80 / 720", batchRow.TextContent);
        Assert.Contains("统计关联（待验证）", batchRow.TextContent);
        Assert.Contains("核对批次 B024 的来料尺寸", batchRow.TextContent);
        var links = batchRow.QuerySelectorAll("[data-testid=raw-record-link]");
        Assert.Equal(4, links.Length);
        Assert.Equal("/query/202701/1001", links[0].GetAttribute("href"));
        Assert.Contains("等 5 条不良原始记录", batchRow.TextContent);

        var equipmentRow = rows.Single(row => row.GetAttribute("data-dimension") == nameof(DefectAnalysisDimension.TestEquipment));
        Assert.Contains("ST030 压装设备", equipmentRow.TextContent);
        Assert.Contains("9.3%", equipmentRow.TextContent);
        Assert.Contains("1.8%", equipmentRow.TextContent);

        var shiftRow = rows.Single(row => row.GetAttribute("data-dimension") == nameof(DefectAnalysisDimension.Shift));
        Assert.Contains("中", shiftRow.QuerySelector("[data-testid=finding-priority]")!.TextContent);
        Assert.Contains("夜班", shiftRow.TextContent);

        var modelRow = rows.Single(row => row.GetAttribute("data-dimension") == nameof(DefectAnalysisDimension.ProductModel));
        Assert.Contains("低", modelRow.QuerySelector("[data-testid=finding-priority]")!.TextContent);
        Assert.Contains("2.6%", modelRow.TextContent);
        Assert.Contains("2.3%", modelRow.TextContent);

        var coverage = cut.FindAll("[data-dimension][data-coverage-status]");
        Assert.Equal(11, coverage.Count);
        Assert.All(coverage, item => Assert.Equal("已分析", item.GetAttribute("data-coverage-status")));

        var rootRows = cut.FindAll("[data-testid=verified-root-cause-row]");
        var rootRow = Assert.Single(rootRows);
        Assert.Contains("QI-2027-001", rootRow.TextContent);
        Assert.Contains("/quality/incidents/7", rootRow.QuerySelector("a")!.GetAttribute("href"));
        Assert.Contains("压力传感器零点漂移", rootRow.TextContent);
        Assert.Contains("连续 3 批验证合格", rootRow.TextContent);
        Assert.Empty(cut.FindAll("[data-testid=no-verified-root-causes]"));

        ClickButton(cut, "开始分析");
        cut.WaitForAssertion(() =>
            _analysis.Verify(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2)));
    }

    [Fact]
    public async Task Page_passes_selected_window_station_and_recipe_filters_to_service()
    {
        var requests = new List<DefectCauseAnalysisRequest>();
        _analysis.Setup(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DefectCauseAnalysisRequest, CancellationToken>((request, _) => requests.Add(request))
            .ReturnsAsync(BuildReport());
        Context.Services.AddSingleton(_analysis.Object);
        RenderPopoverHost();

        var cut = Context.Render<DefectCauseAnalysis>();
        cut.WaitForAssertion(() => Assert.Single(requests));
        Assert.Equal(30, (requests[0].To - requests[0].From).TotalDays, 3);

        var windowSelect = cut.FindComponents<MudSelect<int>>()
            .Single(component => component.Markup.Contains("分析窗口", StringComparison.Ordinal));
        await windowSelect.InvokeAsync(() => windowSelect.Instance.ValueChanged.InvokeAsync(7));
        var stringSelects = cut.FindComponents<MudSelect<string>>();
        Assert.Equal(2, stringSelects.Count);
        var stationSelect = stringSelects[0];
        await stationSelect.InvokeAsync(() => stationSelect.Instance.ValueChanged.InvokeAsync("ST030"));
        var recipeSelect = stringSelects[1];
        await recipeSelect.InvokeAsync(() => recipeSelect.Instance.ValueChanged.InvokeAsync("A01"));
        cut.Render();

        ClickButton(cut, "开始分析");
        cut.WaitForAssertion(() => Assert.Equal(2, requests.Count));
        var filtered = requests[^1];
        Assert.Equal(7, (filtered.To - filtered.From).TotalDays, 3);
        Assert.Equal("ST030", filtered.StationCode);
        Assert.Equal("A01", filtered.RecipeCode);
    }

    [Fact]
    public void Page_shows_empty_findings_coverage_gaps_warnings_and_absent_verified_roots()
    {
        var report = new DefectCauseAnalysisReport
        {
            GeneratedAt = DateTime.Now,
            From = DateTime.Now.AddDays(-7),
            To = DateTime.Now,
            SampleSize = 12,
            DefectCount = 0,
            DefectRate = 0,
            Summary = "分析窗口内共 12 条判定记录，未发现不良（0.0%）；无需按不良聚集排查。",
            DimensionCoverage = Enum.GetValues<DefectAnalysisDimension>()
                .Select((dimension, index) => new DefectDimensionCoverage(
                    dimension,
                    dimension.Name(),
                    index == 0 ? 12 : 0,
                    index == 0 ? 1 : 0,
                    0,
                    index == 0 ? "无对照" : "无可用数据",
                    index == 0 ? "仅 1 个分组" : dimension.NoDataHint()))
                .ToList(),
            Warnings = ["分析读取的记录数达到上限（30000 条），结果可能不完整。"]
        };
        _analysis.Setup(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(report);
        Context.Services.AddSingleton(_analysis.Object);
        RenderPopoverHost();

        var cut = Context.Render<DefectCauseAnalysis>();
        cut.WaitForAssertion(() => Assert.Contains("自动分析摘要", cut.Markup));

        Assert.NotNull(cut.Find("[data-testid=defect-no-findings]"));
        Assert.Empty(cut.FindAll("[data-testid=defect-findings]"));
        Assert.Contains("达到上限", cut.Find("[data-testid=defect-warnings]").TextContent);
        Assert.Contains("12 条", cut.Find("[data-testid=defect-overview]").TextContent);
        Assert.NotNull(cut.Find("[data-testid=no-verified-root-causes]"));
        Assert.Empty(cut.FindAll("[data-testid=verified-root-cause-row]"));
        Assert.Equal(11, cut.FindAll("[data-dimension][data-coverage-status]").Count);
        Assert.Contains(cut.FindAll("[data-dimension][data-coverage-status]"), item => item.GetAttribute("data-coverage-status") == "无可用数据");
    }

    [Fact]
    public void Page_maps_analysis_failure_to_safe_message_without_raw_exception_text()
    {
        _analysis.Setup(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLITE_ERROR: secret-column stack detail"));
        Context.Services.AddSingleton(_analysis.Object);
        RenderPopoverHost();

        var cut = Context.Render<DefectCauseAnalysis>();
        cut.WaitForAssertion(() => Assert.Contains("分析失败", cut.Markup));

        var error = cut.Find("[data-testid=defect-error]").TextContent;
        Assert.Contains("分析失败", error);
        Assert.DoesNotContain("SQLITE_ERROR", error);
        Assert.DoesNotContain("secret-column", error);
        Assert.NotNull(cut.Find("[data-testid=defect-error]").QuerySelector("button"));
    }

    private static DefectCauseAnalysisReport BuildReport()
    {
        var links = Enumerable.Range(0, 5)
            .Select(index => new DefectRawRecordLink(
                "202701", 1001 + index, $"P-00{index + 1}", "ST030", new DateTime(2027, 1, 10, 8, index, 0), Judgement.Ng))
            .ToList();
        return new DefectCauseAnalysisReport
        {
            GeneratedAt = new DateTime(2027, 1, 11, 9, 0, 0),
            From = new DateTime(2027, 1, 1),
            To = new DateTime(2027, 1, 11),
            PriorFrom = new DateTime(2026, 12, 22),
            PriorTo = new DateTime(2027, 1, 1),
            SampleSize = 800,
            DefectCount = 22,
            DefectRate = 22d / 800,
            PriorSampleSize = 780,
            PriorDefectCount = 16,
            PriorDefectRate = 16d / 780,
            Summary = "分析窗口共 800 条判定记录，不良 22 条（2.8%）。本次不良主要集中在零部件批次 B024 和 ST030 压装设备。建议优先核对批次 B024 的来料尺寸与来料检验记录。",
            RecommendedActions =
            [
                "核对批次 B024 的来料尺寸与来料检验记录，并评估在制品隔离与追溯范围",
                "复核 ST030 压装设备的校准状态、点检记录与近期维修/参数变更"
            ],
            DimensionCoverage = Enum.GetValues<DefectAnalysisDimension>()
                .Select(dimension => new DefectDimensionCoverage(dimension, dimension.Name(), 800, 2, 0, "已分析", "2 个分组，覆盖 800/800 条样本"))
                .ToList(),
            Findings =
            [
                new DefectFinding
                {
                    Id = "ComponentBatch:batch:B024",
                    Dimension = DefectAnalysisDimension.ComponentBatch,
                    DimensionName = "零部件批次",
                    GroupValue = "batch:B024",
                    GroupLabel = "B024",
                    SampleSize = 80,
                    DefectCount = 10,
                    CurrentRate = 0.125,
                    ControlSampleSize = 720,
                    ControlDefectCount = 12,
                    ControlRate = 12d / 720,
                    AbsoluteDelta = 0.125 - 12d / 720,
                    RateRatio = 7.5,
                    ZScore = 5.2,
                    Priority = DefectRiskPriority.High,
                    PriorityRationale = "当前组不良率 12.5%（10/80）显著高于同期其余样本；属于统计关联，尚不能证明因果关系。",
                    SuggestedAction = "核对批次 B024 的来料尺寸与来料检验记录，并评估在制品隔离与追溯范围",
                    PriorSampleSize = 75,
                    PriorDefectCount = 2,
                    PriorRate = 2d / 75,
                    RawRecords = links
                },
                new DefectFinding
                {
                    Id = "TestEquipment:equipment:EQ-01",
                    Dimension = DefectAnalysisDimension.TestEquipment,
                    DimensionName = "测试设备",
                    GroupValue = "equipment:EQ-01",
                    GroupLabel = "ST030 压装设备",
                    SampleSize = 130,
                    DefectCount = 12,
                    CurrentRate = 0.093,
                    ControlSampleSize = 670,
                    ControlDefectCount = 12,
                    ControlRate = 0.018,
                    AbsoluteDelta = 0.075,
                    RateRatio = 5.2,
                    ZScore = 4.4,
                    Priority = DefectRiskPriority.High,
                    PriorityRationale = "当前组不良率 9.3%（12/130）高于同期其余样本；属于统计关联。",
                    SuggestedAction = "复核 ST030 压装设备的校准状态、点检记录与近期维修/参数变更",
                    RawRecords = links.Take(1).ToList()
                },
                new DefectFinding
                {
                    Id = "Shift:shift:night",
                    Dimension = DefectAnalysisDimension.Shift,
                    DimensionName = "班次",
                    GroupValue = "shift:night",
                    GroupLabel = "夜班",
                    SampleSize = 100,
                    DefectCount = 4,
                    CurrentRate = 0.032,
                    ControlSampleSize = 700,
                    ControlDefectCount = 15,
                    ControlRate = 0.021,
                    AbsoluteDelta = 0.011,
                    RateRatio = 1.5,
                    ZScore = 1.3,
                    Priority = DefectRiskPriority.Medium,
                    PriorityRationale = "当前组不良率 3.2%（4/100）高于同期其余样本；属于统计关联。",
                    SuggestedAction = "对比班次 夜班 的人员、交接班与设备运行状态",
                    RawRecords = links.Take(1).ToList()
                },
                new DefectFinding
                {
                    Id = "ProductModel:recipe:A01",
                    Dimension = DefectAnalysisDimension.ProductModel,
                    DimensionName = "产品型号",
                    GroupValue = "recipe:A01",
                    GroupLabel = "A01",
                    SampleSize = 200,
                    DefectCount = 6,
                    CurrentRate = 0.026,
                    ControlSampleSize = 600,
                    ControlDefectCount = 14,
                    ControlRate = 0.023,
                    AbsoluteDelta = 0.003,
                    RateRatio = 1.13,
                    ZScore = 0.4,
                    Priority = DefectRiskPriority.Low,
                    PriorityRationale = "当前组不良率 2.6%（6/200）略高于同期其余样本；属于统计关联。",
                    SuggestedAction = "对比型号 A01 的设计限值、工艺路线与近期变更",
                    RawRecords = links.Take(1).ToList()
                }
            ],
            VerifiedRootCauses =
            [
                new VerifiedRootCauseRecord(
                    7, "QI-2027-001", "压装压力异常", "设备故障", "压力传感器零点漂移，已更换并验证",
                    "连续 3 批验证合格", new DateTime(2027, 1, 9, 16, 0, 0), "ST030", "A01", "202701", 1001)
            ]
        };
    }

    [Fact]
    public void Page_supports_url_query_table_filters_dimension_drilldown_and_reset()
    {
        var requests = new List<DefectCauseAnalysisRequest>();
        _analysis.Setup(service => service.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DefectCauseAnalysisRequest, CancellationToken>((request, _) => requests.Add(request))
            .ReturnsAsync(BuildReport());
        Context.Services.AddSingleton(_analysis.Object);
        RenderPopoverHost();

        var nav = Context.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("/quality/defect-analysis?days=14&station=ST030&recipe=A01");

        var cut = Context.Render<DefectCauseAnalysis>();
        cut.WaitForAssertion(() => Assert.Single(requests));
        Assert.Equal(14, (requests[0].To - requests[0].From).TotalDays, 3);
        Assert.Equal("ST030", requests[0].StationCode);
        Assert.Equal("A01", requests[0].RecipeCode);

        // 高优先级线索提供发起质量异常入口
        Assert.Contains("发起质量异常", cut.Markup);
        // 包含停用型号选项
        Assert.Contains(cut.FindComponents<MudSelectItem<string>>(), item => item.Instance.Value == "A02");

        // 点击维度覆盖按钮筛选下方线索表
        cut.Find("[data-dimension='Shift'][data-coverage-status]").Click();
        cut.WaitForAssertion(() =>
        {
            var rows = cut.FindAll("[data-testid=defect-finding-row]");
            Assert.Single(rows);
            Assert.Equal("Shift", rows[0].GetAttribute("data-dimension"));
        });

        // 重置恢复默认 30 天并清空筛选
        ClickButton(cut, "重置");
        cut.WaitForAssertion(() => Assert.Equal(2, requests.Count));
        Assert.Equal(30, (requests[1].To - requests[1].From).TotalDays, 3);
        Assert.Null(requests[1].StationCode);
        Assert.Null(requests[1].RecipeCode);
    }
}
