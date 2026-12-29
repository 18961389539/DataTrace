using System.Text;

namespace DataTrace.Application.AiAssistant;

/// <summary>规则引擎取数快照：服务层查好再丢进来，引擎保持纯函数、可单测。</summary>
public sealed record AiDataSnapshot
{
    public required AiPageContext Page { get; init; }

    public required DateTime GeneratedAt { get; init; }

    public required int StationCount { get; init; }

    public required int EnabledTagCount { get; init; }

    public required int AlarmCount { get; init; }

    public required int UnacknowledgedAlarmCount { get; init; }

    public required int QualityIncidentOpenCount { get; init; }

    public required int MesPendingCount { get; init; }

    public required int MesDeadLetterCount { get; init; }

    public required double CollectFailureRate { get; init; }

    public required int TagQualityActionableCount { get; init; }

    public string? TagQualityTopFinding { get; init; }

    public double? TodayOutput { get; init; }

    public double? YesterdayOutput { get; init; }

    public int? TodayOk { get; init; }

    public int? TodayNg { get; init; }

    public int? TodayQualityNg { get; init; }

    public int? TodayCollectNg { get; init; }

    public int? TodayNone { get; init; }

    public double? FirstPassYield { get; init; }

    public IReadOnlyList<string> TopStationsByAlarm { get; init; } = [];

    public IReadOnlyList<string> Notes { get; init; } = [];

    public DateTime? DataRangeFrom { get; init; }

    public DateTime? DataRangeTo { get; init; }

    public string? QueryCriteria { get; init; }

    public AiProductDiagnostic? ProductDiagnostic { get; init; }

    public AiAlarmCorrelationSummary? AlarmCorrelation { get; init; }

    public AiMesReconciliationSummary? MesReconciliation { get; init; }
}

public sealed record AiMesReconciliationSummary(
    int LocalOutput,
    int Booked,
    int TotalGap,
    IReadOnlyList<(string Reason, int Count)> Breakdown);

public sealed record AiAlarmCorrelationSummary(
    int ClusterCount,
    int MergedOccurrences,
    string? FirstAlarmText,
    string? PrimaryRootAlarmText,
    int SubordinateCount);

public sealed record AiProductParameterRow(
    string TagName,
    string ValueText,
    string LimitText,
    bool IsOutOfLimit,
    string? ExceedText);

public sealed record AiProductDiagnostic(
    string SerialNo,
    string RecipeCode,
    string FirstPassText,
    string FinalText,
    int ReworkCount,
    int RetestCount,
    string JudgementExplanation,
    string? FirstNgStationCode,
    string? FirstNgStationName,
    string? FirstNgMonthKey,
    long? FirstNgRecordId,
    IReadOnlyList<AiProductParameterRow> FirstNgParameters,
    int SameRecipeSampleCount,
    int SameTagNgCount,
    int AlarmCount,
    int QualityIncidentCount,
    string MesStatusText,
    int? IntegrityScore,
    string? IntegrityGrade,
    bool HasCurves);

/// <summary>意图分类：把用户问题映射到取证与回答模板。</summary>
public enum AiIntent
{
    General = 0,
    ProductionDrop = 1,
    StationConfig = 2,
    TagAbnormal = 3,
    PlcLatency = 4,
    AlarmCorrelation = 5,
    ProductNg = 6,
    CurveDiff = 7,
    QualityTrend = 8,
    MesUpload = 9,
    PriorityIssues = 10,
    ScaleIssue = 11
}

