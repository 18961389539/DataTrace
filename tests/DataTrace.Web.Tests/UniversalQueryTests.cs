using DataTrace.Application.Traceability;
using DataTrace.Web.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class UniversalQueryTests : WebTestBase
{
    private readonly Mock<IUniversalLookupService> _lookup = new();

    public UniversalQueryTests()
    {
        Context.Services.AddSingleton(_lookup.Object);
    }

    private static UniversalLookupResult Single(UniversalLookupKind kind, string value, string title, string target, string subtitle = "")
        => new(
            value,
            [kind],
            [new UniversalLookupCandidate(kind, value, title, subtitle, target, SerialNo: kind == UniversalLookupKind.ProductSerial ? title : null)],
            [],
            DateTime.Now);

    [Fact]
    public void Unique_match_navigates_directly_to_target()
    {
        _lookup.Setup(service => service.LookupAsync("SN-001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Single(UniversalLookupKind.ProductSerial, "SN-001", "SN-001", "/trace?sn=SN-001", "产品 SN · 最终 NG"));
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-input]").Input("SN-001");
        cut.Find("[data-testid=lookup-submit]").Click();

        cut.WaitForAssertion(() =>
        {
            var nav = Context.Services.GetRequiredService<NavigationManager>();
            Assert.EndsWith("/trace?sn=SN-001", nav.Uri);
        });
        _lookup.Verify(service => service.LookupAsync("SN-001", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Multiple_matches_show_candidate_choices_and_clicking_opens_selected_target()
    {
        _lookup.Setup(service => service.LookupAsync("PLT-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UniversalLookupResult(
                "PLT-01",
                [UniversalLookupKind.Pallet],
                [
                    new UniversalLookupCandidate(UniversalLookupKind.Pallet, "PLT-01", "P-001",
                        "托盘 PLT-01 · 2 个生产会话 · 已闭环", "/trace?sn=P-001", SerialNo: "P-001"),
                    new UniversalLookupCandidate(UniversalLookupKind.Pallet, "PLT-01", "P-002",
                        "托盘 PLT-01 · 1 个生产会话 · 已闭环", "/trace?sn=P-002", SerialNo: "P-002")
                ],
                [],
                DateTime.Now));
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-input]").Input("PLT-01");
        cut.Find("[data-testid=lookup-submit]").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-testid^=lookup-candidate-]").Count));

        Assert.Contains("识别到 2 个可能对象", cut.Find("[data-testid=lookup-candidates]").TextContent);
        Assert.Contains("托盘码", cut.Find("[data-testid=lookup-candidates]").TextContent);
        var first = cut.Find("[data-testid=lookup-candidate-0]");
        Assert.Equal("/trace?sn=P-001", first.GetAttribute("href"));
        Assert.Contains("P-001", first.TextContent);
        Assert.Contains("P-002", cut.Find("[data-testid=lookup-candidate-1]").TextContent);
        Assert.Contains("托盘 PLT-01", cut.Find("[data-testid=lookup-candidate-0]").TextContent);
        Assert.Contains("产品 SN", cut.Markup); // 支持类型提示仍然保留

        cut.Find("[data-testid=lookup-candidate-0]").Click();
        cut.WaitForAssertion(() =>
        {
            var nav = Context.Services.GetRequiredService<NavigationManager>();
            Assert.EndsWith("/trace?sn=P-001", nav.Uri);
        });
    }

    [Fact]
    public void Query_string_parameter_triggers_unified_lookup_automatically()
    {
        _lookup.Setup(service => service.LookupAsync("CMP-001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UniversalLookupResult(
                "CMP-001",
                [UniversalLookupKind.ComponentSerial],
                [
                    new UniversalLookupCandidate(UniversalLookupKind.ComponentSerial, "CMP-001", "P-001",
                        "零部件 SN CMP-001 · BATCH-A", "/trace?sn=P-001", SerialNo: "P-001"),
                    new UniversalLookupCandidate(UniversalLookupKind.ComponentSerial, "CMP-001", "P-002",
                        "零部件 SN CMP-001 · BATCH-B", "/trace?sn=P-002", SerialNo: "P-002")
                ],
                [],
                DateTime.Now));

        Context.Services.GetRequiredService<NavigationManager>().NavigateTo("/lookup?q=CMP-001");
        var cut = Context.Render<UniversalQuery>();

        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-testid^=lookup-candidate-]").Count));
        Assert.Equal("CMP-001", cut.Find("[data-testid=lookup-input]").GetAttribute("value"));
        Assert.Contains("零部件序列号", cut.Find("[data-testid=lookup-candidates]").TextContent);
        _lookup.Verify(service => service.LookupAsync("CMP-001", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Unknown_value_shows_empty_state_and_keeps_advanced_entry_links()
    {
        _lookup.Setup(service => service.LookupAsync("UNKNOWN", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UniversalLookupResult("UNKNOWN", [], [], [], DateTime.Now));
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-input]").Input("UNKNOWN");
        cut.Find("[data-testid=lookup-submit]").Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=lookup-empty]")));

        Assert.Contains("未找到匹配对象", cut.Find("[data-testid=lookup-empty]").TextContent);
        Assert.Contains("UNKNOWN", cut.Find("[data-testid=lookup-empty]").TextContent);
        var hrefs = cut.FindAll("a").Select(link => link.GetAttribute("href")).ToList();
        Assert.Contains("/query", hrefs);
        Assert.Contains("/trace", hrefs);
    }

    [Fact]
    public void Pressing_enter_via_form_submit_runs_unified_lookup()
    {
        _lookup.Setup(service => service.LookupAsync("WO-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UniversalLookupResult(
                "WO-01",
                [UniversalLookupKind.WorkOrder],
                [
                    new UniversalLookupCandidate(UniversalLookupKind.WorkOrder, "WO-01", "WO-01",
                        "工单 · 生产中", "/query?wo=7&days=3650"),
                    new UniversalLookupCandidate(UniversalLookupKind.ProductSerial, "WO-01", "P-WO",
                        "工单 WO-01 · 托盘 PLT-01", "/trace?sn=P-WO", SerialNo: "P-WO")
                ],
                [],
                DateTime.Now));
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-input]").Input("WO-01");
        cut.Find("form").Submit();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-testid^=lookup-candidate-]").Count));

        Assert.Contains("工单号", cut.Find("[data-testid=lookup-candidates]").TextContent);
        Assert.Contains("/query?wo=7&days=3650", cut.Find("[data-testid=lookup-candidate-0]").GetAttribute("href"));
    }

    [Fact]
    public void Blank_input_shows_validation_error_without_calling_service()
    {
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-submit]").Click();

        Assert.Contains("请输入或扫描", cut.Find("[data-testid=lookup-error]").TextContent);
        _lookup.Verify(service => service.LookupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Source_failure_notes_are_visible_alongside_results()
    {
        _lookup.Setup(service => service.LookupAsync("QI-2026-001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UniversalLookupResult(
                "QI-2026-001",
                [UniversalLookupKind.QualityIncident],
                [
                    new UniversalLookupCandidate(UniversalLookupKind.QualityIncident, "QI-2026-001", "QI-2026-001",
                        "压装压力超限 · 待处理", "/quality/incidents/5"),
                    new UniversalLookupCandidate(UniversalLookupKind.QualityIncident, "QI-2026-001", "QI-2026-002",
                        "同类历史异常 · 已关闭", "/quality/incidents/6")
                ],
                ["产品 SN数据源暂时无法读取，结果可能不完整。"],
                DateTime.Now));
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-input]").Input("QI-2026-001");
        cut.Find("[data-testid=lookup-submit]").Click();
        cut.WaitForAssertion(() => Assert.Contains("产品 SN数据源暂时无法读取", cut.Find("[data-testid=lookup-notes]").TextContent));

        Assert.Equal(2, cut.FindAll("[data-testid^=lookup-candidate-]").Count);
        Assert.Equal("QualityIncident", cut.Find("[data-testid=lookup-candidate-0]").GetAttribute("data-candidate-kind"));
    }

    [Fact]
    public void Multiple_detected_kinds_allow_filtering_and_sync_url_and_history_and_clear()
    {
        _lookup.Setup(service => service.LookupAsync("WO-99", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UniversalLookupResult(
                "WO-99",
                [UniversalLookupKind.WorkOrder, UniversalLookupKind.ProductSerial],
                [
                    new UniversalLookupCandidate(UniversalLookupKind.WorkOrder, "WO-99", "WO-99",
                        "工单 · 生产中", "/query?wo=99"),
                    new UniversalLookupCandidate(UniversalLookupKind.ProductSerial, "WO-99", "SN-99",
                        "产品 SN · 合格", "/trace?sn=SN-99", SerialNo: "SN-99")
                ],
                [],
                DateTime.Now));
        var cut = Context.Render<UniversalQuery>();

        cut.Find("[data-testid=lookup-input]").Input("WO-99");
        cut.Find("[data-testid=lookup-submit]").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll("[data-testid^=lookup-candidate-]").Count));

        // 历史记录芯片、URL 同步均已生效
        Assert.Contains("WO-99", cut.Find("[data-testid=lookup-history]").TextContent);
        var nav = Context.Services.GetRequiredService<NavigationManager>();
        Assert.EndsWith("/lookup?q=WO-99", nav.Uri);

        // 按类型筛选：仅看产品 SN
        cut.FindAll("[data-testid=lookup-candidates] .mud-chip")
            .First(c => c.TextContent.Contains("产品 SN"))
            .Click();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid^=lookup-candidate-]")));
        Assert.Equal("ProductSerial", cut.Find("[data-testid=lookup-candidate-0]").GetAttribute("data-candidate-kind"));

        // 一键清空输入、结果与 URL 参数
        cut.Find("[data-testid=lookup-clear]").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll("[data-testid=lookup-candidates]"));
            Assert.EndsWith("/lookup", nav.Uri);
        });
    }
}
