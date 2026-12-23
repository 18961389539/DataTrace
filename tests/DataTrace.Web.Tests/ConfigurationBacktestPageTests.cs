using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

/// <summary>配置历史回测页面：条件区渲染、快速调整并运行回测、指标展示与报告导出。</summary>
public sealed class ConfigurationBacktestPageTests : WebTestBase
{
    private sealed class FakeBacktestService : IConfigurationBacktestService
    {
        public ConfigurationBacktestRequest? LastRequest { get; private set; }

        public ConfigurationBacktestResult Result { get; set; } = new();

        public Task<ConfigurationBacktestResult> RunAsync(
            ConfigurationBacktestRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(Result);
        }
    }

    [Fact]
    public async Task Quick_override_runs_backtest_and_exports_csv_detail()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Version = 3,
            Stations =
            [
                new Station
                {
                    Id = 1,
                    Code = "OP10",
                    Name = "压装",
                    Enabled = true,
                    Tags =
                    [
                        new TagDefinition
                        {
                            Id = 11,
                            StationId = 1,
                            Name = "压力",
                            Enabled = true,
                            Source = TagDataSource.Plc,
                            EvaluationMode = TagEvaluationMode.NumericRange,
                            Purpose = TagPurpose.QualityMeasurement,
                            DataType = PlcDataType.Float,
                            LowerLimit = 0,
                            UpperLimit = 20,
                            Scale = 1,
                            Offset = 0
                        }
                    ]
                }
            ]
        };
        var fake = new FakeBacktestService
        {
            Result = new ConfigurationBacktestResult
            {
                BaseVersion = 3,
                CandidateVersion = 3,
                GeneratedAt = new DateTime(2026, 11, 20, 10, 0, 0),
                From = new DateTime(2026, 10, 22),
                To = new DateTime(2026, 11, 20),
                FilterSummary = "时间 2026-10-22 00:00 ~ 2026-11-20 00:00；全部工站；全部型号；全部工单",
                RecordsUsingBaseSnapshot = 10000,
                Metrics = new ConfigurationBacktestMetrics
                {
                    SampleCount = 10000,
                    EvaluatedCount = 10000,
                    OriginalPassCount = 9850,
                    OriginalFailCount = 150,
                    NewPassCount = 9620,
                    NewFailCount = 380,
                    OriginalPassRate = 0.985,
                    NewPassRate = 0.962,
                    NewDefects = 230,
                    VerdictChangedCount = 230,
                    VerdictChangedRate = 0.023,
                    OriginalConsistencyRate = 1
                },
                Changes =
                [
                    new ConfigurationBacktestChange(
                        "Limits", "上下限修改", "Modified", "Tag", "tag:11:UpperLimit", "OP10/压力",
                        "UpperLimit", "上限", "20", "19", true)
                ],
                ChangedRecords =
                [
                    new ConfigurationBacktestRecordResult(
                        "202611", 101, "SN-001", "P-001", 1, "OP10", "R-A", 5, "WO-001",
                        new DateTime(2026, 11, 10, 8, 0, 0), 2, Judgement.Ng,
                        ConfigurationBacktestVerdict.Ok, ConfigurationBacktestVerdict.Ng,
                        ConfigurationBacktestOutcome.OkToNg, true, "压力：合格→不合格（新限值：0 ~ 19）",
                        true, null, null, [], [], [], [])
                ]
            }
        };
        Context.Services.AddSingleton<IConfigurationBacktestService>(fake);
        RenderPopoverHost();

        var cut = Context.Render<ConfigurationBacktest>();
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("回测条件", cut.Markup);
            Assert.Contains("只读回测 · 不修改历史数据", cut.Markup);
            Assert.Contains("支持：上下限修改、倍率和偏移修改、标定曲线修改、状态码映射修改、型号配方修改、曲线判据修改、计算点位表达式修改", cut.Markup);
        });

        var parameterSelect = cut.FindComponents<MudSelect<string>>()
            .Single(c => c.Markup.Contains("要调整的配置参数", StringComparison.Ordinal));
        await parameterSelect.InvokeAsync(() =>
            parameterSelect.Instance.ValueChanged.InvokeAsync("tag:11:UpperLimit"));
        cut.WaitForAssertion(() => Assert.Contains("类别：上下限", cut.Markup));

        InputForLabel(cut, "调整后的新值").Change("19");
        ClickButton(cut, "添加调整");
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("OP10/压力 · 规格上限", cut.Markup);
            Assert.Contains("20", cut.Markup);
            Assert.Contains("19", cut.Markup);
        });

        ClickButton(cut, "开始回测");
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("回测结果", cut.Markup);
            Assert.Contains("98.5%", cut.Markup);
            Assert.Contains("96.2%", cut.Markup);
            Assert.Contains("230", cut.Markup);
            Assert.Contains("2.3%", cut.Markup);
            Assert.Contains("SN-001", cut.Markup);
            Assert.Contains("导出 HTML 报告", cut.Markup);
            Assert.Contains("导出 CSV 明细", cut.Markup);
        });

        var request = Assert.IsType<ConfigurationBacktestRequest>(fake.LastRequest);
        Assert.Null(request.Overrides);
        Assert.NotNull(request.CandidateSnapshot);
        var candidateTag = request.CandidateSnapshot!.Stations.Single(s => s.Id == 1).Tags.Single(t => t.Id == 11);
        Assert.Equal(19, candidateTag.UpperLimit);
        // 回测只改候选快照，原快照保持不变。
        Assert.Equal(20, Config.Snapshot.Stations.Single(s => s.Id == 1).Tags.Single(t => t.Id == 11).UpperLimit);

        ClickButton(cut, "导出 CSV 明细");
        cut.WaitForAssertion(() =>
            Assert.Contains(Context.JSInterop.Invocations, i => i.Identifier == "dtDownload"));
        var download = Context.JSInterop.Invocations.Single(i => i.Identifier == "dtDownload");
        Assert.EndsWith(".csv", download.Arguments[0]?.ToString());
        Assert.StartsWith("text/csv", download.Arguments[2]?.ToString());
        Assert.Contains("判定变化比例", System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(download.Arguments[1]?.ToString() ?? "")));
    }
}
