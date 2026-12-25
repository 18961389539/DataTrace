using System.Globalization;
using System.Net;
using System.Text;

namespace DataTrace.Application.Runtime.CollectionReplay;

public static class CollectionReplayReportBuilder
{
    public static string BuildFileName(PlcSessionReplayResult result, string extension)
    {
        ArgumentNullException.ThrowIfNull(result);
        var stamp = result.ReplayedAtUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        return $"collection-replay-v{result.BaselineVersion}-to-v{result.CandidateVersion}-{stamp}.{extension}";
    }

    public static string BuildCsv(PlcSessionReplayResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var sb = new StringBuilder();
        void Row(params string?[] cells) => sb.AppendLine(string.Join(",", cells.Select(Csv)));

        Row("真实采集数据回放审查报告");
        Row("报告ID", result.ReportId);
        Row("录制会话", result.RecordingName, result.RecordingId);
        Row("回放时间(UTC)", result.ReplayedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        Row("基线配置版本", $"v{result.BaselineVersion}");
        Row("候选配置版本", $"v{result.CandidateVersion}", "草稿ID", result.CandidateDraftId?.ToString(CultureInfo.InvariantCulture) ?? "");
        Row("写入模式", result.WriteMode, "是否只读", result.IsReadOnly ? "是（不写生产库）" : "否");
        Row("网络延迟模拟", result.SimulateLatency ? "开启" : "关闭", "异常响应模拟", result.SimulateFaults ? "开启" : "关闭");
        Row();

        var s = result.Summary;
        Row("【汇总指标】");
        Row("触发总次数", s.TotalTriggers.ToString(CultureInfo.InvariantCulture));
        Row("成功评估", s.EvaluatedCount.ToString(CultureInfo.InvariantCulture), "故障/跳过", s.FaultedCount.ToString(CultureInfo.InvariantCulture));
        Row("基线合格/不合格", s.BaselinePassCount.ToString(CultureInfo.InvariantCulture), s.BaselineFailCount.ToString(CultureInfo.InvariantCulture), Percent(s.BaselinePassRate));
        Row("候选合格/不合格", s.CandidatePassCount.ToString(CultureInfo.InvariantCulture), s.CandidateFailCount.ToString(CultureInfo.InvariantCulture), Percent(s.CandidatePassRate));
        Row("新增不良(Ok->Ng)", s.NewDefects.ToString(CultureInfo.InvariantCulture), "修复不良(Ng->Ok)", s.FixedDefects.ToString(CultureInfo.InvariantCulture));
        Row("判定变化数", s.VerdictChangedCount.ToString(CultureInfo.InvariantCulture), "变化率", Percent(s.VerdictChangedRate));
        Row("PLC 操作总数", s.TotalOperations.ToString(CultureInfo.InvariantCulture), "网络异常次数", s.NetworkErrorCount.ToString(CultureInfo.InvariantCulture));
        Row("平均网络延迟(ms)", s.AvgLatencyMs.ToString("0.##", CultureInfo.InvariantCulture), "最大网络延迟(ms)", s.MaxLatencyMs.ToString("0.##", CultureInfo.InvariantCulture));
        Row();

        if (result.Warnings.Count > 0)
        {
            Row("【告警与提示】");
            foreach (var warning in result.Warnings)
            {
                Row(warning);
            }
            Row();
        }

        Row("【触发序列与逐点对比明细】");
        Row("序号", "偏移(ms)", "工站", "托盘码", "流水号", "型号", "基线判定", "候选判定", "判定变化", "网络延迟(ms)", "网络异常数", "点位名", "地址", "旧原始值", "新原始值", "旧工程值", "新工程值", "旧单点判定", "新单点判定", "点位变化", "备注");

        foreach (var tr in result.TriggerResults)
        {
            if (tr.TagDiffs.Count == 0)
            {
                Row(
                    tr.Sequence.ToString(CultureInfo.InvariantCulture),
                    tr.TriggerOffsetMs.ToString(CultureInfo.InvariantCulture),
                    tr.StationCode,
                    tr.PalletCode,
                    tr.SerialNo,
                    tr.RecipeCode,
                    tr.BaselineJudgement.ToString(),
                    tr.CandidateJudgement.ToString(),
                    tr.VerdictChanged ? "是" : "否",
                    tr.NetworkLatencyMs.ToString("0.##", CultureInfo.InvariantCulture),
                    tr.NetworkFaultCount.ToString(CultureInfo.InvariantCulture),
                    "", "", "", "", "", "", "", "", "",
                    tr.Note ?? tr.EvaluationStatus);
                continue;
            }

            foreach (var tag in tr.TagDiffs)
            {
                Row(
                    tr.Sequence.ToString(CultureInfo.InvariantCulture),
                    tr.TriggerOffsetMs.ToString(CultureInfo.InvariantCulture),
                    tr.StationCode,
                    tr.PalletCode,
                    tr.SerialNo,
                    tr.RecipeCode,
                    tr.BaselineJudgement.ToString(),
                    tr.CandidateJudgement.ToString(),
                    tr.VerdictChanged ? "是" : "否",
                    tr.NetworkLatencyMs.ToString("0.##", CultureInfo.InvariantCulture),
                    tr.NetworkFaultCount.ToString(CultureInfo.InvariantCulture),
                    tag.TagName,
                    tag.Address,
                    tag.OldRawValue,
                    tag.NewRawValue,
                    tag.OldScaledValue?.ToString("0.######", CultureInfo.InvariantCulture) ?? "",
                    tag.NewScaledValue?.ToString("0.######", CultureInfo.InvariantCulture) ?? "",
                    tag.OldVerdict,
                    tag.NewVerdict,
                    tag.Changed ? "是" : "否",
                    tr.Note ?? "");
            }
        }

        return sb.ToString();
    }

    public static string BuildHtml(PlcSessionReplayResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var s = result.Summary;
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\" />");
        sb.AppendLine($"<title>真实数据回放审查报告 - {E(result.RecordingName)}</title>");
        sb.AppendLine("""
            <style>
            body{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;margin:24px;color:#1f2937;background:#f8fafc;}
            h1,h2{margin:0 0 12px 0;color:#0f172a;}
            .meta,.card{background:#fff;border:1px solid #e2e8f0;border-radius:8px;padding:16px;margin-bottom:16px;}
            .kpi-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(160px,1fr));gap:12px;margin-bottom:16px;}
            .kpi{background:#fff;border:1px solid #e2e8f0;border-radius:8px;padding:12px;}
            .kpi .label{font-size:12px;color:#64748b;}.kpi .val{font-size:20px;font-weight:700;margin-top:4px;}
            table{width:100%;border-collapse:collapse;font-size:13px;background:#fff;}
            th,td{border:1px solid #e2e8f0;padding:6px 8px;text-align:left;vertical-align:top;}
            th{background:#f1f5f9;font-weight:600;}
            .changed{background:#fef3c7;}.ok{color:#15803d;font-weight:600;}.ng{color:#b91c1c;font-weight:600;}
            .badge{display:inline-block;padding:2px 8px;border-radius:12px;font-size:12px;background:#e0f2fe;color:#0369a1;}
            </style></head><body>
            """);
        sb.AppendLine($"<h1>真实采集数据回放审查报告 <span class=\"badge\">{E(result.WriteMode)}（不写入生产库）</span></h1>");
        sb.AppendLine("<div class=\"meta\">");
        sb.AppendLine($"<div><strong>报告 ID：</strong>{E(result.ReportId)} &nbsp;|&nbsp; <strong>录制会话：</strong>{E(result.RecordingName)} ({E(result.RecordingId)})</div>");
        sb.AppendLine($"<div><strong>回放时间 (UTC)：</strong>{result.ReplayedAtUtc:yyyy-MM-dd HH:mm:ss} &nbsp;|&nbsp; <strong>配置对比：</strong>v{result.BaselineVersion} → v{result.CandidateVersion}</div>");
        sb.AppendLine($"<div><strong>延迟模拟：</strong>{(result.SimulateLatency ? "开启" : "关闭")} &nbsp;|&nbsp; <strong>异常模拟：</strong>{(result.SimulateFaults ? "开启" : "关闭")}</div>");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"kpi-grid\">");
        Kpi(sb, "触发总次数", s.TotalTriggers.ToString(CultureInfo.InvariantCulture));
        Kpi(sb, "基线合格率", Percent(s.BaselinePassRate));
        Kpi(sb, "候选合格率", Percent(s.CandidatePassRate));
        Kpi(sb, "判定变化数", $"{s.VerdictChangedCount} ({Percent(s.VerdictChangedRate)})");
        Kpi(sb, "新增不良 / 修复", $"{s.NewDefects} / {s.FixedDefects}");
        Kpi(sb, "平均 / 最大延迟", $"{s.AvgLatencyMs:0.#} / {s.MaxLatencyMs:0.#} ms");
        Kpi(sb, "网络异常次数", s.NetworkErrorCount.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("</div>");

        if (result.Warnings.Count > 0)
        {
            sb.AppendLine("<div class=\"card\"><h2>告警与提示</h2><ul>");
            foreach (var w in result.Warnings)
            {
                sb.AppendLine($"<li>{E(w)}</li>");
            }
            sb.AppendLine("</ul></div>");
        }

        sb.AppendLine("<div class=\"card\"><h2>触发序列与逐点对比</h2><table><thead><tr>");
        sb.AppendLine("<th>#</th><th>偏移(ms)</th><th>工站</th><th>托盘/流水号</th><th>基线判定</th><th>候选判定</th><th>延迟/异常</th><th>逐点对比</th>");
        sb.AppendLine("</tr></thead><tbody>");

        foreach (var tr in result.TriggerResults)
        {
            var rowCls = tr.VerdictChanged ? " class=\"changed\"" : "";
            sb.AppendLine($"<tr{rowCls}>");
            sb.AppendLine($"<td>{tr.Sequence}</td>");
            sb.AppendLine($"<td>{tr.TriggerOffsetMs}</td>");
            sb.AppendLine($"<td>{E(tr.StationCode)}</td>");
            sb.AppendLine($"<td>{E(tr.PalletCode)} / {E(tr.SerialNo)}</td>");
            sb.AppendLine($"<td class=\"{JudgementClass(tr.BaselineJudgement.ToString())}\">{tr.BaselineJudgement}</td>");
            sb.AppendLine($"<td class=\"{JudgementClass(tr.CandidateJudgement.ToString())}\">{tr.CandidateJudgement}</td>");
            sb.AppendLine($"<td>{tr.NetworkLatencyMs:0.#} ms / {tr.NetworkFaultCount} 异常</td>");
            sb.AppendLine("<td>");
            if (tr.TagDiffs.Count > 0)
            {
                sb.AppendLine("<table><thead><tr><th>点位</th><th>旧值(判定)</th><th>新值(判定)</th><th>变化</th></tr></thead><tbody>");
                foreach (var d in tr.TagDiffs)
                {
                    var dCls = d.Changed ? " class=\"changed\"" : "";
                    sb.AppendLine($"<tr{dCls}><td>{E(d.TagName)}</td><td>{FormatVal(d.OldScaledValue)} ({E(d.OldVerdict)})</td><td>{FormatVal(d.NewScaledValue)} ({E(d.NewVerdict)})</td><td>{(d.Changed ? "变更" : "一致")}</td></tr>");
                }
                sb.AppendLine("</tbody></table>");
            }
            else if (!string.IsNullOrWhiteSpace(tr.Note))
            {
                sb.AppendLine(E(tr.Note));
            }
            sb.AppendLine("</td></tr>");
        }

        sb.AppendLine("</tbody></table></div></body></html>");
        return sb.ToString();
    }

    private static void Kpi(StringBuilder sb, string label, string value)
        => sb.AppendLine($"<div class=\"kpi\"><div class=\"label\">{E(label)}</div><div class=\"val\">{E(value)}</div></div>");

    private static string FormatVal(double? v) => v?.ToString("0.####", CultureInfo.InvariantCulture) ?? "null";
    private static string JudgementClass(string j) => j == "Ok" ? "ok" : j == "Ng" ? "ng" : "";
    private static string Percent(double p) => $"{(p * 100.0):0.##}%";
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var escaped = value.Replace("\"", "\"\"");
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{escaped}\"" : escaped;
    }
}
