using Bunit;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class FaultKnowledgePageTests : WebTestBase
{
    private static readonly DateTime Now = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Local);
    private readonly Mock<IFaultKnowledgeService> _service = new();
    private FaultKnowledgeCaseDetail _saved = Case(1);
    private FaultKnowledgeDraft _draft = Draft();
    private FaultKnowledgeCaseRequest? _savedRequest;

    public FaultKnowledgePageTests()
    {
        Config.Snapshot = new DataTrace.Application.Configuration.AppConfigurationSnapshot
        {
            Version = 12,
            ConfigurationRevisionId = 8,
            PlcConnections =
            [
                new PlcConnection { Id = 1, Name = "1# PLC", Brand = PlcBrand.MitsubishiMc3E }
            ],
            Stations =
            [
                new Station { Id = 10, PlcConnectionId = 1, Code = "ST-01", Name = "上料工站" }
            ]
        };

        _service.Setup(item => item.ListAsync(It.IsAny<FaultKnowledgeSearchRequest?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Summary(1), Summary(2)]);
        _service.Setup(item => item.ListClosedIncidentsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ClosedIncidentOption(7, "QI-20261222-001", "上料工站伺服报警 定位偏差超限", "ST-01", "engineer1", Now, false)
            ]);
        _service.Setup(item => item.MatchActiveAlarmsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ActiveAlarmFaultMatch(21, "E-ALM-204", "上料工站伺服报警 定位偏差超限", "ST-01", "ST-01 上料工站", Now, StrongMatch())
            ]);
        _service.Setup(item => item.GetAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(() => _saved);
        _service.Setup(item => item.MatchAsync(It.IsAny<FaultKnowledgeMatchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((FaultKnowledgeMatchRequest request, CancellationToken _) =>
                request.ExcludeCaseId == 1 ? new FaultKnowledgeMatchResult(0, []) : StrongMatch());
        _service.Setup(item => item.BuildDraftFromIncidentAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(() => _draft);
        _service.Setup(item => item.SaveAsync(It.IsAny<FaultKnowledgeCaseRequest>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<FaultKnowledgeCaseRequest, string, CancellationToken>((request, _, _) => _savedRequest = request)
            .ReturnsAsync(() => _saved);
        _service.Setup(item => item.CompareConfigAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(Comparison());
    }

    [Fact]
    public void Page_shows_active_alarm_match_detail_links_and_config_comparison()
    {
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();

        var cut = Context.Render<FaultKnowledge>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=active-alarm-match]")));

        var alarm = cut.Find("[data-testid=active-alarm-match]");
        Assert.Contains("E-ALM-204", alarm.TextContent);
        Assert.Contains("发现 2 条相似历史案例", alarm.QuerySelector("[data-testid=match-count]")!.TextContent);
        Assert.Contains("FK-20261222-000001", alarm.QuerySelector("[data-testid=most-similar-title]")!.TextContent);
        Assert.Contains("同步带松动", alarm.QuerySelector("[data-testid=last-root-cause]")!.TextContent);
        Assert.Contains("张紧同步带并复紧", alarm.QuerySelector("[data-testid=last-solution]")!.TextContent);
        Assert.Contains("同工站", alarm.QuerySelector("[data-testid=match-reasons]")!.TextContent);
        Assert.NotEmpty(cut.FindAll("[data-testid=case-row]"));

        cut.Find("[data-testid=view-case-button]").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=case-detail]")));
        var detail = cut.Find("[data-testid=case-detail]");
        Assert.Contains("FK-20261222-000001", detail.TextContent);
        Assert.Equal("2 小时", detail.QuerySelector("[data-testid=detail-duration]")!.TextContent.Trim());
        Assert.Equal("/quality/incidents/7", detail.QuerySelector("[data-testid=detail-source-incident]")!.GetAttribute("href"));
        var links = detail.QuerySelectorAll("[data-testid=case-evidence-link]");
        Assert.Contains(links, link => link.GetAttribute("href") == "/query/202612/1001");
        Assert.Contains(links, link => link.GetAttribute("href") == "/alarms");

        cut.Find("[data-testid=detail-compare-button]").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=config-comparison]")));
        var comparison = cut.Find("[data-testid=config-comparison]");
        Assert.Contains("FK-20261222-000001", comparison.TextContent);
        var timeout = comparison.QuerySelector("[data-testid=comparison-row][data-field='PLC 通信超时']")!;
        Assert.Contains("config-diff-changed", timeout.ClassName ?? "");
        Assert.Contains("2000 ms", timeout.QuerySelector("[data-testid=case-config-value]")!.TextContent);
        Assert.Contains("3000 ms", timeout.QuerySelector("[data-testid=current-config-value]")!.TextContent);
        Assert.Contains("已变化", timeout.TextContent);
        var gap = comparison.QuerySelector("[data-testid=comparison-row][data-field='PLC 合并间隙']")!;
        Assert.DoesNotContain("config-diff-changed", gap.ClassName ?? "");
        Assert.Contains("一致", gap.TextContent);
        Assert.Contains("TimeoutMs=3000", comparison.QuerySelector("[data-testid=comparison-config-change-record]")!.TextContent);
        _service.Verify(item => item.CompareConfigAsync(1, It.IsAny<CancellationToken>()), Times.Once);

        cut.Find("[data-testid=close-comparison-button]").Click();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid=config-comparison]")));
    }

    [Fact]
    public void Page_imports_closed_incident_via_query_prefills_form_and_saves_with_actor()
    {
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();
        Context.Services.GetRequiredService<NavigationManager>().NavigateTo("/diagnostics/fault-knowledge?incidentId=7");

        var cut = Context.Render<FaultKnowledge>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=case-form]")));

        var form = cut.Find("[data-testid=case-form]");
        Assert.Contains("QI-20261222-001", form.QuerySelector("[data-testid=form-hint]")!.TextContent);
        Assert.Equal("上料工站伺服报警 定位偏差超限", FormInput(form, "故障现象（必填）").GetAttribute("value"));
        Assert.Equal("上料工站", FormInput(form, "设备名称").GetAttribute("value"));
        Assert.Equal("ST-01", FormInput(form, "工站编码").GetAttribute("value"));
        Assert.Equal("E-ALM-204", FormInput(form, "报警代码").GetAttribute("value"));
        var rootCause = FormInput(form, "根本原因（必填）");
        Assert.Equal("机械：同步带松动", rootCause.GetAttribute("value") ?? rootCause.TextContent);
        Assert.Contains(
            form.QuerySelectorAll("[data-testid=form-evidence-links] a"),
            link => link.GetAttribute("href") == "/query/202612/1001");
        Assert.NotEmpty(cut.FindAll("[data-testid=manual-match-result]"));

        _saved = Case(9) with
        {
            CaseNumber = "FK-20261222-ABCDEF",
            SourceIncidentId = 7,
            SourceIncidentNumber = "QI-20261222-001",
            SourceIncidentTitle = "上料工站伺服报警 定位偏差超限"
        };
        cut.Find("[data-testid=save-case-button]").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=case-detail]")));

        Assert.NotNull(_savedRequest);
        Assert.Equal(7, _savedRequest!.SourceIncidentId);
        Assert.Equal("上料工站伺服报警 定位偏差超限", _savedRequest.Symptom);
        Assert.Equal("机械：同步带松动", _savedRequest.RootCause);
        Assert.Equal("张紧同步带并复紧", _savedRequest.Solution);
        Assert.Equal(120, _savedRequest.HandlingDurationMinutes);
        Assert.Contains(_savedRequest.EvidenceLinks!, link => link.Url == "/query/202612/1001");
        _service.Verify(item => item.SaveAsync(It.IsAny<FaultKnowledgeCaseRequest>(), "admin", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("FK-20261222-ABCDEF", cut.Find("[data-testid=case-detail]").TextContent);
        Assert.Empty(cut.FindAll("[data-testid=case-form]"));
    }

    [Fact]
    public void Page_runs_manual_match_from_query_and_operator_can_only_view()
    {
        UseRole(AppRoles.Operator);
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();
        Context.Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/diagnostics/fault-knowledge?station=ST-01&brand=%E4%B8%89%E8%8F%B1%20MC%203E&alarmCode=E-ALM-204&symptom=%E4%BC%BA%E6%9C%8D%E6%8A%A5%E8%AD%A6");

        var cut = Context.Render<FaultKnowledge>();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=manual-match-result]")));

        _service.Verify(item => item.MatchAsync(
            It.Is<FaultKnowledgeMatchRequest>(request =>
                request.StationCode == "ST-01"
                && request.AlarmCode == "E-ALM-204"
                && request.PlcBrand == "三菱 MC 3E"
                && request.Symptom == "伺服报警"),
            It.IsAny<CancellationToken>()), Times.Once);
        var result = cut.Find("[data-testid=manual-match-result]");
        Assert.Contains("发现 2 条相似历史案例", result.TextContent);
        Assert.Contains("上次确认原因是", result.TextContent);
        Assert.Contains("同步带松动", result.TextContent);

        Assert.True(cut.Find("[data-testid=new-case-button]").HasAttribute("disabled"));

        cut.Find("[data-testid=view-detail-button]").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=case-detail]")));
        Assert.Empty(cut.FindAll("[data-testid=edit-case-button]"));

        cut.Find("[data-testid=compare-case-button]").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=config-comparison]")));
        Assert.Contains("2000 ms", cut.Find("[data-testid=config-comparison]").TextContent);
    }

    private static AngleSharp.Dom.IElement FormInput(AngleSharp.Dom.IElement form, string labelText)
    {
        var label = form.QuerySelectorAll("label").Single(item => item.TextContent.Contains(labelText));
        var id = label.GetAttribute("for");
        Assert.False(string.IsNullOrEmpty(id));
        return form.QuerySelector($"#{id}")!;
    }

    private static FaultKnowledgeCaseDetail Case(long id, int duration = 120)
        => new(
            id,
            $"FK-20261222-{id:D6}",
            "上料工站伺服报警 定位偏差超限",
            "上料工站",
            10,
            "ST-01",
            "三菱 MC 3E",
            "E-ALM-204",
            "异常描述：上料轴 2 定位偏差\n证据记录：202612/1001",
            "同步带松动",
            "张紧同步带并复紧",
            duration,
            "连续 50 件合格",
            "2026-12-22 09:00 engineer1 Update Station ST-01：TimeoutMs=2000 → TimeoutMs=3000",
            new DateTime(2026, 12, 22, 8, 0, 0),
            7,
            "QI-20261222-001",
            "上料工站伺服报警 定位偏差超限",
            [
                new FaultCaseLink("源质量异常单 QI-20261222-001", "/quality/incidents/7", "incident"),
                new FaultCaseLink("原始记录 SN-0001 / ST-01", "/query/202612/1001", "record"),
                new FaultCaseLink("报警 #21 E-ALM-204", "/alarms", "alarm")
            ],
            true,
            "engineer1",
            Now,
            "engineer1",
            Now);

    private static FaultKnowledgeCaseSummary Summary(long id)
        => new(
            id,
            $"FK-20261222-{id:D6}",
            "上料工站伺服报警 定位偏差超限",
            "上料工站",
            "ST-01",
            "三菱 MC 3E",
            "E-ALM-204",
            "同步带松动",
            120,
            7,
            "QI-20261222-001",
            new DateTime(2026, 12, 22, 8, 0, 0),
            Now);

    private static FaultKnowledgeMatchResult StrongMatch()
        => new(
            2,
            [
                new FaultKnowledgeMatch(Case(1), 0.87, ["同工站", "同报警代码", "同 PLC 品牌", "故障现象文本相似"]),
                new FaultKnowledgeMatch(Case(2), 0.62, ["同工站", "同报警代码"])
            ]);

    private static FaultKnowledgeDraft Draft()
        => new()
        {
            Symptom = "上料工站伺服报警 定位偏差超限",
            EquipmentName = "上料工站",
            StationId = 10,
            StationCode = "ST-01",
            PlcBrand = "三菱 MC 3E",
            AlarmCode = "E-ALM-204",
            FaultData = "异常描述：上料轴 2 定位偏差\n证据记录：202612/1001",
            RootCause = "机械：同步带松动",
            Solution = "张紧同步带并复紧",
            HandlingDurationMinutes = 120,
            VerificationResult = "连续 50 件合格",
            ConfigChangeRecord = "异常处理期间配置修改：\n- 09:00 engineer1 Update Station ST-01：TimeoutMs=2000 → TimeoutMs=3000",
            OccurredAt = new DateTime(2026, 12, 22, 8, 0, 0),
            SourceIncidentId = 7,
            SourceIncidentNumber = "QI-20261222-001",
            SourceIncidentTitle = "上料工站伺服报警 定位偏差超限",
            EvidenceLinks =
            [
                new FaultCaseLink("源质量异常单 QI-20261222-001", "/quality/incidents/7", "incident"),
                new FaultCaseLink("原始记录 SN-0001 / ST-01", "/query/202612/1001", "record")
            ]
        };

    private static FaultConfigComparison Comparison()
        => new(
            1,
            "FK-20261222-000001",
            12,
            8,
            13,
            9,
            true,
            [
                new FaultConfigComparisonItem("配置版本", "配置 v12 / 修订 #8", "配置 v13 / 修订 #9", true),
                new FaultConfigComparisonItem("PLC 通信超时", "2000 ms", "3000 ms", true),
                new FaultConfigComparisonItem("PLC 合并间隙", "16 字", "16 字", false)
            ],
            "2026-12-22 09:00 engineer1 Update Station ST-01：TimeoutMs=2000 → TimeoutMs=3000");
}
