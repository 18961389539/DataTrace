using DataTrace.Application.Traceability;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace DataTrace.Web.Services;

/// <summary>
/// 单件产品自动生成的 PDF 质量报告：把产品数字档案的基本信息、工站履历、关键测量、
/// 曲线/检测图片、报警异常、返工复测、MES、物料批次、工艺参数快照与测试设备校准排成 A4 存档文档。
/// </summary>
public static class ProductQualityReportPdfBuilder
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

    static ProductQualityReportPdfBuilder()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.UseSystemFonts = true;
        RegisterWindowsCjkFont();
        _cjkFontFamily = ResolveCjkFontFamily();
    }

    public static string FileName(string serialNo)
    {
        var safe = string.Concat((serialNo ?? "").Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_'));
        if (safe.Length == 0) safe = "product";
        return $"datatrace_product_report_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.pdf";
    }

    public static byte[] Build(ProductDigitalDossier dossier, string generatedBy = "")
    {
        var generatedAt = DateTime.Now;
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(36);
                page.DefaultTextStyle(x => x
                    .FontFamily(_cjkFontFamily)
                    .FontSize(9f).LineHeight(1.4f).FontColor(ColorText));

                page.Footer().AlignCenter().Text(t =>
                {
                    t.Span($"{dossier.SerialNo} 产品数字档案 · 第 ").FontColor(ColorMuted).FontSize(8f);
                    t.CurrentPageNumber().FontColor(ColorMuted).FontSize(8f);
                    t.Span(" / ").FontColor(ColorMuted).FontSize(8f);
                    t.TotalPages().FontColor(ColorMuted).FontSize(8f);
                    t.Span(" 页 · DataTrace").FontColor(ColorMuted).FontSize(8f);
                });

                page.Content().PaddingTop(2).Column(column =>
                {
                    column.Spacing(10);
                    RenderHead(column, dossier, generatedAt, generatedBy);
                    RenderBasicInfo(column, dossier);
                    RenderIntegrityScore(column, dossier);
                    RenderStationHistory(column, dossier);
                    RenderAnomalies(column, dossier);
                    RenderMeasurements(column, dossier);
                    RenderCurvesAndImages(column, dossier);
                    RenderAlarmsAndExceptions(column, dossier);
                    RenderRework(column, dossier);
                    RenderMes(column, dossier);
                    RenderGenealogy(column, dossier);
                    RenderProcessSnapshots(column, dossier);
                    RenderEquipment(column, dossier);
                });
            });
        }).GeneratePdf();
    }

    private static void RenderHead(ColumnDescriptor column, ProductDigitalDossier dossier, DateTime generatedAt, string generatedBy)
    {
        column.Item().Background(ColorHeadBand).Padding(10).Column(head =>
        {
            head.Spacing(3);
            head.Item().Text("单件产品 PDF 质量报告").FontSize(17f).SemiBold();
            head.Item().Text(t =>
            {
                t.Span($"产品 SN {dossier.SerialNo}").FontSize(11f).SemiBold();
                t.Span($"　·　状态 {dossier.BasicInfo.StatusText}").FontColor(ColorMuted).FontSize(8.5f);
                t.Span($"　·　首次判定 {DisplayLabels.JudgementText(dossier.BasicInfo.Judgement.FirstPass)}")
                    .FontColor(ColorMuted).FontSize(8.5f);
                t.Span($"　·　最终判定 {DisplayLabels.JudgementText(dossier.BasicInfo.Judgement.Final)}")
                    .FontColor(dossier.BasicInfo.Judgement.Final switch
                    {
                        Judgement.Ok => ColorGood,
                        Judgement.Ng => ColorBad,
                        _ => ColorMuted
                    }).FontSize(8.5f).SemiBold();
            });
            head.Item().Text(t =>
            {
                t.Span($"生成于 {generatedAt:yyyy-MM-dd HH:mm:ss}").FontColor(ColorMuted).FontSize(8.5f);
                if (!string.IsNullOrWhiteSpace(generatedBy))
                {
                    t.Span($"　·　生成人 {generatedBy}").FontColor(ColorMuted).FontSize(8.5f);
                }

                t.Span($"　·　返工 {dossier.BasicInfo.Judgement.ReworkCount} 次 / 复测 {dossier.BasicInfo.Judgement.RetestCount} 次")
                    .FontColor(ColorMuted).FontSize(8.5f);
            });
        });
    }

    private static void RenderBasicInfo(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        var basic = dossier.BasicInfo;
        var judgement = basic.Judgement;
        Section(column, "1. 基本生产信息");
        RenderTable(column,
            [("字段", 0.9f), ("内容", 3.1f), ("字段", 0.9f), ("内容", 3.1f)],
            [
                new PdfRow(["产品 SN", basic.SerialNo, "型号", JoinNonEmpty(basic.RecipeCode, basic.RecipeName)]),
                new PdfRow(["工单", JoinNonEmpty(basic.WorkOrderCode, basic.WorkOrderModel, "（工单）"), "托盘", basic.PalletCodes.Count == 0 ? "—" : string.Join("、", basic.PalletCodes)]),
                new PdfRow(["开始时间", FormatTime(basic.StartTime), "结束时间", FormatTime(basic.EndTime)]),
                new PdfRow(["生产会话", $"{basic.SessionCount} 个", "采集记录", $"{basic.RecordCount} 条"]),
                new PdfRow(["首次合格结果", DisplayLabels.JudgementText(judgement.FirstPass), "最终合格结果", DisplayLabels.JudgementText(judgement.Final)],
                    AccentColumn: 3,
                    AccentColor: judgement.Final switch { Judgement.Ok => ColorGood, Judgement.Ng => ColorBad, _ => ColorMuted }),
                new PdfRow(["返工次数", $"{judgement.ReworkCount} 次（复测 {judgement.RetestCount} 次）", "返工原因",
                    judgement.ReworkReasons.Count == 0 ? "—" : string.Join("；", judgement.ReworkReasons)]),
                new PdfRow(["判定说明", judgement.Explanation, "状态", basic.StatusText]),
                new PdfRow(["工站异常", dossier.Anomalies.Count == 0 ? "未发现" : $"{dossier.Anomalies.Count} 项",
                    "物料绑定", $"有效 {dossier.ActiveGenealogy.Count} 条 / 历史 {dossier.Genealogy.Count} 条"])
            ]);
    }

    private static void RenderIntegrityScore(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        if (dossier.IntegrityScore is not { } integrity)
        {
            return;
        }

        Section(column, "1.1 追溯链数据完整性评分");
        RenderTable(column,
            [("指标", 1.1f), ("结果", 2.9f), ("指标", 1.1f), ("结果", 2.9f)],
            [
                new PdfRow(["综合评分", $"{integrity.OverallScore} 分（{integrity.Grade}）", "覆盖范围说明", integrity.CoverageStatement],
                    AccentColumn: 1,
                    AccentColor: integrity.OverallScore >= 90 ? ColorGood : integrity.OverallScore >= 60 ? ColorWarn : ColorBad),
                new PdfRow(["工序完成度", $"{integrity.RouteCompletionRate:P0}（{integrity.CompletedStationCount}/{integrity.ExpectedStationCount}）",
                    "已判定 / 仅采集工站", $"{integrity.JudgedStationCount} 个已判定 / {integrity.CollectOnlyStationCount} 个仅采集未判定"]),
                new PdfRow(["缺失工站", integrity.MissingStations.Count == 0 ? "无" : string.Join("、", integrity.MissingStations),
                    "重复采集", integrity.DuplicateStations.Count == 0 ? "无" : string.Join("、", integrity.DuplicateStations)]),
                new PdfRow(["返工次数", $"{integrity.ReworkCount} 次",
                    "关联文件完整度", $"{integrity.AttachmentCompletenessRate:P0}（{integrity.ActualAttachmentCount}/{integrity.ExpectedAttachmentCount}）"]),
                new PdfRow(["MES 同步状态", integrity.MesSyncStatus,
                    "缺口/异常项数", $"{integrity.Issues.Count} 项"])
            ]);

        if (integrity.Issues.Count > 0)
        {
            RenderTable(column,
                [("类别", 0.9f), ("工站", 0.7f), ("原因说明", 2.4f), ("事件定位", 1.3f)],
                integrity.Issues.Take(20).Select(issue => new PdfRow(
                [
                    issue.Category,
                    issue.StationCode,
                    issue.Reason,
                    issue.RecordId is { } rid ? $"{issue.MonthKey ?? "—"} / 记录 #{rid}"
                        : issue.BindingId is { } bid ? $"绑定 #{bid} {(issue.EventIdentity ?? "")}".Trim()
                        : issue.SessionId is { } sid ? $"{issue.MonthKey ?? "—"} / 会话 #{sid}"
                        : issue.EventIdentity ?? "—"
                ])).ToList());
        }
    }

    private static void RenderStationHistory(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "2. 工站生产履历");
        if (dossier.StationHistory.Count == 0)
        {
            Empty(column, "没有生产采集记录。");
            return;
        }

        RenderTable(column,
            [("月库", 0.6f), ("工站", 0.95f), ("阶段", 0.65f), ("触发时间", 1.3f), ("耗时", 0.6f), ("判定", 0.5f), ("结果", 1.1f), ("点位", 0.4f), ("超限", 0.4f), ("曲线", 0.4f)],
            dossier.StationHistory.Select(x => new PdfRow(
                [
                    x.MonthKey,
                    $"{x.StationCode} {x.StationName}",
                    x.ReworkPhase,
                    x.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    x.DurationMs > 0 ? $"{x.DurationMs} ms" : "—",
                    DisplayLabels.JudgementText(x.Judgement),
                    x.ResultText,
                    x.TagCount.ToString(),
                    x.OutOfLimitCount.ToString(),
                    x.CurveCount.ToString()
                ],
                AccentColumn: 5,
                AccentColor: JudgementColor(x.Judgement))).ToList());
    }

    private static void RenderAnomalies(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "3. 跳站 / 漏站 / 重复过站检测");
        if (dossier.Anomalies.Count == 0)
        {
            Empty(column, "未发现跳站、漏站或重复过站异常。");
            return;
        }

        RenderTable(column,
            [("类型", 0.8f), ("工站", 1.3f), ("说明", 4.2f)],
            dossier.Anomalies.Select(x => new PdfRow(
                [DisplayLabels.TraceAnomalyKindText(x.Kind), $"{x.StationCode} {x.StationName}", x.Description],
                AccentColumn: 0,
                AccentColor: x.Kind == TraceAnomalyKind.DuplicateStation ? ColorWarn : ColorBad)).ToList());
    }

    private static void RenderMeasurements(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "4. 关键测量数据");
        if (dossier.Measurements.Count == 0)
        {
            Empty(column, "没有点位测量数据。");
            return;
        }

        RenderTable(column,
            [("工站", 0.85f), ("时间", 1.25f), ("点位", 1.25f), ("测量值", 1.05f), ("规格限", 1.1f), ("结论", 0.6f), ("预警", 0.5f), ("限值来源/规则", 1.1f)],
            dossier.Measurements.Select(x => new PdfRow(
                [
                    x.StationCode,
                    x.TriggerTime.ToString("MM-dd HH:mm:ss"),
                    x.TagName,
                    x.DisplayValue,
                    x.LimitText,
                    x.IsOutOfLimit ? "NG" : x.IsWarning ? "预警" : "OK",
                    x.IsWarning ? "是" : "否",
                    JoinNonEmpty(x.LimitSource ?? "", x.RuleVersion ?? "")
                ],
                AccentColumn: 5,
                AccentColor: x.IsOutOfLimit ? ColorBad : x.IsWarning ? ColorWarn : ColorGood)).ToList());
    }

    private static void RenderCurvesAndImages(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "5. 曲线与检测图片");
        if (dossier.Curves.Count == 0 && dossier.Attachments.Count == 0)
        {
            Empty(column, "没有曲线记录或检测文件。");
            return;
        }

        var rows = new List<PdfRow>();
        foreach (var curve in dossier.Curves)
        {
            var features = curve.Features.Count == 0
                ? ""
                : string.Join("；", curve.Features.Select(f => $"{f.SeriesName}: {f.Summary}"));
            rows.Add(new PdfRow(
            [
                curve.StationCode,
                curve.TriggerTime.ToString("MM-dd HH:mm:ss"),
                "曲线",
                $"{curve.CurveCode} {curve.CurveName}",
                $"{curve.PointCount} 点",
                $"{curve.RelativePath}{(curve.FileSize > 0 ? $"（{curve.FileSize} B）" : "")}",
                features
            ]));
        }

        foreach (var attachment in dossier.Attachments)
        {
            rows.Add(new PdfRow(
            [
                attachment.StationCode,
                attachment.TriggerTime.ToString("MM-dd HH:mm:ss"),
                attachment.Kind,
                attachment.Description,
                attachment.FileSize > 0 ? $"{attachment.FileSize} B" : "—",
                attachment.Path,
                ""
            ]));
        }

        RenderTable(column,
            [("工站", 0.75f), ("时间", 1.1f), ("类型", 0.7f), ("名称/说明", 1.5f), ("点数/大小", 0.8f), ("文件路径", 1.7f), ("特征摘要", 1.7f)],
            rows);
    }

    private static void RenderAlarmsAndExceptions(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "6. 报警与异常");
        var ngRecords = dossier.StationHistory
            .Where(x => x.Judgement == Judgement.Ng || x.ResultCode != DataTrace.Domain.Constants.ResultCodes.Success)
            .ToList();

        if (dossier.Alarms.Count == 0 && dossier.QualityIncidents.Count == 0 && ngRecords.Count == 0)
        {
            Empty(column, "没有报警、质量异常单或 NG 记录。");
            return;
        }

        if (dossier.Alarms.Count > 0)
        {
            column.Item().Text("设备/系统报警").FontSize(9.5f).SemiBold();
            RenderTable(column,
                [("时间", 1.2f), ("报警键", 1.1f), ("等级", 0.6f), ("状态", 0.9f), ("次数", 0.45f), ("工站", 0.8f), ("消息", 2.4f)],
                dossier.Alarms.Select(x => new PdfRow(
                    [
                        x.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        x.Key,
                        x.Severity.ToString(),
                        x.StateText,
                        x.OccurrenceCount.ToString(),
                        string.IsNullOrWhiteSpace(x.StationCode) ? "—" : x.StationCode,
                        x.Message
                    ],
                    AccentColumn: 2,
                    AccentColor: x.Severity == AlarmSeverity.Critical ? ColorBad : x.Severity == AlarmSeverity.High ? ColorWarn : ColorMuted)).ToList());
        }

        if (dossier.QualityIncidents.Count > 0)
        {
            column.Item().PaddingTop(3).Text("质量异常单").FontSize(9.5f).SemiBold();
            RenderTable(column,
                [("单号", 1.1f), ("标题", 2.3f), ("工站", 0.75f), ("状态", 0.85f), ("严重度", 0.7f), ("创建时间", 1.2f)],
                dossier.QualityIncidents.Select(x => new PdfRow(
                [
                    x.IncidentNumber,
                    x.Title,
                    string.IsNullOrWhiteSpace(x.StationCode) ? "—" : x.StationCode,
                    DisplayLabels.QualityIncidentStatusText(x.Status),
                    x.Severity.ToString(),
                    x.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss")
                ])).ToList());
        }

        if (ngRecords.Count > 0)
        {
            column.Item().PaddingTop(3).Text("NG / 异常记录").FontSize(9.5f).SemiBold();
            RenderTable(column,
                [("时间", 1.2f), ("工站", 0.9f), ("结果", 1.2f), ("判定", 0.55f), ("错误/说明", 2.6f)],
                ngRecords.Select(x => new PdfRow(
                [
                    x.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    $"{x.StationCode} {x.StationName}",
                    x.ResultText,
                    DisplayLabels.JudgementText(x.Judgement),
                    string.IsNullOrWhiteSpace(x.ErrorMessage) ? "—" : x.ErrorMessage!
                ],
                AccentColumn: 3,
                AccentColor: JudgementColor(x.Judgement))).ToList());
        }
    }

    private static void RenderRework(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "7. 返工与复测");
        var summary = dossier.BasicInfo.Judgement;
        column.Item().Text(summary.Explanation).FontColor(ColorMuted).FontSize(8.5f);
        if (dossier.ReworkRecords.Count == 0)
        {
            Empty(column, "没有返工或复测登记。");
            return;
        }

        RenderTable(column,
            [("类型", 0.6f), ("工站", 0.75f), ("发生时间", 1.25f), ("原因", 2.1f), ("结论", 0.7f), ("登记人", 0.75f), ("备注/关联记录", 1.6f)],
            dossier.ReworkRecords.Select(x => new PdfRow(
            [
                DisplayLabels.ProductReworkKindText(x.Kind),
                string.IsNullOrWhiteSpace(x.StationCode) ? "整机" : x.StationCode,
                x.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss"),
                x.Reason,
                DisplayLabels.ProductReworkResultText(x.Result),
                x.Operator,
                JoinNonEmpty(x.Remark ?? "", x.CollectMonthKey is null ? "" : $"记录 {x.CollectMonthKey}/{x.CollectRecordId}")
            ],
                AccentColumn: 4,
                AccentColor: x.Result switch { ProductReworkResult.Ok => ColorGood, ProductReworkResult.Ng => ColorBad, _ => ColorWarn })).ToList());
    }

    private static void RenderMes(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "8. MES 上传记录");
        if (dossier.MesUploads.Count == 0)
        {
            Empty(column, "没有 MES 上传记录（未启用 MES 或尚未入队）。");
            return;
        }

        RenderTable(column,
            [("月库/会话", 0.95f), ("事件号", 1.3f), ("消息类型", 0.75f), ("状态", 0.9f), ("尝试", 0.45f), ("创建时间", 1.2f), ("最近尝试", 1.2f), ("回执号", 0.8f)],
            dossier.MesUploads.Select(x => new PdfRow(
            [
                $"{x.MonthKey}/S{x.SessionId}",
                x.EventId ?? "—",
                x.MessageType,
                x.StatusText,
                x.AttemptCount.ToString(),
                x.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                x.LastAttemptAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—",
                x.CustomerReceiptNo ?? "—"
            ],
                AccentColumn: 3,
                AccentColor: x.Status switch
                {
                    MesOutboxStatus.Sent or MesOutboxStatus.Booked => ColorGood,
                    MesOutboxStatus.BusinessRejected or MesOutboxStatus.DeadLetter => ColorBad,
                    _ => ColorWarn
                })).ToList());
    }

    private static void RenderGenealogy(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "9. 物料与零部件批次");
        if (dossier.Genealogy.Count == 0)
        {
            Empty(column, "没有零部件绑定记录。");
            return;
        }

        RenderTable(column,
            [("状态", 0.65f), ("零部件 SN", 1.1f), ("批次", 1.0f), ("物料号", 0.95f), ("名称/供应商", 1.35f), ("工站", 0.65f), ("绑定时间/人", 1.25f), ("拆解信息", 1.45f)],
            dossier.Genealogy.Select(x => new PdfRow(
            [
                x.IsActive ? "有效" : "已拆解",
                string.IsNullOrWhiteSpace(x.ComponentSerialNo) ? "—" : x.ComponentSerialNo,
                string.IsNullOrWhiteSpace(x.ComponentBatchNo) ? "—" : x.ComponentBatchNo,
                string.IsNullOrWhiteSpace(x.ComponentPartNo) ? "—" : x.ComponentPartNo,
                JoinNonEmpty(x.ComponentName, x.Supplier),
                string.IsNullOrWhiteSpace(x.StationCode) ? "—" : x.StationCode,
                $"{x.BoundAt:yyyy-MM-dd HH:mm} / {x.BoundBy}",
                x.IsActive ? "—" : $"{x.UnboundAt:yyyy-MM-dd HH:mm} {x.UnboundBy}；{x.UnbindReason}"
            ],
                AccentColumn: 0,
                AccentColor: x.IsActive ? ColorGood : ColorMuted)).ToList());
    }

    private static void RenderProcessSnapshots(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "10. 工艺参数历史快照");
        if (dossier.ProcessSnapshots.Count == 0)
        {
            Empty(column, "没有工艺参数快照。");
            return;
        }

        foreach (var snapshot in dossier.ProcessSnapshots)
        {
            column.Item().PaddingTop(2).Text(t =>
            {
                t.Span($"{snapshot.StationCode} {snapshot.StationName} · {snapshot.TriggerTime:yyyy-MM-dd HH:mm:ss}").SemiBold().FontSize(8.5f);
                t.Span($"　型号 {snapshot.RecipeCode}　配置修订 {(snapshot.ConfigurationRevisionId?.ToString() ?? "—")}").FontColor(ColorMuted).FontSize(8f);
            });
            if (!string.IsNullOrWhiteSpace(snapshot.SessionRecipeSnapshot))
            {
                column.Item().Text($"规则快照：{snapshot.SessionRecipeSnapshot}").FontColor(ColorMuted).FontSize(7.5f);
            }

            if (snapshot.Parameters.Count == 0)
            {
                column.Item().PaddingLeft(6).Text("该记录没有工艺点位快照。").FontColor(ColorMuted).FontSize(8f);
                continue;
            }

            RenderTable(column,
                [("点位", 1.6f), ("值", 1.2f), ("规格限", 1.4f), ("规则版本/来源", 1.3f), ("数据质量", 0.9f)],
                snapshot.Parameters.Select(p => new PdfRow(
                    [p.TagName, p.DisplayValue, p.LimitText, JoinNonEmpty(p.RuleVersion ?? "", p.LimitSource ?? ""), p.Quality ?? ""],
                    AccentColumn: 1,
                    AccentColor: p.IsOutOfLimit ? ColorBad : p.IsWarning ? ColorWarn : ColorText)).ToList());
        }
    }

    private static void RenderEquipment(ColumnDescriptor column, ProductDigitalDossier dossier)
    {
        Section(column, "11. 测试设备与校准信息");
        if (dossier.Equipment.Count == 0)
        {
            Empty(column, "该产品经过的工站尚未登记测试设备或校准信息。");
            return;
        }

        RenderTable(column,
            [("设备编号", 0.95f), ("名称", 1.3f), ("工站", 0.65f), ("型号", 1.0f), ("校准日期", 0.95f), ("下次校准", 0.95f), ("状态", 0.85f), ("证书/机构", 1.4f)],
            dossier.Equipment.Select(x => new PdfRow(
            [
                x.Equipment.Code,
                x.Equipment.Name,
                string.IsNullOrWhiteSpace(x.Equipment.StationCode) ? "通用" : x.Equipment.StationCode,
                x.Equipment.Model,
                x.Equipment.CalibrationDate?.ToString("yyyy-MM-dd") ?? "—",
                x.Equipment.NextCalibrationDueAt?.ToString("yyyy-MM-dd") ?? "—",
                DisplayLabels.EquipmentCalibrationStatusText(x.Status),
                JoinNonEmpty(x.Equipment.CalibrationCertificateNo ?? "", x.Equipment.CalibrationAgency ?? "")
            ],
                AccentColumn: 6,
                AccentColor: x.Status switch
                {
                    EquipmentCalibrationStatus.Valid => ColorGood,
                    EquipmentCalibrationStatus.ExpiringSoon => ColorWarn,
                    EquipmentCalibrationStatus.Expired => ColorBad,
                    _ => ColorMuted
                })).ToList());
    }

    // ---------- 排版辅助 ----------

    private sealed record PdfRow(IReadOnlyList<string> Cells, int? AccentColumn = null, string? AccentColor = null);

    private static void Section(ColumnDescriptor column, string title)
        => column.Item().PaddingTop(4).Text(title).FontSize(12f).SemiBold();

    private static void Empty(ColumnDescriptor column, string text)
        => column.Item().Text(text).FontColor(ColorMuted).FontSize(8.5f);

    private static void RenderTable(ColumnDescriptor column, (string Label, float Width)[] columns, IReadOnlyList<PdfRow> rows)
    {
        column.Item().Table(table =>
        {
            table.ColumnsDefinition(cols =>
            {
                foreach (var (_, width) in columns)
                {
                    cols.RelativeColumn(width);
                }
            });

            table.Header(header =>
            {
                foreach (var (label, _) in columns)
                {
                    header.Cell().Background(ColorHeaderBg).Border(0.5f).BorderColor(ColorBorder).Padding(3)
                        .Text(t => t.Span(label).SemiBold().FontSize(8f));
                }
            });

            foreach (var row in rows)
            {
                for (var i = 0; i < row.Cells.Count; i++)
                {
                    var cell = table.Cell().BorderBottom(0.5f).BorderColor(ColorRowLine)
                        .PaddingVertical(2.5f).PaddingHorizontal(3);
                    var value = string.IsNullOrEmpty(row.Cells[i]) ? "—" : row.Cells[i];
                    if (row.AccentColumn == i && !string.IsNullOrEmpty(row.AccentColor))
                    {
                        cell.Text(t => t.Span(value).FontSize(8f).SemiBold().FontColor(row.AccentColor));
                    }
                    else
                    {
                        cell.Text(t => t.Span(value).FontSize(8f));
                    }
                }
            }
        });
    }

    private static string JoinNonEmpty(params string[] parts)
    {
        var values = parts.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        return values.Length == 0 ? "—" : string.Join(" · ", values);
    }

    private static string FormatTime(DateTime? value)
        => value is { } time ? time.ToString("yyyy-MM-dd HH:mm:ss") : "—";

    private static string JudgementColor(Judgement judgement) => judgement switch
    {
        Judgement.Ok => ColorGood,
        Judgement.Ng => ColorBad,
        _ => ColorMuted
    };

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
                // 试下一个候选；全失败时交给生成阶段的缺字体异常兜底。
            }
        }
    }
}
