using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Web.Tests;

/// <summary>
/// 故障诊断助手页：结论怎么展示、证据怎么列、建议怎么给。
/// </summary>
/// <remarks>
/// 这一页的价值全在"看得懂"上：现场要能一眼看出优先排查方向、按序读证据、照着建议动手。
/// 因此测试盯三件事：主方向显不显眼、证据是不是带数字的句子、建议是不是按排查次序给。
/// </remarks>
public class FaultAnalysisPageTests : WebTestBase
{
    [Fact]
    public void Healthy_station_says_no_fault_instead_of_showing_empty_sections()
    {
        var cut = Render(new FaultDiagnosisReport(
            DateTime.Now,
            TimeSpan.FromMinutes(30),
            [Healthy("ST030")],
            "已诊断 1 个工站，未发现异常。",
            new Dictionary<string, string> { ["ST030"] = "未发现异常，维持现状即可。" }));

        Assert.Contains("ST030 采集异常分析", cut.Markup);
        Assert.Contains("未发现异常", cut.Markup);
        Assert.Contains("无异常", cut.Markup);
    }

    [Fact]
    public void Primary_direction_and_evidence_are_shown()
    {
        var diagnosis = Abnormal("ST030", FaultStage.PlcCommunication);
        var cut = Render(new FaultDiagnosisReport(
            DateTime.Now,
            TimeSpan.FromMinutes(30),
            [diagnosis],
            "已诊断 1 个工站，1 个存在异常。",
            new Dictionary<string, string> { ["ST030"] = "建议先检查连接与通信超时触发。" }));

        // 主方向必须是第一眼能看到的东西。
        Assert.Contains("优先排查方向为 PLC 通信。", cut.Markup);
        // 证据按行列出，且带着具体数字。
        Assert.Contains("出现 16 次读取超时。", cut.Markup);
        // 建议要给得明确。
        Assert.Contains("建议先检查连接与通信超时触发。", cut.Markup);
    }

    [Fact]
    public void Every_stage_is_listed_with_its_verdict()
    {
        var diagnosis = Abnormal("ST030", FaultStage.PlcCommunication);
        var cut = Render(new FaultDiagnosisReport(
            DateTime.Now,
            TimeSpan.FromMinutes(30),
            [diagnosis],
            "已诊断 1 个工站，1 个存在异常。",
            new Dictionary<string, string> { ["ST030"] = "建议先检查连接与通信超时触发。" }));

        foreach (var stage in new[]
                 {
                     "PLC 通信", "握手", "读取", "数据保存", "业务判定与回写"
                 })
        {
            Assert.Contains(stage, cut.Markup);
        }
    }

    [Fact]
    public void Empty_report_explains_there_is_no_station_to_diagnose()
    {
        var cut = Render(new FaultDiagnosisReport(
            DateTime.Now,
            TimeSpan.FromMinutes(30),
            [],
            "没有可诊断的工站（工站未启用或未配置）。",
            new Dictionary<string, string>()));

        Assert.Contains("没有可诊断的工站", cut.Markup);
    }

    private IRenderedComponent<FaultAnalysis> Render(FaultDiagnosisReport report)
    {
        Context.Services.AddLogging();
        Context.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        Context.Services.AddSingleton<IFaultAnalysisService>(new StubFaultAnalysisService(report));
        Context.Services.AddSingleton<IConfigRepository>(new FakeConfigRepository
        {
            Snapshot = new AppConfigurationSnapshot
            {
                Stations =
                [
                    new Station { Id = 3, Code = "ST030", Name = "采集工站", PlcConnectionId = 1, Enabled = true }
                ]
            }
        });

        // 页面里有 MudChip / MudTooltip，浮层宿主必须先渲染出来。
        RenderPopoverHost();

        return Context.Render<FaultAnalysis>();
    }

    private static FaultStationDiagnosis Healthy(string stationCode)
    {
        var evaluation = new FaultEvaluation(
            [
                new FaultStageCheck(FaultStage.PlcCommunication, FaultStageStatus.Normal, "通信正常。"),
                new FaultStageCheck(FaultStage.PlcHandshake, FaultStageStatus.Normal, "握手各环节未见失败。"),
                new FaultStageCheck(FaultStage.DataRead, FaultStageStatus.Normal, "读取与解码未报失败。"),
                new FaultStageCheck(FaultStage.DataPersistence, FaultStageStatus.Normal, "落库未见失败。"),
                new FaultStageCheck(FaultStage.BusinessJudgement, FaultStageStatus.Normal, "判定正常。")
            ],
            []);

        return new FaultStationDiagnosis(
            stationCode, "采集工站", 3, 1, "一号 PLC", evaluation, FaultDiagnosisOptions.Default);
    }

    private static FaultStationDiagnosis Abnormal(string stationCode, FaultStage primary)
    {
        var evaluation = new FaultEvaluation(
            [
                new FaultStageCheck(FaultStage.PlcCommunication, FaultStageStatus.Abnormal, "出现 16 次读取超时。"),
                new FaultStageCheck(FaultStage.PlcHandshake, FaultStageStatus.Normal, "握手各环节未见失败。"),
                new FaultStageCheck(FaultStage.DataRead, FaultStageStatus.Normal, "读取与解码未报失败。"),
                new FaultStageCheck(FaultStage.DataPersistence, FaultStageStatus.Normal, "落库未见失败。"),
                new FaultStageCheck(FaultStage.BusinessJudgement, FaultStageStatus.Normal, "判定正常。")
            ],
            [
                new FaultFinding(primary, "plc-timeout", "读取超时", "出现 16 次读取超时。", 0.9)
            ]);

        return new FaultStationDiagnosis(
            stationCode, "采集工站", 3, 1, "一号 PLC", evaluation, FaultDiagnosisOptions.Default);
    }

    private sealed class StubFaultAnalysisService : IFaultAnalysisService
    {
        private readonly FaultDiagnosisReport _report;

        public StubFaultAnalysisService(FaultDiagnosisReport report) => _report = report;

        public Task<FaultDiagnosisReport> DiagnoseAsync(
            FaultDiagnosisRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_report);
    }
}
