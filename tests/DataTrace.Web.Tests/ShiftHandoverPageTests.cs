using Bunit;
using DataTrace.Application.Quality;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class ShiftHandoverPageTests : WebTestBase
{
    private static readonly DateTime ShiftStart = new(2026, 12, 22, 8, 0, 0, DateTimeKind.Local);
    private static readonly DateTime ShiftEnd = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Local);
    private readonly Mock<IShiftHandoverService> _service = new();

    public ShiftHandoverPageTests()
    {
        _service.Setup(item => item.ListShiftsAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ShiftHandoverShiftOption(ShiftEnd, ShiftEnd.AddHours(12), "20261222-2000", "2026-12-22 夜班", false, null, null, null),
                new ShiftHandoverShiftOption(ShiftStart, ShiftEnd, "20261222-0800", "2026-12-22 白班", true, 1, ShiftHandoverStatus.Draft, null)
            ]);
    }

    [Fact]
    public void Page_renders_report_metrics_anomalies_items_links_and_exports_pdf()
    {
        _service.Setup(item => item.GetByShiftAsync("20261222-0800", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildDetail());
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();

        var cut = Context.Render<ShiftHandover>();
        cut.WaitForAssertion(() => Assert.Contains("2026-12-22 白班", cut.Markup));

        Assert.Equal("2026-12-22 白班", cut.Find("[data-testid=handover-shift-label]").TextContent.Trim());
        Assert.Equal("草稿", cut.Find("[data-testid=handover-status]").TextContent.Trim());
        Assert.Contains("重点异常 5", cut.Find("[data-testid=handover-anomaly-chip]").TextContent);
        Assert.Contains("未完成事项 2", cut.Find("[data-testid=handover-open-chip]").TextContent);
        Assert.Contains("计划产量 1,200", cut.Find("[data-testid=handover-summary]").TextContent);
        Assert.Contains("合格率 97.77%", cut.Find("[data-testid=handover-summary]").TextContent);
        Assert.Contains("1,200", cut.Find("[data-testid=metric-planned]").TextContent);
        Assert.Contains("1,168", cut.Find("[data-testid=metric-actual]").TextContent);
        Assert.Contains("1,142", cut.Find("[data-testid=metric-good]").TextContent);
        Assert.Contains("26", cut.Find("[data-testid=metric-defect]").TextContent);
        Assert.Contains("97.77%", cut.Find("[data-testid=metric-pass-rate]").TextContent);
        Assert.Contains("2", cut.Find("[data-testid=metric-unresolved-alarms]").TextContent);
        Assert.Contains("5", cut.Find("[data-testid=metric-pending-mes]").TextContent);

        var traceHref = cut.Find("[data-testid=handover-trace-link]").GetAttribute("href") ?? "";
        Assert.Contains("/reports?from=2026-12-22T08", traceHref);
        Assert.Contains("to=2026-12-22T20", traceHref);

        var anomalies = cut.FindAll("[data-testid=handover-anomaly]");
        Assert.Equal(5, anomalies.Count);
        var alarm = anomalies.Single(node => node.GetAttribute("data-kind") == nameof(ShiftHandoverAnomalyKind.Alarm));
        Assert.Contains("ST020 通信超时（12 次）", alarm.TextContent);
        Assert.Equal("/alarms", alarm.QuerySelector("[data-testid=anomaly-link]")!.GetAttribute("href"));
        var trend = anomalies.Single(node => node.GetAttribute("data-kind") == nameof(ShiftHandoverAnomalyKind.Trend));
        Assert.Contains("ST030 压装压力均值持续上升", trend.TextContent);
        Assert.Equal("/quality/trend-prediction", trend.QuerySelector("[data-testid=anomaly-link]")!.GetAttribute("href"));
        var defect = anomalies.Single(node => node.GetAttribute("data-kind") == nameof(ShiftHandoverAnomalyKind.DefectCause));
        Assert.Contains("零部件批次 B024 不良率偏高", defect.TextContent);
        Assert.Equal("/query/202612/1001", defect.QuerySelector("[data-testid=anomaly-link]")!.GetAttribute("href"));
        Assert.Contains("查看原始不良记录", defect.QuerySelector("[data-testid=anomaly-link]")!.TextContent);
        var incident = anomalies.Single(node => node.GetAttribute("data-kind") == nameof(ShiftHandoverAnomalyKind.QualityIncident));
        Assert.Equal("/quality/incidents/7", incident.QuerySelector("[data-testid=anomaly-link]")!.GetAttribute("href"));
        var mes = anomalies.Single(node => node.GetAttribute("data-kind") == nameof(ShiftHandoverAnomalyKind.Mes));
        Assert.Equal("/mes-reconciliation", mes.QuerySelector("[data-testid=anomaly-link]")!.GetAttribute("href"));

        Assert.Contains("人工补充", cut.Find("[data-testid=handover-supplement]").TextContent);
        Assert.Contains("延续未完成事项 1 项", cut.Find("[data-testid=handover-carried-chip]").TextContent);
        var items = cut.FindAll("[data-testid=handover-item]");
        Assert.Equal(3, items.Count);
        var carried = items.Single(node => node.GetAttribute("data-origin") == nameof(ShiftHandoverItemOrigin.CarriedOver));
        Assert.Contains("未完成事项 A", carried.TextContent);
        Assert.Contains("延续自 2026-12-21 夜班", carried.QuerySelector("[data-testid=item-origin]")!.TextContent);
        var completed = items.Single(node => node.GetAttribute("data-status") == nameof(ShiftHandoverItemStatus.Completed));
        Assert.Contains("复核 ST030 压装工装", completed.TextContent);
        Assert.Contains("已完成", completed.TextContent);
        Assert.Contains("operator1", completed.TextContent);
        var openAlarm = items.Single(node => node.GetAttribute("data-origin") == nameof(ShiftHandoverItemOrigin.Auto) && node.GetAttribute("data-status") == nameof(ShiftHandoverItemStatus.Open));
        Assert.Equal("/alarms", openAlarm.QuerySelector("[data-testid=item-link]")!.GetAttribute("href"));

        Assert.NotNull(cut.Find("[data-testid=handover-ack-button]"));
        Assert.DoesNotContain("已由", cut.Find("[data-testid=handover-ack]").TextContent);

        ClickButton(cut, "导出 PDF");
        cut.WaitForAssertion(() => Assert.Contains(Context.JSInterop.Invocations, item => item.Identifier == "dtDownload"));
        var download = Context.JSInterop.Invocations.Single(item => item.Identifier == "dtDownload");
        var fileName = download.Arguments[0]?.ToString() ?? "";
        Assert.StartsWith("datatrace_shift_handover_20261222-0800_", fileName);
        Assert.EndsWith(".pdf", fileName);
        Assert.Equal("application/pdf", download.Arguments[2]?.ToString());
        var bytes = Convert.FromBase64String(download.Arguments[1]?.ToString() ?? "");
        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));

        Audit.Verify(a => a.WriteAsync(
            "admin", "Export", "ShiftHandoverReport", "20261222-0800", null, It.IsAny<string>(),
            It.IsAny<CancellationToken>(), "Success", "Blazor Server UI", null, null), Times.Once);
        _service.Verify(item => item.GetByShiftAsync("20261222-0800", It.IsAny<CancellationToken>()), Times.Once);
        _service.Verify(item => item.GenerateDraftAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Page_supports_manual_supplement_items_completion_and_acknowledgement_then_locks()
    {
        var current = BuildDetail();
        _service.Setup(item => item.GetByShiftAsync("20261222-0800", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => current);
        _service.Setup(item => item.UpdateManualSupplementAsync(1, It.IsAny<string>(), "admin", It.IsAny<CancellationToken>()))
            .ReturnsAsync((long _, string text, string _, CancellationToken _) =>
            {
                current = current with { ManualSupplement = text.Trim() };
                return current;
            });
        _service.Setup(item => item.AddItemAsync(1, It.IsAny<string>(), It.IsAny<string?>(), "admin", It.IsAny<CancellationToken>()))
            .ReturnsAsync((long _, string text, string? link, string actor, CancellationToken _) =>
            {
                var item = new ShiftHandoverItemDetail(
                    99, ShiftHandoverItemOrigin.Manual, ShiftHandoverItemStatus.Open, text.Trim(),
                    link, null, null, null, null, ShiftEnd, actor, null, null);
                current = current with { Items = current.Items.Append(item).ToList() };
                return current;
            });
        _service.Setup(item => item.SetItemStatusAsync(1, It.IsAny<long>(), It.IsAny<ShiftHandoverItemStatus>(), "admin", It.IsAny<CancellationToken>()))
            .ReturnsAsync((long _, long itemId, ShiftHandoverItemStatus status, string actor, CancellationToken _) =>
            {
                current = current with
                {
                    Items = current.Items.Select(entry => entry.Id == itemId
                        ? entry with
                        {
                            Status = status,
                            CompletedAt = status == ShiftHandoverItemStatus.Completed ? ShiftEnd.AddMinutes(30) : null,
                            CompletedBy = status == ShiftHandoverItemStatus.Completed ? actor : null
                        }
                        : entry).ToList()
                };
                return current;
            });
        _service.Setup(item => item.AcknowledgeAsync(1, "admin", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long _, string _, string? note, CancellationToken _) =>
            {
                current = current with
                {
                    Status = ShiftHandoverStatus.Acknowledged,
                    AcknowledgedBy = "next_operator",
                    AcknowledgedAt = ShiftEnd.AddMinutes(40),
                    AcknowledgeNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim()
                };
                return current;
            });
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();

        var cut = Context.Render<ShiftHandover>();
        cut.WaitForAssertion(() => Assert.Contains("2026-12-22 白班", cut.Markup));

        InputForLabel(cut, "人工补充").Change("夜班注意来料");
        ClickButton(cut, "保存人工补充");
        cut.WaitForAssertion(() => _service.Verify(
            item => item.UpdateManualSupplementAsync(1, "夜班注意来料", "admin", It.IsAny<CancellationToken>()), Times.Once));

        InputForLabel(cut, "新增交接事项").Change("跟踪来料复检");
        ClickButton(cut, "添加事项");
        cut.WaitForAssertion(() => Assert.Contains("跟踪来料复检", cut.Markup));
        _service.Verify(item => item.AddItemAsync(1, "跟踪来料复检", null, "admin", It.IsAny<CancellationToken>()), Times.Once);
        var manualRow = cut.FindAll("[data-testid=handover-item]").Single(node => node.GetAttribute("data-item-id") == "99");
        Assert.Equal("Manual", manualRow.GetAttribute("data-origin"));
        Assert.Contains("人工", manualRow.QuerySelector("[data-testid=item-origin]")!.TextContent);

        var openRow = cut.FindAll("[data-testid=handover-item]").Single(node => node.GetAttribute("data-item-id") == "1");
        Assert.Equal("Open", openRow.GetAttribute("data-status"));
        var completeButton = openRow.QuerySelectorAll("button").Single(button => button.TextContent.Contains("标记完成", StringComparison.Ordinal));
        completeButton.Click();
        cut.WaitForAssertion(() => _service.Verify(
            item => item.SetItemStatusAsync(1, 1, ShiftHandoverItemStatus.Completed, "admin", It.IsAny<CancellationToken>()), Times.Once));
        cut.WaitForAssertion(() =>
        {
            var updatedRow = cut.FindAll("[data-testid=handover-item]").Single(node => node.GetAttribute("data-item-id") == "1");
            Assert.Equal("Completed", updatedRow.GetAttribute("data-status"));
            Assert.Contains("已完成", updatedRow.TextContent);
        });

        InputForLabel(cut, "接收备注（可选）").Change("已核对交接事项");
        ClickButton(cut, "确认接收");
        cut.WaitForAssertion(() => _service.Verify(
            item => item.AcknowledgeAsync(1, "admin", "已核对交接事项", It.IsAny<CancellationToken>()), Times.Once));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("next_operator", cut.Find("[data-testid=handover-ack-info]").TextContent);
            Assert.Contains("已核对交接事项", cut.Find("[data-testid=handover-ack-info]").TextContent);
            Assert.Contains("已确认接收", cut.Find("[data-testid=handover-status]").TextContent);
        });
        Assert.Empty(cut.FindAll("[data-testid=handover-ack-button]"));
        var lockedButtons = cut.FindAll("button").Select(button => button.TextContent).ToList();
        Assert.DoesNotContain(lockedButtons, text => text.Contains("保存人工补充", StringComparison.Ordinal));
        Assert.DoesNotContain(lockedButtons, text => text.Contains("添加事项", StringComparison.Ordinal));
        Assert.DoesNotContain(lockedButtons, text => text.Contains("标记完成", StringComparison.Ordinal));
        Assert.DoesNotContain(lockedButtons, text => text.Contains("重新打开", StringComparison.Ordinal));
        Assert.DoesNotContain(lockedButtons, text => text.Contains("删除", StringComparison.Ordinal));
        Assert.Contains("报告已锁定", cut.Find("[data-testid=handover-ack]").TextContent);
    }

    [Fact]
    public async Task Viewer_gets_read_only_view_and_cannot_generate_missing_draft()
    {
        _service.Setup(item => item.GetByShiftAsync("20261222-0800", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ShiftHandoverReportDetail?)null);
        UseRole(AppRoles.Viewer);
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();

        var cut = Context.Render<ShiftHandover>();
        cut.WaitForAssertion(() => Assert.Contains("当前班次尚无交接班报告", cut.Markup));
        Assert.NotNull(cut.Find("[data-testid=handover-empty]"));
        _service.Verify(item => item.GenerateDraftAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        _service.Setup(item => item.GetByShiftAsync("20261222-0800", It.IsAny<CancellationToken>()))
            .ReturnsAsync(BuildDetail());
        var second = Context.Render<ShiftHandover>();
        second.WaitForAssertion(() => Assert.Contains("2026-12-22 白班", second.Markup));
        Assert.Empty(second.FindAll("[data-testid=handover-ack-button]"));
        Assert.NotNull(second.Find("[data-testid=handover-ack-pending]"));
        var buttons = second.FindAll("button").Select(button => button.TextContent).ToList();
        Assert.DoesNotContain(buttons, text => text.Contains("保存人工补充", StringComparison.Ordinal));
        Assert.DoesNotContain(buttons, text => text.Contains("添加事项", StringComparison.Ordinal));
        Assert.DoesNotContain(buttons, text => text.Contains("标记完成", StringComparison.Ordinal));
        Assert.DoesNotContain(buttons, text => text.Contains("重新打开", StringComparison.Ordinal));
        Assert.DoesNotContain(buttons, text => text.Contains("删除", StringComparison.Ordinal));
    }

    [Fact]
    public void Page_maps_load_failure_to_safe_message_without_raw_exception_text()
    {
        _service.Setup(item => item.ListShiftsAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLITE_ERROR: secret handover stack detail"));
        Context.Services.AddSingleton(_service.Object);
        RenderPopoverHost();

        var cut = Context.Render<ShiftHandover>();
        cut.WaitForAssertion(() => Assert.Contains("加载交接班报告失败", cut.Markup));

        var error = cut.Find("[data-testid=handover-error]").TextContent;
        Assert.Contains("加载交接班报告失败", error);
        Assert.DoesNotContain("SQLITE_ERROR", error);
        Assert.DoesNotContain("secret handover", error);
        Assert.NotNull(cut.Find("[data-testid=handover-error] button"));
    }

    [Fact]
    public void Pdf_builder_produces_pdf_with_shift_specific_filename()
    {
        var detail = BuildDetail(acknowledged: true);
        var bytes = ShiftHandoverPdfBuilder.Build(detail, "tester");
        var fileName = ShiftHandoverPdfBuilder.FileName(detail);

        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.StartsWith("datatrace_shift_handover_20261222-0800_", fileName);
        Assert.EndsWith(".pdf", fileName);
    }

    private static ShiftHandoverReportDetail BuildDetail(bool acknowledged = false)
    {
        var items = new List<ShiftHandoverItemDetail>
        {
            new(1, ShiftHandoverItemOrigin.Auto, ShiftHandoverItemStatus.Open, "检查 ST020 网络连接与通信状态",
                "/alarms", "查看报警记录", "alarm:20:comm", null, null, ShiftEnd, "系统", null, null),
            new(2, ShiftHandoverItemOrigin.CarriedOver, ShiftHandoverItemStatus.Open, "未完成事项 A",
                null, null, null, 9, "2026-12-21 夜班", ShiftEnd, "系统", null, null),
            new(3, ShiftHandoverItemOrigin.Auto, ShiftHandoverItemStatus.Completed, "复核 ST030 压装工装",
                "/quality/trend-prediction", "查看趋势预测", "trend:30", null, null, ShiftEnd, "系统",
                ShiftEnd.AddMinutes(10), "operator1")
        };
        return new ShiftHandoverReportDetail(
            1,
            "20261222-0800",
            "2026-12-22 白班",
            "白班",
            ShiftStart,
            ShiftEnd,
            acknowledged ? ShiftHandoverStatus.Acknowledged : ShiftHandoverStatus.Draft,
            ShiftEnd.AddMinutes(5),
            "系统",
            ShiftEnd.AddMinutes(20),
            "2026-12-22 白班：计划产量 1,200，实际产量 1,168，合格数量 1,142，不良数量 26，合格率 97.77%；未解除报警 2，待上传 MES 5。重点异常 5 项：ST020 通信超时（12 次）；零部件批次 B024 不良率偏高；ST030 压装压力均值持续上升。",
            acknowledged ? "现场人工补充说明" : "",
            new ShiftHandoverMetrics(1200, 1168, 1142, 26, 2, 5),
            acknowledged ? "next_operator" : null,
            acknowledged ? ShiftEnd.AddMinutes(40) : null,
            acknowledged ? "已核对交接事项" : null,
            [
                new ShiftHandoverAnomalyDetail(1, ShiftHandoverAnomalyKind.Alarm, "ST020 通信超时（12 次）",
                    "班次内累计 12 次，严重度 High", "/alarms", "查看报警记录", 0),
                new ShiftHandoverAnomalyDetail(2, ShiftHandoverAnomalyKind.DefectCause, "零部件批次 B024 不良率偏高",
                    "当前组不良率 12.50%（10/80），对照组 1.67%（12/720）", "/query/202612/1001", "查看原始不良记录", 1),
                new ShiftHandoverAnomalyDetail(3, ShiftHandoverAnomalyKind.Trend, "ST030 压装压力均值持续上升",
                    "ST030 压装二工位 压装压力 连续上升，预计约 3.4 小时后接近规格上限 20 kN。", "/quality/trend-prediction", "查看趋势预测", 2),
                new ShiftHandoverAnomalyDetail(4, ShiftHandoverAnomalyKind.QualityIncident, "质量异常单 QI-2026-001 待关闭",
                    "批次来料异常（状态 待处理，负责人 张三）", "/quality/incidents/7", "查看质量异常单", 3),
                new ShiftHandoverAnomalyDetail(5, ShiftHandoverAnomalyKind.Mes, "待上传 MES 5 条",
                    "MES 出站队列仍有未成功送达或未人工关闭的消息。", "/mes-reconciliation", "查看 MES 对账", 4)
            ],
            items);
    }
}