/// <summary>
/// 纯规则应答引擎：无大模型时的兜底，也是大模型模式的证据准备器。
/// 输出永远带证据与"下一步看哪一页"，不给无出处的结论。
/// </summary>
public static class AiRuleEngine
{
    public static AiIntent Classify(string question, AiPageContext page)
    {
        var q = question ?? string.Empty;
        if (ContainsAny(q, "产量", "下降", "变少", "产出", "output", "yield down"))
        {
            return AiIntent.ProductionDrop;
        }

        // 倍率/单位优先于"配置"：像"疑似倍率配置错误"必须落到 ScaleIssue。
        if (ContainsAny(q, "倍率", "单位", "scale", "放大"))
        {
            return AiIntent.ScaleIssue;
        }

        if (ContainsAny(q, "配置", "地址冲突", "限值", "config"))
        {
            return AiIntent.StationConfig;
        }

        if (ContainsAny(q, "读取的值", "数值不正常", "读数", "点位", "值不对", "不正常"))
        {
            return AiIntent.TagAbnormal;
        }

        if (ContainsAny(q, "耗时", "延迟", "latency", "读取慢", "超时", "PLC"))
        {
            return AiIntent.PlcLatency;
        }

        if (ContainsAny(q, "报警", "报警共同", "alarm"))
        {
            return AiIntent.AlarmCorrelation;
        }

        if (ContainsAny(q, "不合格", "为什么 NG", "判 NG", "ng", "不良", "追溯"))
        {
            return AiIntent.ProductNg;
        }

        if (ContainsAny(q, "曲线", "波形", "curve"))
        {
            return AiIntent.CurveDiff;
        }

        if (ContainsAny(q, "恶化", "趋势", "trend", "Cpk", "过程能力", "报表", "直通率"))
        {
            return AiIntent.QualityTrend;
        }

        if (ContainsAny(q, "MES", "上传", "对账", "未上传"))
        {
            return AiIntent.MesUpload;
        }

        if (ContainsAny(q, "优先", "问题", "异常", "诊断", "处理"))
        {
            return AiIntent.PriorityIssues;
        }

        // 页面能兜底就按页面走，避免"问什么都像通用闲聊"。
        return page.Page switch
        {
            AiPageKind.Alarms => AiIntent.AlarmCorrelation,
            AiPageKind.PlcPerformance or AiPageKind.PlcConfig => AiIntent.PlcLatency,
            AiPageKind.MesReconciliation => AiIntent.MesUpload,
            AiPageKind.TagQuality => AiIntent.ScaleIssue,
            AiPageKind.TagEdit => AiIntent.TagAbnormal,
            AiPageKind.Stations => AiIntent.StationConfig,
            AiPageKind.Reports => AiIntent.QualityTrend,
            AiPageKind.ProductTrace or AiPageKind.RecordDetail => AiIntent.ProductNg,
            AiPageKind.Diagnostics => AiIntent.PriorityIssues,
            _ => AiIntent.General
        };
    }

    public static AiAnswer Answer(AiIntent intent, AiDataSnapshot data, AiPageContext page)
    {
        var evidence = BuildEvidence(intent, data);
        var actions = BuildActions(intent, page, data);
        var text = BuildText(intent, data, page);
        var caution = BuildCaution(intent, data);
        var from = data.DataRangeFrom ?? data.GeneratedAt.Date.AddDays(-1);
        var to = data.DataRangeTo ?? data.GeneratedAt;
        var timeRange = $"{from:yyyy-MM-dd HH:mm} ~ {to:yyyy-MM-dd HH:mm}";
        var queryCriteria = string.IsNullOrWhiteSpace(data.QueryCriteria) ? page.Describe() : data.QueryCriteria;
        var basis = evidence.Select(e => $"[{e.Source}] {e.Title}：{e.Summary}").ToList();
        var rawLinks = BuildRawDataLinks(evidence, actions);
        var evidenceStatus = ComputeRuleEvidenceStatus(intent, data);
        var confidence = ConfidenceForStatus(evidenceStatus);
        var requiresConfirm = intent is AiIntent.ScaleIssue or AiIntent.StationConfig or AiIntent.AlarmCorrelation or AiIntent.PriorityIssues;

        return new AiAnswer(
            Text: text,
            Evidence: evidence,
            Actions: actions,
            Mode: AiAssistantMode.RulesOnly.ToString(),
            UsedModel: false,
            Caution: caution,
            DataTimeRange: timeRange,
            QueryCriteria: queryCriteria,
            Basis: basis,
            ModelName: "rules-engine",
            ModelVersion: "rules-v1",
            PromptVersion: AiPermissionPolicy.PromptVersion,
            IsRulesMode: true,
            FallbackFromModel: false,
            Confidence: confidence,
            RawDataLinks: rawLinks,
            RequiresHumanConfirmation: requiresConfirm,
            EvidenceStatus: evidenceStatus);
    }

