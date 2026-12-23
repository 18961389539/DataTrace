using System.Globalization;
using DataTrace.Application.Quality;
using DataTrace.Domain.Enums;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DataTrace.Web.Services;

/// <summary>
/// 交接班报告 PDF 导出：班次指标、自动摘要、重点异常（含追溯链接）、人工补充、
/// 下班交接事项（含完成状态与延续来源）以及下一班确认接收信息。
/// </summary>
public static class ShiftHandoverPdfBuilder
{
    private const string CjkFont = "Microsoft YaHei";
    private static readonly string[] CjkFontCandidates =
    [
        "Microsoft YaHei", "Noto Sans CJK SC", "WenQuanYi Zen Hei", "Noto Sans", "SimSun"
    ];

    private static string _cjkFontFamily = CjkFont;

    private const string ColorText = "#111827";
    private const string ColorMuted = "#64748b";
    private const string ColorBorder = "#cbd5e1";
    private const string ColorRowLine = "#e2e8f0";
    private const string ColorHeaderBg = "#f1f5f9";
    private const string ColorHeadBand = "#eff6ff";
    private const string ColorGood = "#15803d";
    private const string ColorWarn = "#b45309";
    private const string ColorBad = "#dc2626";

    static ShiftHandoverPdfBuilder()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.UseSystemFonts = true;
        RegisterWindowsCjkFont();
        _cjkFontFamily = ResolveCjkFontFamily();
    }

    public static string FileName(ShiftHandoverReportDetail report)
    {
        var safe = string.Concat((report.ShiftCode ?? "").Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));
        if (safe.Length == 0)
        {
            safe = "shift";
        }

        return $"datatrace_shift_handover_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf";
    }

    public static byte[] Build(ShiftHandoverReportDetail report, string exportedBy = "")
    {
        ArgumentNullException.ThrowIfNull(report);
        var generatedAt = DateTime.Now;
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(36);
                page.DefaultTextStyle(x => x
                    .FontFamily(_cjkFontFamily)
                    .FontSize(9f).LineHeight(1.42f).FontColor(ColorText));

                page.Footer().AlignCenter().Text(t =>
                {
                    t.Span($"{report.ShiftLabel} 交接班报告 · 第 ").FontColor(ColorMuted).FontSize(8f);
                    t.CurrentPageNumber().FontColor(ColorMuted).FontSize(8f);
                    t.Span(" / ").FontColor(ColorMuted).FontSize(8f);
                    t.TotalPages().FontColor(ColorMuted).FontSize(8f);
                    t.Span(" 页 · DataTrace").FontColor(ColorMuted).FontSize(8f);
                });

                page.Content().PaddingTop(2).Column(column =>
                {
                    column.Spacing(9);
                    RenderHead(column, report, generatedAt, exportedBy);
                    RenderMetrics(column, report);
                    RenderSummary(column, report);
                    RenderAnomalies(column, report);
                    RenderSupplement(column, report);
                    RenderItems(column, report);
                    RenderAcknowledgement(column, report);
                });
            });
        }).GeneratePdf();
    }

    private static void RenderHead(ColumnDescriptor column, ShiftHandoverReportDetail report, DateTime generatedAt, string exportedBy)
    {
        column.Item().Background(ColorHeadBand).Padding(10).Column(head =>
        {
            head.Spacing(3);
            head.Item().Text("智能交接班报告").FontSize(17f).SemiBold();
            head.Item().Text(text =>
            {
                text.Span(report.ShiftLabel).FontSize(12f).SemiBold();
                text.Span($"　·　{report.Status.Name()}").FontColor(report.IsAcknowledged ? ColorGood : ColorWarn).FontSize(9f).SemiBold();
                text.Span($"　·　{report.ShiftStart:yyyy-MM-dd HH:mm} ～ {report.ShiftEnd:yyyy-MM-dd HH:mm}").FontColor(ColorMuted).FontSize(8.5f);
            });
            head.Item().Text(text =>
            {
                text.Span($"生成于 {report.GeneratedAt:yyyy-MM-dd HH:mm:ss}（{report.GeneratedBy}）").FontColor(ColorMuted).FontSize(8.5f);
                if (!string.IsNullOrWhiteSpace(exportedBy))
                {
                    text.Span($"　·　导出于 {generatedAt:yyyy-MM-dd HH:mm:ss}（{exportedBy}）").FontColor(ColorMuted).FontSize(8.5f);
                }
            });
        });
    }

    private static void RenderMetrics(ColumnDescriptor column, ShiftHandoverReportDetail report)
    {
        var metrics = report.Metrics;
        var rows = new (string Label, string Value)[]
        {
            ("计划产量", metrics.PlannedQuantity.ToString("N0", CultureInfo.InvariantCulture)),
            ("实际产量", metrics.ActualQuantity.ToString("N0", CultureInfo.InvariantCulture)),
            ("合格数量", metrics.GoodQuantity.ToString("N0", CultureInfo.InvariantCulture)),
            ("不良数量", metrics.DefectQuantity.ToString("N0", CultureInfo.InvariantCulture)),
            ("合格率", (metrics.PassRate * 100).ToString("0.00", CultureInfo.InvariantCulture) + "%"),
            ("未解除报警", metrics.UnresolvedAlarmCount.ToString(CultureInfo.InvariantCulture)),
            ("待上传 MES", metrics.PendingMesCount.ToString(CultureInfo.InvariantCulture)),
        };
        SectionTitle(column, "班次指标");
        column.Item().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.RelativeColumn(1.2f);
                cols.RelativeColumn(2f);
                cols.RelativeColumn(1.2f);
                cols.RelativeColumn(2f);
            });
            for (var index = 0; index < rows.Length; index += 2)
            {
                MetricPair(table, rows[index]);
                if (index + 1 < rows.Length)
                {
                    MetricPair(table, rows[index + 1]);
                }
                else
                {
                    table.Cell().Text("");
                    table.Cell().Text("");
                }
            }
        });
    }

    private static void MetricPair(TableDescriptor table, (string Label, string Value) row)
    {
        table.Cell().Background(ColorHeaderBg).Border(0.5f).BorderColor(ColorBorder).Padding(4)
            .Text(row.Label).SemiBold().FontSize(8.5f);
        table.Cell().Border(0.5f).BorderColor(ColorBorder).Padding(4)
            .Text(row.Value).FontSize(10f).SemiBold();
    }

    private static void RenderSummary(ColumnDescriptor column, ShiftHandoverReportDetail report)
    {
        SectionTitle(column, "自动摘要");
        column.Item().Text(report.AutoSummary).FontSize(9f);
    }

    private static void RenderAnomalies(ColumnDescriptor column, ShiftHandoverReportDetail report)
    {
        SectionTitle(column, "重点异常");
        if (report.Anomalies.Count == 0)
        {
            column.Item().Text("本班未发现需要重点交接的异常。").FontColor(ColorMuted).FontSize(9f);
            return;
        }

        var index = 1;
        foreach (var anomaly in report.Anomalies)
        {
            var number = index++;
            column.Item().Column(item =>
            {
                item.Spacing(1.5f);
                item.Item().Text(text =>
                {
                    text.Span($"{number}. [{anomaly.Kind.Name()}] ").FontColor(ColorWarn).SemiBold().FontSize(9f);
                    text.Span(anomaly.Title).SemiBold().FontSize(9.5f);
                });
                if (!string.IsNullOrWhiteSpace(anomaly.Detail))
                {
                    item.Item().PaddingLeft(14).Text(anomaly.Detail).FontSize(8.5f).FontColor(ColorText);
                }

                if (!string.IsNullOrWhiteSpace(anomaly.LinkUrl))
                {
                    item.Item().PaddingLeft(14).Text(text =>
                    {
                        var label = string.IsNullOrWhiteSpace(anomaly.LinkLabel) ? "追溯链接" : anomaly.LinkLabel;
                        text.Span($"{label}：{anomaly.LinkUrl}").FontColor(ColorMuted).FontSize(7.8f);
                    });
                }
            });
        }
    }

    private static void RenderSupplement(ColumnDescriptor column, ShiftHandoverReportDetail report)
    {
        SectionTitle(column, "人工补充");
        column.Item().Text(string.IsNullOrWhiteSpace(report.ManualSupplement) ? "无" : report.ManualSupplement)
            .FontColor(string.IsNullOrWhiteSpace(report.ManualSupplement) ? ColorMuted : ColorText)
            .FontSize(9f);
    }

    private static void RenderItems(ColumnDescriptor column, ShiftHandoverReportDetail report)
    {
        SectionTitle(column, $"下班交接事项（未完成 {report.OpenItemCount} 项 / 已完成 {report.CompletedItemCount} 项）");
        if (report.Items.Count == 0)
        {
            column.Item().Text("无交接事项。").FontColor(ColorMuted).FontSize(9f);
            return;
        }

        column.Item().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                cols.RelativeColumn(0.8f);
                cols.RelativeColumn(1.2f);
                cols.RelativeColumn(5f);
            });
            table.Header(header =>
            {
                foreach (var label in new[] { "状态", "来源", "交接事项" })
                {
                    header.Cell().Background(ColorHeaderBg).Border(0.5f).BorderColor(ColorBorder).Padding(3)
                        .Text(label).SemiBold().FontSize(8f);
                }
            });
            foreach (var item in report.Items)
            {
                table.Cell().BorderBottom(0.5f).BorderColor(ColorRowLine).PaddingVertical(3).PaddingHorizontal(3)
                    .Text(text => text.Span(item.Status.Name()).FontSize(8f).SemiBold()
                        .FontColor(item.IsOpen ? ColorWarn : ColorGood));
                table.Cell().BorderBottom(0.5f).BorderColor(ColorRowLine).PaddingVertical(3).PaddingHorizontal(3)
                    .Text(OriginText(item)).FontSize(8f);
                table.Cell().BorderBottom(0.5f).BorderColor(ColorRowLine).PaddingVertical(3).PaddingHorizontal(3)
                    .Text(text =>
                    {
                        text.Span(item.Text).FontSize(8.5f);
                        if (!item.IsOpen && !string.IsNullOrWhiteSpace(item.CompletedBy))
                        {
                            text.Span($"（{item.CompletedBy} 于 {item.CompletedAt:MM-dd HH:mm} 完成）").FontColor(ColorMuted).FontSize(7.6f);
                        }

                        if (!string.IsNullOrWhiteSpace(item.LinkUrl))
                        {
                            text.Span($"\n{item.LinkLabel ?? "追溯"}：{item.LinkUrl}").FontColor(ColorMuted).FontSize(7.6f);
                        }
                    });
            }
        });
    }

    private static void RenderAcknowledgement(ColumnDescriptor column, ShiftHandoverReportDetail report)
    {
        SectionTitle(column, "下一班确认接收");
        if (!report.IsAcknowledged)
        {
            column.Item().Text("下一班次尚未确认接收。").FontColor(ColorWarn).FontSize(9f).SemiBold();
            return;
        }

        column.Item().Background("#f0fdf4").Padding(8).Column(box =>
        {
            box.Spacing(2);
            box.Item().Text(text =>
            {
                text.Span($"已由 {report.AcknowledgedBy} 于 {report.AcknowledgedAt:yyyy-MM-dd HH:mm} 确认接收").FontColor(ColorGood).SemiBold().FontSize(9.5f);
            });
            if (!string.IsNullOrWhiteSpace(report.AcknowledgeNote))
            {
                box.Item().Text($"接收备注：{report.AcknowledgeNote}").FontSize(8.8f);
            }
        });
    }

    private static string OriginText(ShiftHandoverItemDetail item)
        => item.Origin == ShiftHandoverItemOrigin.CarriedOver
            ? $"延续自 {item.CarriedOverFromShiftLabel ?? "上一班"}"
            : item.Origin.Name();

    private static void SectionTitle(ColumnDescriptor column, string title)
        => column.Item().PaddingTop(3).Text(title).FontSize(11f).SemiBold();

    private static string ResolveCjkFontFamily()
    {
        foreach (var candidate in CjkFontCandidates)
        {
            var registered = FontManager.GetRegisteredFonts()
                .Any(f => string.Equals(f.FamilyName, candidate, StringComparison.OrdinalIgnoreCase));
            if (registered)
            {
                return candidate;
            }

            var installed = FontManager.GetSystemFonts()
                .Any(f => string.Equals(f.FamilyName, candidate, StringComparison.OrdinalIgnoreCase));
            if (installed)
            {
                return candidate;
            }
        }

        return CjkFont;
    }

    private static void RegisterWindowsCjkFont()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var name in new[] { "msyh.ttc", "msyh.ttf", "simsun.ttc" })
        {
            var path = Path.Combine(windowsDirectory, "Fonts", name);
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                FontManager.RegisterFontFromFile(path);
                return;
            }
            catch
            {
                // 下一个候选字体继续尝试。
            }
        }
    }
}
