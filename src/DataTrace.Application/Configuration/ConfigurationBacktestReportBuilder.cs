using System.Globalization;
using System.Net;
using System.Text;

namespace DataTrace.Application.Configuration;

/// <summary>回测报告导出：HTML 可读报告与 CSV 明细（含汇总、变更项、判定变化、无法回测、原配置差异）。</summary>
public static class ConfigurationBacktestReportBuilder
{
    public static string BuildFileName(ConfigurationBacktestResult result, string extension)
    {
        var stamp = result.GeneratedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"config-backtest-v{result.BaseVersion}-to-v{result.CandidateVersion}-{stamp}.{extension}";
    }

    public static string BuildCsv(ConfigurationBacktestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var sb = new StringBuilder();
        void Row(params string?[] cells)
        {
            sb.AppendLine(string.Join(",", cells.Select(c => Csv(c))));
        }

        Row("配置修改历史数据回测报告");
        Row("生成时间", result.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Row("时间范围", $"{result.From:yyyy-MM-dd HH:mm:ss} ~ {result.To:yyyy-MM-dd HH:mm:ss}");
        Row("筛选条件", result.FilterSummary);
        Row("原配置版本", $"v{result.BaseVersion}", "摘要", ShortHash(result.BaseContentHash));
        Row("候选配置版本", $"v{result.CandidateVersion}", "摘要", ShortHash(result.CandidateContentHash), "草稿ID", result.CandidateDraftId?.ToString(CultureInfo.InvariantCulture) ?? "");
        Row("是否截断", result.Truncated ? "是" : "否");
        Row("原始配置按记录修订还原条数", result.RecordsUsingCapturedRevision.ToString(CultureInfo.InvariantCulture));
        Row("原始配置回退基准快照条数", result.RecordsUsingBaseSnapshot.ToString(CultureInfo.InvariantCulture));
        Row("支持的回测变更类型", string.Join("；", result.SupportedChangeTypes));
        Row("声明", result.Disclaimer);
        Row();

        Row("【汇总指标】");
        Row("指标", "原配置", "新配置");
        Row("样本数量", result.Metrics.SampleCount.ToString(CultureInfo.InvariantCulture), result.Metrics.SampleCount.ToString(CultureInfo.InvariantCulture));
        Row("可回测数量", result.Metrics.EvaluatedCount.ToString(CultureInfo.InvariantCulture), result.Metrics.EvaluatedCount.ToString(CultureInfo.InvariantCulture));
        Row("无法回测数量", result.Metrics.UnbacktestableCount.ToString(CultureInfo.InvariantCulture), result.Metrics.UnbacktestableCount.ToString(CultureInfo.InvariantCulture));
        Row("合格数量", result.Metrics.OriginalPassCount.ToString(CultureInfo.InvariantCulture), result.Metrics.NewPassCount.ToString(CultureInfo.InvariantCulture));
        Row("不合格数量", result.Metrics.OriginalFailCount.ToString(CultureInfo.InvariantCulture), result.Metrics.NewFailCount.ToString(CultureInfo.InvariantCulture));
        Row("合格率", Percent(result.Metrics.OriginalPassRate), Percent(result.Metrics.NewPassRate));
        Row("新增不良", "—", result.Metrics.NewDefects.ToString(CultureInfo.InvariantCulture));
        Row("修复不良", result.Metrics.FixedDefects.ToString(CultureInfo.InvariantCulture), "—");
        Row("判定变化数量", "—", result.Metrics.VerdictChangedCount.ToString(CultureInfo.InvariantCulture));
        Row("判定变化比例", "—", Percent(result.Metrics.VerdictChangedRate));
        Row("原配置与实际判定一致率", Percent(result.Metrics.OriginalConsistencyRate), "差异条数", result.Metrics.OriginalMismatchCount.ToString(CultureInfo.InvariantCulture));
        if (result.Metrics.UnbacktestableReasons.Count > 0)
        {
            Row("无法回测原因分布", string.Join("；", result.Metrics.UnbacktestableReasons
                .OrderBy(p => p.Key)
                .Select(p => $"{ConfigurationBacktestText.UnbacktestableReasonText(p.Key)} {p.Value} 条")));
        }

        Row();
        if (result.Warnings.Count > 0)
        {
            Row("【提示】");
            foreach (var warning in result.Warnings)
            {
                Row(warning);
            }

            Row();
        }

        if (result.ValidationErrors.Count > 0)
        {
            Row("【候选配置校验问题】");
            foreach (var error in result.ValidationErrors)
            {
                Row(error);
            }

            Row();
        }

        Row("【配置变更】");
        Row("类别", "变更类型", "对象类型", "对象", "字段", "原值", "新值", "是否支持回测");
        foreach (var change in result.Changes)
        {
            Row(
                change.CategoryLabel,
                KindText(change.ChangeKind),
                change.EntityType,
                change.DisplayName,
                change.FieldLabel ?? change.Field ?? "",
                change.Before ?? "",
                change.After ?? "",
                change.Supported ? "是" : "否");
        }

        Row();
        Row("【判定变化记录】");
        Row("触发时间", "月库", "记录ID", "序列号", "托盘码", "工站", "型号", "工单", "实际判定", "原配置复测", "新配置复测", "变化方向", "变化原因", "关联修订", "点位明细");
        foreach (var record in result.ChangedRecords)
        {
            Row(
                record.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                record.MonthKey,
                record.RecordId.ToString(CultureInfo.InvariantCulture),
                record.SerialNo,
                record.PalletCode,
                record.StationCode,
                record.RecipeCode,
                record.WorkOrderCode ?? record.WorkOrderId?.ToString(CultureInfo.InvariantCulture) ?? "",
                JudgementText(record.ActualJudgement),
                ConfigurationBacktestText.VerdictText(record.OriginalVerdict),
                ConfigurationBacktestText.VerdictText(record.NewVerdict),
                ConfigurationBacktestText.OutcomeText(record.Outcome),
                record.ChangeReason,
                record.OriginalConfigurationRevisionId?.ToString(CultureInfo.InvariantCulture) ?? "",
                BuildTagDigest(record));
        }

        Row();
        Row("【无法回测记录】");
        Row("触发时间", "月库", "记录ID", "序列号", "托盘码", "工站", "型号", "工单", "原因分类", "原因明细");
        foreach (var record in result.UnbacktestableRecords)
        {
            Row(
                record.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                record.MonthKey,
                record.RecordId.ToString(CultureInfo.InvariantCulture),
                record.SerialNo,
                record.PalletCode,
                record.StationCode,
                record.RecipeCode,
                record.WorkOrderCode ?? record.WorkOrderId?.ToString(CultureInfo.InvariantCulture) ?? "",
                string.Join("；", record.UnbacktestableReasons.Select(ConfigurationBacktestText.UnbacktestableReasonText)),
                string.Join("；", record.UnbacktestableDetails));
        }

        Row();
        Row("【原配置回测与实际判定差异记录】");
        Row("触发时间", "月库", "记录ID", "序列号", "工站", "型号", "实际判定", "结果码", "原配置复测", "差异原因", "点位明细");
        foreach (var record in result.OriginalMismatchRecords)
        {
            Row(
                record.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                record.MonthKey,
                record.RecordId.ToString(CultureInfo.InvariantCulture),
                record.SerialNo,
                record.StationCode,
                record.RecipeCode,
                JudgementText(record.ActualJudgement),
                $"{record.ResultCode} {DataTrace.Domain.Constants.ResultCodes.Describe(record.ResultCode)}",
                ConfigurationBacktestText.VerdictText(record.OriginalVerdict),
                record.ActualMismatchReason ?? "",
                BuildTagDigest(record));
        }

        return sb.ToString();
    }

    public static string BuildHtml(ConfigurationBacktestResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var sb = new StringBuilder();
        var m = result.Metrics;
        sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"/><title>配置修改历史数据回测报告</title>");
        sb.AppendLine("<style>body{font-family:'Segoe UI','Microsoft YaHei',sans-serif;margin:24px;color:#1f2937;background:#f8fafc;}h1{font-size:22px;margin:0 0 8px;}h2{font-size:16px;margin:22px 0 8px;border-left:4px solid #2563eb;padding-left:8px;}table{border-collapse:collapse;width:100%;background:#fff;margin:8px 0 16px;font-size:13px;}th,td{border:1px solid #e2e8f0;padding:6px 8px;text-align:left;vertical-align:top;}th{background:#f1f5f9;font-weight:600;}code{font-size:12px;color:#475569;}.meta td:first-child{width:160px;color:#475569;background:#f8fafc;}.banner{background:#fff7ed;border:1px solid #fdba74;color:#9a3412;padding:10px 12px;border-radius:6px;margin:10px 0;}.warn{color:#b45309;}.bad{color:#b91c1c;font-weight:600;}.ok{color:#15803d;}details{margin:4px 0;}summary{cursor:pointer;color:#1d4ed8;}.small{font-size:12px;color:#64748b;}</style></head><body>");
        sb.AppendLine("<h1>配置修改历史数据回测报告</h1>");
        sb.AppendLine($"<div class=\"banner\">{E(result.Disclaimer)}</div>");
        sb.AppendLine("<table class=\"meta\">");
        MetaRow(sb, "生成时间", result.GeneratedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        MetaRow(sb, "时间范围", $"{result.From:yyyy-MM-dd HH:mm:ss} ~ {result.To:yyyy-MM-dd HH:mm:ss}");
        MetaRow(sb, "筛选条件", result.FilterSummary);
        MetaRow(sb, "原配置", $"v{result.BaseVersion}（摘要 {ShortHash(result.BaseContentHash)}；按记录绑定修订还原 {result.RecordsUsingCapturedRevision} 条，回退基准快照 {result.RecordsUsingBaseSnapshot} 条）");
        MetaRow(sb, "候选配置", $"v{result.CandidateVersion}（摘要 {ShortHash(result.CandidateContentHash)}）{(result.CandidateDraftId is { } draft ? $"；草稿 #{draft}" : "")}");
        MetaRow(sb, "支持的回测变更", string.Join("、", result.SupportedChangeTypes));
        if (result.Truncated)
        {
            MetaRow(sb, "截断提示", "匹配记录数超过单次上限，本次仅处理最近的记录，请缩小筛选范围。");
        }

        sb.AppendLine("</table>");

        foreach (var warning in result.Warnings)
        {
            sb.AppendLine($"<div class=\"warn\">提示：{E(warning)}</div>");
        }

        if (result.ValidationErrors.Count > 0)
        {
            sb.AppendLine("<h2>候选配置校验问题</h2><ul>");
            foreach (var error in result.ValidationErrors)
            {
                sb.AppendLine($"<li>{E(error)}</li>");
            }

            sb.AppendLine("</ul>");
        }

        sb.AppendLine("<h2>指标对比</h2><table><thead><tr><th>指标</th><th>原配置</th><th>新配置</th></tr></thead><tbody>");
        MetricRow(sb, "样本数量", m.SampleCount.ToString(CultureInfo.InvariantCulture), m.SampleCount.ToString(CultureInfo.InvariantCulture));
        MetricRow(sb, "可回测数量", m.EvaluatedCount.ToString(CultureInfo.InvariantCulture), m.EvaluatedCount.ToString(CultureInfo.InvariantCulture));
        MetricRow(sb, "无法回测数量", m.UnbacktestableCount.ToString(CultureInfo.InvariantCulture), m.UnbacktestableCount.ToString(CultureInfo.InvariantCulture));
        MetricRow(sb, "合格数量", m.OriginalPassCount.ToString(CultureInfo.InvariantCulture), m.NewPassCount.ToString(CultureInfo.InvariantCulture));
        MetricRow(sb, "不合格数量", m.OriginalFailCount.ToString(CultureInfo.InvariantCulture), m.NewFailCount.ToString(CultureInfo.InvariantCulture));
        MetricRow(sb, "合格率", Percent(m.OriginalPassRate), Percent(m.NewPassRate));
        MetricRow(sb, "新增不良", "—", m.NewDefects.ToString(CultureInfo.InvariantCulture));
        MetricRow(sb, "修复不良", m.FixedDefects.ToString(CultureInfo.InvariantCulture), "—");
        MetricRow(sb, "判定变化比例", "—", $"{Percent(m.VerdictChangedRate)}（{m.VerdictChangedCount} 条）");
        MetricRow(sb, "原配置回测与实际判定一致率", Percent(m.OriginalConsistencyRate), $"{m.OriginalMismatchCount} 条差异");
        if (m.UnbacktestableReasons.Count > 0)
        {
            var distribution = string.Join("；", m.UnbacktestableReasons.OrderBy(p => p.Key)
                .Select(p => $"{ConfigurationBacktestText.UnbacktestableReasonText(p.Key)}：{p.Value} 条"));
            MetricRow(sb, "无法回测原因分布", distribution, distribution);
        }

        sb.AppendLine("</tbody></table>");

        sb.AppendLine("<h2>配置变更项</h2>");
        if (result.Changes.Count == 0)
        {
            sb.AppendLine("<p class=\"small\">未检测到判定相关的配置变更。</p>");
        }
        else
        {
            sb.AppendLine("<table><thead><tr><th>类别</th><th>变更</th><th>对象</th><th>字段</th><th>原值</th><th>新值</th><th>支持回测</th></tr></thead><tbody>");
            foreach (var change in result.Changes)
            {
                sb.AppendLine($"<tr><td>{E(change.CategoryLabel)}</td><td>{E(KindText(change.ChangeKind))}</td><td>{E(change.DisplayName)}</td><td>{E(change.FieldLabel ?? change.Field ?? "")}</td><td>{E(change.Before ?? "")}</td><td>{E(change.After ?? "")}</td><td>{(change.Supported ? "是" : "<span class=\"warn\">否</span>")}</td></tr>");
            }

            sb.AppendLine("</tbody></table>");
        }

        sb.AppendLine($"<h2>判定发生变化的记录（{result.ChangedRecords.Count} 条）</h2>");
        AppendRecordTable(sb, result.ChangedRecords, includeChangeReason: true);

        sb.AppendLine($"<h2>无法回测的记录（{result.UnbacktestableRecords.Count} 条）</h2>");
        AppendUnbacktestableTable(sb, result.UnbacktestableRecords);

        sb.AppendLine($"<h2>原配置回测结果与实际判定差异（{result.OriginalMismatchRecords.Count} 条）</h2>");
        AppendMismatchTable(sb, result.OriginalMismatchRecords);

        sb.AppendLine($"<p class=\"small\">本报告由系统自动生成，仅用于配置修改影响评估；实际发布前仍需独立确认。</p></body></html>");
        return sb.ToString();
    }

    private static void AppendRecordTable(StringBuilder sb, IReadOnlyList<ConfigurationBacktestRecordResult> records, bool includeChangeReason)
    {
        if (records.Count == 0)
        {
            sb.AppendLine("<p class=\"small\">无</p>");
            return;
        }

        sb.AppendLine("<table><thead><tr><th>触发时间</th><th>记录ID</th><th>序列号/托盘</th><th>工站/型号/工单</th><th>实际</th><th>原配置</th><th>新配置</th><th>方向</th><th>说明</th><th>点位/曲线明细</th></tr></thead><tbody>");
        foreach (var r in records)
        {
            var directionClass = r.Outcome == ConfigurationBacktestOutcome.OkToNg ? "bad" : r.Outcome == ConfigurationBacktestOutcome.NgToOk ? "ok" : "";
            sb.Append($"<tr><td>{r.TriggerTime:yyyy-MM-dd HH:mm:ss}</td><td>{r.RecordId}（{E(r.MonthKey)}）</td><td>{E(r.SerialNo)}<br/>{E(r.PalletCode)}</td>");
            sb.Append($"<td>{E(r.StationCode)}<br/>{E(r.RecipeCode)}<br/>{E(r.WorkOrderCode ?? r.WorkOrderId?.ToString(CultureInfo.InvariantCulture) ?? "")}</td>");
            sb.Append($"<td>{E(JudgementText(r.ActualJudgement))}</td><td>{E(ConfigurationBacktestText.VerdictText(r.OriginalVerdict))}</td><td>{E(ConfigurationBacktestText.VerdictText(r.NewVerdict))}</td>");
            sb.Append($"<td class=\"{directionClass}\">{E(ConfigurationBacktestText.OutcomeText(r.Outcome))}</td>");
            sb.Append($"<td>{(includeChangeReason ? E(r.ChangeReason) : "")}</td><td>{BuildDetailHtml(r)}</td></tr>");
        }

        sb.AppendLine("</tbody></table>");
    }

    private static void AppendUnbacktestableTable(StringBuilder sb, IReadOnlyList<ConfigurationBacktestRecordResult> records)
    {
        if (records.Count == 0)
        {
            sb.AppendLine("<p class=\"small\">无</p>");
            return;
        }

        sb.AppendLine("<table><thead><tr><th>触发时间</th><th>记录ID</th><th>序列号/托盘</th><th>工站/型号/工单</th><th>无法回测原因</th></tr></thead><tbody>");
        foreach (var r in records)
        {
            var reasons = string.Join("；", r.UnbacktestableReasons.Select(ConfigurationBacktestText.UnbacktestableReasonText));
            var details = string.Join("<br/>", r.UnbacktestableDetails.Select(E));
            sb.AppendLine($"<tr><td>{r.TriggerTime:yyyy-MM-dd HH:mm:ss}</td><td>{r.RecordId}（{E(r.MonthKey)}）</td><td>{E(r.SerialNo)}<br/>{E(r.PalletCode)}</td><td>{E(r.StationCode)}<br/>{E(r.RecipeCode)}<br/>{E(r.WorkOrderCode ?? r.WorkOrderId?.ToString(CultureInfo.InvariantCulture) ?? "")}</td><td>{E(reasons)}<br/><span class=\"small\">{details}</span></td></tr>");
        }

        sb.AppendLine("</tbody></table>");
    }

    private static void AppendMismatchTable(StringBuilder sb, IReadOnlyList<ConfigurationBacktestRecordResult> records)
    {
        if (records.Count == 0)
        {
            sb.AppendLine("<p class=\"small\">无（原配置回测结果与实际判定一致）</p>");
            return;
        }

        sb.AppendLine("<table><thead><tr><th>触发时间</th><th>记录ID</th><th>序列号/托盘</th><th>工站/型号</th><th>实际判定/结果码</th><th>原配置复测</th><th>差异原因</th><th>点位明细</th></tr></thead><tbody>");
        foreach (var r in records)
        {
            var resultCode = $"{r.ResultCode} {DataTrace.Domain.Constants.ResultCodes.Describe(r.ResultCode)}";
            sb.AppendLine($"<tr><td>{r.TriggerTime:yyyy-MM-dd HH:mm:ss}</td><td>{r.RecordId}（{E(r.MonthKey)}）</td><td>{E(r.SerialNo)}<br/>{E(r.PalletCode)}</td><td>{E(r.StationCode)}<br/>{E(r.RecipeCode)}</td><td>{E(JudgementText(r.ActualJudgement))}<br/><span class=\"small\">{E(resultCode)}</span></td><td>{E(ConfigurationBacktestText.VerdictText(r.OriginalVerdict))}</td><td>{E(r.ActualMismatchReason ?? "")}</td><td>{BuildDetailHtml(r)}</td></tr>");
        }

        sb.AppendLine("</tbody></table>");
    }

    private static string BuildDetailHtml(ConfigurationBacktestRecordResult record)
    {
        var sb = new StringBuilder();
        if (record.Tags.Count > 0)
        {
            sb.AppendLine("<details open><summary>点位判定明细</summary><table><thead><tr><th>点位</th><th>原值/原判定</th><th>新值/新判定</th><th>原限值</th><th>新限值</th><th>说明</th></tr></thead><tbody>");
            foreach (var tag in record.Tags)
            {
                sb.AppendLine($"<tr><td>{E(tag.TagName)}</td><td>{E(tag.OldValue)} / {E(TokenText(tag.OldVerdict))}</td><td>{E(tag.NewValue)} / {E(TokenText(tag.NewVerdict))}</td><td>{E(tag.OldLimits ?? "")}</td><td>{E(tag.NewLimits ?? "")}</td><td>{E(tag.Detail ?? "")}</td></tr>");
            }

            sb.AppendLine("</tbody></table></details>");
        }

        if (record.Curves.Count > 0)
        {
            sb.AppendLine("<details open><summary>曲线判据明细</summary><table><thead><tr><th>曲线/序列</th><th>原判定</th><th>新判定</th><th>原因</th></tr></thead><tbody>");
            foreach (var curve in record.Curves)
            {
                var reason = string.Join("；", new[] { curve.OldReason, curve.NewReason }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
                sb.AppendLine($"<tr><td>{E(curve.CurveCode)}/{E(curve.SeriesName)}</td><td>{E(TokenText(curve.OldVerdict))}</td><td>{E(TokenText(curve.NewVerdict))}</td><td>{E(reason)}</td></tr>");
            }

            sb.AppendLine("</tbody></table></details>");
        }

        return sb.Length == 0 ? "—" : sb.ToString();
    }

    private static string BuildTagDigest(ConfigurationBacktestRecordResult record)
    {
        var parts = new List<string>();
        foreach (var tag in record.Tags)
        {
            parts.Add($"{tag.TagName}: {tag.OldValue}/{TokenText(tag.OldVerdict)} → {tag.NewValue}/{TokenText(tag.NewVerdict)}");
        }

        foreach (var curve in record.Curves)
        {
            parts.Add($"{curve.CurveCode}/{curve.SeriesName}: {TokenText(curve.OldVerdict)} → {TokenText(curve.NewVerdict)}");
        }

        return string.Join("；", parts);
    }

    private static void MetaRow(StringBuilder sb, string label, string value)
        => sb.AppendLine($"<tr><td>{E(label)}</td><td>{E(value)}</td></tr>");

    private static void MetricRow(StringBuilder sb, string label, string oldValue, string newValue)
        => sb.AppendLine($"<tr><td>{E(label)}</td><td>{E(oldValue)}</td><td>{E(newValue)}</td></tr>");

    private static string Percent(double ratio)
        => (ratio * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string JudgementText(DataTrace.Domain.Enums.Judgement judgement) => judgement switch
    {
        DataTrace.Domain.Enums.Judgement.Ok => "合格",
        DataTrace.Domain.Enums.Judgement.Ng => "不合格",
        _ => "未判定"
    };

    private static string TokenText(string token)
        => token == "—" ? "—" : ConfigurationBacktestText.VerdictTokenText(token);

    private static string KindText(string kind) => kind switch
    {
        "Added" => "新增",
        "Removed" => "删除",
        _ => "修改"
    };

    private static string ShortHash(string hash) => hash.Length <= 12 ? hash : hash[..12];

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static string Csv(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        if (text.Contains('"') || text.Contains(',') || text.Contains('\n') || text.Contains('\r'))
        {
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        return text;
    }
}