    public static double ConfidenceForStatus(AiEvidenceStatus status) => status switch
    {
        AiEvidenceStatus.Verified => 0.92,
        AiEvidenceStatus.Statistical => 0.78,
        AiEvidenceStatus.PendingVerification => 0.50,
        _ => 0.25
    };

    public static IReadOnlyList<AiRawDataLink> BuildRawDataLinks(
        IReadOnlyList<AiEvidence> evidence,
        IReadOnlyList<AiSuggestedAction> actions)
    {
        var links = new List<AiRawDataLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in evidence)
        {
            if (!string.IsNullOrWhiteSpace(e.Link) && seen.Add(e.Link))
            {
                links.Add(new AiRawDataLink(e.Title, e.Link, e.Source));
            }
        }

        foreach (var a in actions)
        {
            if (!string.IsNullOrWhiteSpace(a.Link) && seen.Add(a.Link))
            {
                links.Add(new AiRawDataLink(a.Label, a.Link, a.Kind));
            }
        }

        return links;
    }

    private static AiEvidenceStatus ComputeRuleEvidenceStatus(AiIntent intent, AiDataSnapshot data)
    {
        var hasErrors = data.Notes.Any(n => n.Contains("失败", StringComparison.Ordinal) || n.Contains("未返回", StringComparison.Ordinal));
        var hasOutputData = (data.TodayOutput ?? 0) > 0 || (data.YesterdayOutput ?? 0) > 0;
        if (hasErrors && !hasOutputData && data.StationCount == 0)
        {
            return AiEvidenceStatus.InsufficientData;
        }

        return intent switch
        {
            AiIntent.ProductNg when data.ProductDiagnostic is not null => AiEvidenceStatus.Verified,
            AiIntent.ProductionDrop or AiIntent.QualityTrend => hasOutputData
                ? AiEvidenceStatus.Statistical
                : AiEvidenceStatus.InsufficientData,
            AiIntent.AlarmCorrelation or AiIntent.MesUpload => (data.AlarmCount > 0 || data.MesPendingCount > 0 || data.MesDeadLetterCount > 0)
                ? AiEvidenceStatus.Verified
                : AiEvidenceStatus.Statistical,
            _ => AiEvidenceStatus.PendingVerification
        };
    }

    private static string BuildText(AiIntent intent, AiDataSnapshot data, AiPageContext page)
    {
        var sb = new StringBuilder();
        switch (intent)
        {
            case AiIntent.ProductionDrop:
                sb.AppendLine("产量变化可以从三处核实（以下为整件真实计数，不是估算）：");
                if (data.TodayOutput is { } today && data.YesterdayOutput is { } yesterday)
                {
                    var delta = today - yesterday;
                    var pct = Math.Abs(yesterday) < 1e-9 ? 0 : delta / yesterday * 100;
                    sb.AppendLine($"1. 整件产量：今日 {today:0} 件，昨日 {yesterday:0} 件，差 {delta:0} 件（{pct:0.0}%）");
                }
                else
                {
                    sb.AppendLine("1. 产量对比：区间数据未返回，请到「报表」选今天与昨天。");
                }

                sb.AppendLine($"2. 整件直通率：{(data.FirstPassYield is { } fp ? fp.ToString("P1") : "未返回")}{FormatBreakdown(data)}；采集失败率 {data.CollectFailureRate:P1}（采集失败不算质量不良，但会掉产量）。");
                sb.AppendLine($"3. 报警集中在：{(data.TopStationsByAlarm.Count > 0 ? string.Join("、", data.TopStationsByAlarm.Take(3)) : "无集中站")}；未接手 {data.UnacknowledgedAlarmCount} 条。");
                sb.AppendLine("建议顺序：先看采集失败与停线，再看某站报警，最后看不良 Top。");
                break;

            case AiIntent.StationConfig:
                sb.AppendLine($"当前配置概况：{data.StationCount} 个工站、{data.EnabledTagCount} 个启用点位。");
                if (data.TagQualityActionableCount > 0)
                {
                    sb.AppendLine($"智能点位诊断有 {data.TagQualityActionableCount} 条待处置" +
                                  (data.TagQualityTopFinding is { } top ? $"，例如：{top}" : "。"));
                }
                else
                {
                    sb.AppendLine("智能点位诊断暂无待处置项；地址冲突仍建议在工站配置的「发布前检查」里跑一遍。");
                }

                sb.AppendLine("配置类问题的检查顺序：地址冲突 → 数据类型/倍率 → 限值与型号覆盖 → 条件采集表达式。");
                break;

            case AiIntent.TagAbnormal:
            case AiIntent.ScaleIssue:
                sb.AppendLine("点位读数异常的排查顺序（助手只读分析，改参数需工程师确认）：");
                sb.AppendLine("1. 看智能点位诊断：长期不变 / 倍率跳变 / 类型 / 字序 / 无效值。");
                sb.AppendLine($"2. 当前诊断待处置 {data.TagQualityActionableCount} 条" +
                              (data.TagQualityTopFinding is { } f ? $"，Top：{f}" : "。"));
                sb.AppendLine("3. 到点位配置试读一次，对照原始值与工程值；倍率可疑时用「试算倍率」只读预览。");
                if (page.TagName is not null)
                {
                    sb.AppendLine($"当前点位：{page.TagName}" + (page.StationCode is { } sc ? $"（工站 {sc}）" : "") + "。");
                }

                break;

            case AiIntent.PlcLatency:
                sb.AppendLine("降低 PLC 读取耗时的常见做法（按收益排序）：");
                sb.AppendLine("1. 合并相邻地址为块读，减少请求次数（看诊断页的扫描延迟分位）。");
                sb.AppendLine("2. 只读启用点位；关闭未用的曲线/冗余读。");
                sb.AppendLine("3. 超时与重试：先分清是驱动慢、网络抖动还是队列排队。");
                sb.AppendLine($"当前采集失败率 {data.CollectFailureRate:P1}；可到「PLC 通信性能」看 P95/P99 与超时率。");
                break;

            case AiIntent.AlarmCorrelation:
                sb.AppendLine($"报警共 {data.AlarmCount} 条，未接手 {data.UnacknowledgedAlarmCount} 条。");
                if (data.AlarmCorrelation is { } corr)
                {
                    sb.AppendLine($"- 聚类与合并：归为 {corr.ClusterCount} 个故障簇（累计触发 {corr.MergedOccurrences} 次，含从属报警 {corr.SubordinateCount} 条）。");
                    if (!string.IsNullOrWhiteSpace(corr.FirstAlarmText))
                    {
                        sb.AppendLine($"- 首发报警：{corr.FirstAlarmText}");
                    }

                    if (!string.IsNullOrWhiteSpace(corr.PrimaryRootAlarmText))
                    {
                        sb.AppendLine($"- 主根因报警：{corr.PrimaryRootAlarmText}");
                    }
                }
                else
                {
                    sb.AppendLine(data.TopStationsByAlarm.Count > 0
                        ? $"集中在：{string.Join("、", data.TopStationsByAlarm.Take(5))}。"
                        : "未见明显集中工站。");
                }

                sb.AppendLine("推荐排查顺序：1. 主根因报警（PLC通信/采集超时优先） → 2. 故障前配置变更 → 3. 采集与 MES 积压 → 4. 恢复后核对最近记录与质量指标。");
                break;

            case AiIntent.ProductNg:
                if (data.ProductDiagnostic is { } diag)
                {
                    sb.AppendLine($"**产品 {diag.SerialNo}（型号 {(string.IsNullOrWhiteSpace(diag.RecipeCode) ? "未指定" : diag.RecipeCode)}）单件深度诊断：**");
                    sb.AppendLine($"- 判定履历：首次 {diag.FirstPassText}，最终 {diag.FinalText}（返工 {diag.ReworkCount} 次，复测 {diag.RetestCount} 次）；{diag.JudgementExplanation}");
                    if (!string.IsNullOrWhiteSpace(diag.FirstNgStationCode))
                    {
                        sb.AppendLine($"- 首次异常工站：{diag.FirstNgStationCode} {diag.FirstNgStationName}");
                    }

                    if (diag.FirstNgParameters.Count > 0)
                    {
                        sb.AppendLine("- 关键参数对比：");
                        foreach (var p in diag.FirstNgParameters.Take(8))
                        {
                            var flag = p.IsOutOfLimit ? $"NG（{p.ExceedText ?? "超限"}）" : "OK";
                            sb.AppendLine($"  · {p.TagName}：实测 {p.ValueText}，规格 {p.LimitText} → {flag}");
                        }
                    }

                    if (diag.SameRecipeSampleCount > 0)
                    {
                        sb.AppendLine($"- 同型号历史分布：近 {diag.SameRecipeSampleCount} 件中，有 {diag.SameTagNgCount} 件出现相同异常。");
                    }

                    sb.AppendLine($"- 关联与状态：报警 {diag.AlarmCount} 条，质量异常单 {diag.QualityIncidentCount} 个，MES 上传：{diag.MesStatusText}" +
                                  (diag.IntegrityScore is { } score ? $"，追溯完整性 {score} 分（{diag.IntegrityGrade}）" : "") + "。");
                    sb.AppendLine("具体物理原因仍需现场验证。");
                }
                else
                {
                    sb.AppendLine("产品不合格排查（结论必须落到原始记录）：");
                    sb.AppendLine("1. 记录明细里看「判定解释」与超限点位（含采集当时限值快照）。");
                    sb.AppendLine("2. 对比同型号历史：是单件尖峰还是整段漂移。");
                    sb.AppendLine($"3. 未关闭质量异常 {data.QualityIncidentOpenCount} 件，可对照是否同一工站/点位。");
                    if (page.SerialNo is not null)
                    {
                        sb.AppendLine($"当前产品：{page.SerialNo}。");
                    }
                }

                break;

            case AiIntent.CurveDiff:
                sb.AppendLine("曲线与正常曲线对比建议：");
                sb.AppendLine("1. 用「曲线分析」叠加 OK 样本与本件；看起止点、峰值、面积、过零。");
                sb.AppendLine("2. 波形基线给出偏离分（只记录不判废），可作旁证。");
                sb.AppendLine("3. 若与点位诊断的跳变/长期不变同时出现，优先查传感器与触发时序。");
                break;

            case AiIntent.QualityTrend:
                sb.AppendLine("看参数是否恶化：");
                sb.AppendLine($"1. 整件直通率 {(data.FirstPassYield is { } y ? y.ToString("P1") : "未返回")}{FormatBreakdown(data)}，采集失败率 {data.CollectFailureRate:P1}。");
                sb.AppendLine("2. 「报表」→ 趋势 / 过程能力：关注均值漂移、Cpk 下降、预警带占比。");
                sb.AppendLine("3. 限值变更会打断趋势，解释 Cpk 时先对齐型号与限值版本。");
                break;

            case AiIntent.MesUpload:
                sb.AppendLine($"MES 出站：待推送 {data.MesPendingCount}，死信 {data.MesDeadLetterCount}。");
                if (data.MesReconciliation is { } recon)
                {
                    sb.AppendLine($"逐件对账（近 24 小时）：本地产出 {recon.LocalOutput} 件，MES 已入账 {recon.Booked} 件，差异 {recon.TotalGap} 件。");
                    if (recon.Breakdown.Count > 0)
                    {
                        sb.AppendLine("差异原因分布：" + string.Join("、", recon.Breakdown.Select(b => $"{b.Reason} {b.Count} 件")) + "。");
                    }
                }

                sb.AppendLine("未成功上传的常见原因：网络/超时、4xx 参数错误、结构化回执拒收、需人工核对。");
                sb.AppendLine("到「MES 对账」可按 SN、工单、回执状态、失败原因及下次重试时间逐件核查。");
                break;

            case AiIntent.PriorityIssues:
                sb.AppendLine("优先处理顺序（按现场影响）：");
                sb.AppendLine($"1. 未接手报警 {data.UnacknowledgedAlarmCount} 条（停线/心跳/磁盘优先）。");
                sb.AppendLine($"2. 采集失败率 {data.CollectFailureRate:P1}（先恢复采集，再谈质量）。");
                sb.AppendLine($"3. MES 待推送/死信 {data.MesPendingCount}/{data.MesDeadLetterCount}。");
                sb.AppendLine($"4. 质量异常未关闭 {data.QualityIncidentOpenCount}，点位诊断待处置 {data.TagQualityActionableCount}。");
                break;

            default:
                sb.AppendLine($"当前在「{page.Title}」。助手已结合本页上下文；你可以问产量、报警、点位读数、PLC 耗时、MES 上传或质量问题。");
                sb.AppendLine($"概况：工站 {data.StationCount}，启用点位 {data.EnabledTagCount}，报警 {data.AlarmCount}（未接手 {data.UnacknowledgedAlarmCount}），质量异常未关闭 {data.QualityIncidentOpenCount}。");
                break;
        }

        foreach (var note in data.Notes.Take(3))
        {
            sb.AppendLine($"· {note}");
        }

        sb.AppendLine();
        sb.AppendLine("（纯规则模式：以上为真实数据汇总。接入本地/云端大模型可得到更完整的叙述分析。）");
        return sb.ToString().Trim();
    }

    private static IReadOnlyList<AiEvidence> BuildEvidence(AiIntent intent, AiDataSnapshot data)
    {
        var list = new List<AiEvidence>
        {
            new("get_line_status", "产线概况",
                $"工站 {data.StationCount}，启用点位 {data.EnabledTagCount}，报警 {data.AlarmCount}",
                "/dashboard", At: data.GeneratedAt)
        };

        if (intent is AiIntent.ProductionDrop or AiIntent.QualityTrend or AiIntent.General)
        {
            list.Add(new AiEvidence("get_report", "整件产量与直通率",
                $"今日 {data.TodayOutput?.ToString("0") ?? "—"} 件 / 昨日 {data.YesterdayOutput?.ToString("0") ?? "—"} 件，直通率 {(data.FirstPassYield is { } y ? y.ToString("P1") : "—")}{FormatBreakdown(data)}",
                "/reports"));
        }

        if (intent is AiIntent.AlarmCorrelation or AiIntent.PriorityIssues or AiIntent.ProductionDrop)
        {
            list.Add(new AiEvidence("list_alarms", "报警",
                $"共 {data.AlarmCount}，未接手 {data.UnacknowledgedAlarmCount}",
                "/alarms"));
        }

        if (intent is AiIntent.MesUpload or AiIntent.PriorityIssues)
        {
            list.Add(new AiEvidence("get_mes_outbox_status", "MES 出站",
                $"待推送 {data.MesPendingCount}，死信 {data.MesDeadLetterCount}",
                "/mes-reconciliation"));
        }

        if (intent is AiIntent.TagAbnormal or AiIntent.ScaleIssue or AiIntent.StationConfig or AiIntent.PriorityIssues)
        {
            list.Add(new AiEvidence("tag-quality", "智能点位诊断",
                $"待处置 {data.TagQualityActionableCount}" + (data.TagQualityTopFinding is { } t ? $"，Top：{t}" : ""),
                "/diagnostics/tag-quality"));
        }

        if (data.CollectFailureRate > 0.02)
        {
            list.Add(new AiEvidence("get_collection_diagnostics", "采集诊断",
                $"采集失败率 {data.CollectFailureRate:P1}",
                "/diagnostics"));
        }

        return list;
    }

    private static string FormatBreakdown(AiDataSnapshot data)
    {
        if (data.TodayOk is not { } ok || data.TodayNg is not { } ng)
        {
            return "";
        }

        var parts = new List<string> { $"OK {ok} 件" };
        if (data.TodayQualityNg is { } qNg && data.TodayCollectNg is { } cNg)
        {
            parts.Add($"质量 NG {qNg} 件");
            parts.Add($"采集失败 {cNg} 件");
        }
        else
        {
            parts.Add($"NG {ng} 件");
        }

        if (data.TodayNone is { } none && none > 0)
        {
            parts.Add($"未判定 {none} 件");
        }

        return $"（{string.Join("、", parts)}）";
    }

    private static IReadOnlyList<AiSuggestedAction> BuildActions(AiIntent intent, AiPageContext page, AiDataSnapshot data)
    {
        if (intent == AiIntent.ProductNg && data.ProductDiagnostic is { } diag)
        {
            var list = new List<AiSuggestedAction>();
            if (!string.IsNullOrWhiteSpace(diag.FirstNgMonthKey) && diag.FirstNgRecordId is > 0)
            {
                list.Add(new AiSuggestedAction("查看原始记录", "navigate", $"/query/{diag.FirstNgMonthKey}/{diag.FirstNgRecordId}"));
                if (diag.HasCurves)
                {
                    list.Add(new AiSuggestedAction("对比正常曲线", "navigate", "/curve-analysis"));
                }

                list.Add(new AiSuggestedAction(
                    "创建异常单草稿",
                    "navigate",
                    $"/quality/incidents/new?month={diag.FirstNgMonthKey}&recordId={diag.FirstNgRecordId}&serialNo={Uri.EscapeDataString(diag.SerialNo)}"));
            }
            else
            {
                list.Add(new AiSuggestedAction("打开产品追溯", "navigate", $"/product-trace?sn={Uri.EscapeDataString(diag.SerialNo)}"));
            }

            return list;
        }

        return intent switch
        {
            AiIntent.ProductionDrop =>
            [
                new AiSuggestedAction("查看报表", "navigate", "/reports", ConfirmHint: "打开产量/直通率报表核对区间"),
                new AiSuggestedAction("查看停线", "navigate", "/reports", ConfirmHint: "停线报表按完成时刻推算")
            ],
            AiIntent.StationConfig or AiIntent.ScaleIssue or AiIntent.TagAbnormal =>
            [
                new AiSuggestedAction("打开点位诊断", "navigate", "/diagnostics/tag-quality"),
                new AiSuggestedAction("打开点位配置", "navigate",
                    page.StationId is { } sid ? $"/config/stations?stationId={sid}" : "/config/stations",
                    Draft: page.TagId is { } tid ? $"请人工核对点位 #{tid} 的倍率/类型/字序后再保存" : null,
                    ConfirmHint: "参数修改须工程师确认，助手不会代为保存")
            ],
            AiIntent.PlcLatency =>
            [
                new AiSuggestedAction("打开 PLC 性能", "navigate", "/plc-performance"),
                new AiSuggestedAction("打开运行诊断", "navigate", "/diagnostics")
            ],
            AiIntent.AlarmCorrelation =>
            [
                new AiSuggestedAction("打开报警中心", "navigate", "/alarms")
            ],
            AiIntent.ProductNg =>
            [
                new AiSuggestedAction("打开记录/追溯", "navigate",
                    page.SerialNo is { } sn ? $"/trace?sn={sn}" : page.RecordId is { } rid ? $"/record/{rid}" : "/query"),
                new AiSuggestedAction("查看异常单", "navigate", "/quality/incidents")
            ],
            AiIntent.MesUpload =>
            [
                new AiSuggestedAction("打开 MES 对账", "navigate", "/mes-reconciliation")
            ],
            AiIntent.PriorityIssues =>
            [
                new AiSuggestedAction("打开运行诊断", "navigate", "/diagnostics"),
                new AiSuggestedAction("打开点位诊断", "navigate", "/diagnostics/tag-quality")
            ],
            _ => [new AiSuggestedAction("打开工作台", "navigate", "/workbench")]
        };
    }

    private static string? BuildCaution(AiIntent intent, AiDataSnapshot data)
    {
        if (data.CollectFailureRate > 0.1)
        {
            return "采集失败率偏高：在恢复采集之前，产量与质量统计都可能失真。";
        }

        if (intent is AiIntent.ProductionDrop or AiIntent.QualityTrend && data.FirstPassYield is null)
        {
            return "直通率未返回，请在报表页选择明确时间区间后重问。";
        }

        return null;
    }

    private static bool ContainsAny(string text, params string[] keys)
        => keys.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
}
