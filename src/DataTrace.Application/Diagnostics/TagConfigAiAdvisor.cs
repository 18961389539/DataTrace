using System.Globalization;
using DataTrace.Application.AiAssistant;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Diagnostics;

public sealed record TagAiComparisonRow(
    string Item,
    string CurrentValue,
    string SuggestedValue);

public sealed record TagAiAdvice(
    string ActionTitle,
    AiEvidenceStatus EvidenceStatus,
    string Summary,
    IReadOnlyList<string> Findings,
    IReadOnlyList<TagAiComparisonRow> ComparisonRows,
    double? SuggestedScale = null,
    string? Caution = null)
{
    public string EvidenceStatusLabel => EvidenceStatus switch
    {
        AiEvidenceStatus.Verified => "🟢 已核实",
        AiEvidenceStatus.Statistical => "🔵 统计关联",
        AiEvidenceStatus.PendingVerification => "🟡 待验证",
        _ => "⚪ 数据不足"
    };
}

public sealed record TagTableDraftSuggestion(
    string Name,
    string Address,
    PlcDataType DataType,
    double Scale,
    string? Unit,
    double? LowerLimit,
    double? UpperLimit);

/// <summary>
/// 点位配置 AI 助手纯规则/统计分析器：供编辑点位弹窗与单元测试复用。
/// 只返回只读建议与草稿候选，绝不自动保存或写 PLC。
/// </summary>
public static class TagConfigAiAdvisor
{
    private static readonly double[] CandidateScales = [0.001, 0.01, 0.1, 1, 10, 100, 1000];

    public static TagAiAdvice CheckCurrentConfig(
        TagDefinition tag,
        string? addressError,
        string? addressConflict,
        IReadOnlyList<string> ignoredConfigs,
        TagQualityDiagnosisReport? qualityReport = null)
    {
        var findings = new List<string>();
        var status = AiEvidenceStatus.Verified;

        if (!string.IsNullOrWhiteSpace(addressError))
        {
            findings.Add($"地址格式异常：{addressError}");
        }

        if (!string.IsNullOrWhiteSpace(addressConflict))
        {
            findings.Add($"地址冲突：{addressConflict}");
        }

        if (tag.Source == TagDataSource.Plc && tag.DataType != PlcDataType.String)
        {
            if (Math.Abs(tag.Scale) < 1e-12)
            {
                findings.Add("倍率为 0，会导致所有工程读数恒为 0，请核对是否误填。");
            }
            else if (Math.Abs(tag.Scale) >= 10000 || Math.Abs(tag.Scale) <= 0.0001)
            {
                findings.Add($"当前倍率 {tag.Scale:0.######} 处于极端量级，请核对 PLC 工程单位。");
                status = AiEvidenceStatus.PendingVerification;
            }
        }

        if (tag.Purpose == TagPurpose.QualityMeasurement && tag.DataType == PlcDataType.String)
        {
            findings.Add("质量测量点位选择了 String 类型，无法参与上下限数值判定。");
        }

        if (ignoredConfigs.Count > 0)
        {
            findings.Add($"存在 {ignoredConfigs.Count} 项在当前用途下不生效的草稿配置：{string.Join("、", ignoredConfigs.Take(4))}。");
        }

        if (qualityReport is not null && tag.Id > 0)
        {
            var tagFindings = qualityReport.Findings
                .Where(f => f.TagId == tag.Id || string.Equals(f.TagName, tag.Name, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var f in tagFindings.Take(3))
            {
                findings.Add($"[点位质量诊断] {f.DisplayTitle}：{f.Hint}");
                status = AiEvidenceStatus.Statistical;
            }
        }

        if (findings.Count == 0)
        {
            findings.Add("地址格式、数据类型、倍率/偏移与字段用途检查均正常。");
        }

        return new TagAiAdvice(
            ActionTitle: "AI 检查当前配置",
            EvidenceStatus: status,
            Summary: findings.Count == 1 && findings[0].Contains("正常", StringComparison.Ordinal)
                ? "当前点位配置未发现明显异常。"
                : $"发现 {findings.Count} 项配置关注点，请工程师逐项核对。",
            Findings: findings,
            ComparisonRows:
            [
                new("地址/字段", string.IsNullOrWhiteSpace(tag.Address) ? "未填" : tag.Address, string.IsNullOrWhiteSpace(addressError) ? "格式正常" : "需修正"),
                new("数据类型", tag.DataType.ToString(), tag.Purpose == TagPurpose.QualityMeasurement && tag.DataType == PlcDataType.String ? "建议改为数值类型" : "匹配"),
                new("倍率 / 偏移", $"{tag.Scale:0.####} / {tag.Offset:0.####}", Math.Abs(tag.Scale) < 1e-12 ? "倍率不能为 0" : "已配置")
            ],
            Caution: "以上仅为配置只读核查建议，修改后需工程师确认并保存。");
    }

    public static TagAiAdvice AnalyzeTrialRead(
        TagDefinition tag,
        double? rawNumeric,
        double? convertedNumeric,
        IReadOnlyList<double>? historyValues = null)
    {
        if (rawNumeric is not { } raw || convertedNumeric is not { } converted || !double.IsFinite(raw) || !double.IsFinite(converted))
        {
            return new TagAiAdvice(
                ActionTitle: "AI 分析试读结果",
                EvidenceStatus: AiEvidenceStatus.InsufficientData,
                Summary: "暂无有效的数值试读样本，请先点击「读取一次」获取原始值与工程值。",
                Findings: ["缺少在线试读样本，无法分析原始值与工程值偏差。"],
                ComparisonRows: []);
        }

        var scaleAdvice = RecommendScale(tag, raw, historyValues);
        var findings = new List<string>();
        var inSpec = (tag.LowerLimit is null || converted >= tag.LowerLimit)
                     && (tag.UpperLimit is null || converted <= tag.UpperLimit);
        findings.Add($"当前试读：原始值 {raw:0.####} → 工程值 {converted:0.####}{(string.IsNullOrWhiteSpace(tag.Unit) ? "" : " " + tag.Unit)}（{(inSpec ? "在规格限内" : "超出当前规格限")}）。");

        if (scaleAdvice.SuggestedScale is { } suggested && Math.Abs(suggested - tag.Scale) > 1e-9)
        {
            findings.Add(scaleAdvice.Summary);
        }

        return new TagAiAdvice(
            ActionTitle: "AI 分析试读结果",
            EvidenceStatus: historyValues is { Count: >= 5 } ? AiEvidenceStatus.Statistical : AiEvidenceStatus.PendingVerification,
            Summary: scaleAdvice.SuggestedScale is not null
                ? scaleAdvice.Summary
                : $"当前试读工程值 {converted:0.####}，与配置量程基本一致。",
            Findings: findings,
            ComparisonRows: scaleAdvice.ComparisonRows,
            SuggestedScale: scaleAdvice.SuggestedScale,
            Caution: "试读分析仅基于当前样本与历史/限值范围，请核对 PLC 工程单位或标准件读数。");
    }

    public static TagAiAdvice RecommendScale(
        TagDefinition tag,
        double? rawNumeric,
        IReadOnlyList<double>? historyValues = null)
    {
        var validHistory = historyValues?.Where(double.IsFinite).OrderBy(x => x).ToList() ?? [];
        double? targetLow = tag.LowerLimit;
        double? targetHigh = tag.UpperLimit;
        string rangeLabel;

        if (validHistory.Count >= 5)
        {
            var p10 = validHistory[(int)(validHistory.Count * 0.1)];
            var p90 = validHistory[(int)Math.Min(validHistory.Count - 1, validHistory.Count * 0.9)];
            targetLow ??= p10;
            targetHigh ??= p90;
            rangeLabel = $"{p10:0.##}～{p90:0.##}";
        }
        else if (targetLow is { } l && targetHigh is { } h)
        {
            rangeLabel = $"{l:0.##}～{h:0.##}";
        }
        else
        {
            rangeLabel = "暂无参考范围";
        }

        if (rawNumeric is not { } raw || !double.IsFinite(raw) || Math.Abs(raw) < 1e-12)
        {
            return new TagAiAdvice(
                ActionTitle: "AI 推荐倍率",
                EvidenceStatus: AiEvidenceStatus.InsufficientData,
                Summary: "缺少非零 PLC 原始值，请先读取一次再推荐倍率。",
                Findings: ["无法在无原始值的情况下推算 10 倍量级偏差。"],
                ComparisonRows: []);
        }

        var currentEng = raw * tag.Scale + tag.Offset;
        double? bestScale = null;
        if (targetLow is { } low && targetHigh is { } high && high >= low)
        {
            var mid = (low + high) / 2.0;
            var currentInRange = currentEng >= low && currentEng <= high;
            if (!currentInRange)
            {
                bestScale = CandidateScales
                    .Select(s => new { Scale = s, Eng = raw * s + tag.Offset })
                    .Where(x => x.Eng >= low && x.Eng <= high)
                    .OrderBy(x => Math.Abs(x.Eng - mid))
                    .Select(x => (double?)x.Scale)
                    .FirstOrDefault();
            }
        }

        var rows = new List<TagAiComparisonRow>
        {
            new("PLC原始值", raw.ToString("0.####", CultureInfo.InvariantCulture), raw.ToString("0.####", CultureInfo.InvariantCulture)),
            new("倍率", tag.Scale.ToString("0.######", CultureInfo.InvariantCulture), (bestScale ?? tag.Scale).ToString("0.######", CultureInfo.InvariantCulture)),
            new("工程值", currentEng.ToString("0.####", CultureInfo.InvariantCulture), (raw * (bestScale ?? tag.Scale) + tag.Offset).ToString("0.####", CultureInfo.InvariantCulture)),
            new("历史/规格范围", rangeLabel, rangeLabel)
        };

        if (bestScale is { } rec && Math.Abs(rec - tag.Scale) > 1e-9)
        {
            var ratio = tag.Scale / rec;
            var ratioText = ratio >= 1 ? $"{ratio:0.##}倍" : $"1/{1 / ratio:0.##}";
            return new TagAiAdvice(
                ActionTitle: "AI 推荐倍率",
                EvidenceStatus: validHistory.Count >= 5 ? AiEvidenceStatus.Statistical : AiEvidenceStatus.PendingVerification,
                Summary: $"倍率可能存在 {ratioText} 偏差：建议将倍率从 {tag.Scale:0.######} 调整为 {rec:0.######}，请核对 PLC 工程单位或标准件读数。",
                Findings: [$"按建议倍率 {rec:0.######} 换算后工程值为 {raw * rec + tag.Offset:0.####}，落在参考范围 {rangeLabel} 内。"],
                ComparisonRows: rows,
                SuggestedScale: rec,
                Caution: "应用候选倍率仅更新弹窗草稿，不会自动保存；请核对标准件读数后再保存。");
        }

        return new TagAiAdvice(
            ActionTitle: "AI 推荐倍率",
            EvidenceStatus: validHistory.Count >= 5 ? AiEvidenceStatus.Statistical : AiEvidenceStatus.PendingVerification,
            Summary: $"当前倍率 {tag.Scale:0.######} 与参考范围 {rangeLabel} 匹配，暂未发现明显量级偏差。",
            Findings: [$"当前工程值 {currentEng:0.####}。"],
            ComparisonRows: rows);
    }

    public static TagAiAdvice CheckAddressConflict(
        TagDefinition tag,
        string? addressError,
        string? addressConflict)
    {
        var findings = new List<string>();
        if (!string.IsNullOrWhiteSpace(addressError))
        {
            findings.Add($"地址校验失败：{addressError}");
        }

        if (!string.IsNullOrWhiteSpace(addressConflict))
        {
            findings.Add($"检测到地址重叠/冲突：{addressConflict}");
        }

        if (findings.Count == 0)
        {
            findings.Add($"地址 {tag.Address}（数据类型 {tag.DataType}）未与同站或同 PLC 其它点位/曲线/保留地址重叠。");
        }

        return new TagAiAdvice(
            ActionTitle: "AI 检查地址冲突",
            EvidenceStatus: AiEvidenceStatus.Verified,
            Summary: (!string.IsNullOrWhiteSpace(addressError) || !string.IsNullOrWhiteSpace(addressConflict))
                ? "存在地址格式或占用范围冲突，请调整后再保存。"
                : "未发现地址重叠或占用范围冲突。",
            Findings: findings,
            ComparisonRows:
            [
                new("当前地址", string.IsNullOrWhiteSpace(tag.Address) ? "未填" : tag.Address, string.IsNullOrWhiteSpace(addressConflict) ? "无冲突" : "存在冲突"),
                new("数据类型", tag.DataType.ToString(), tag.DataType == PlcDataType.String ? $"长度 {tag.Length}" : "标准字宽")
            ]);
    }

    public static TagAiAdvice CheckLimits(
        TagDefinition tag,
        IReadOnlyList<LimitFieldIssue> limitIssues,
        IReadOnlyList<Recipe> recipes)
    {
        var findings = new List<string>();
        foreach (var issue in limitIssues)
        {
            findings.Add($"限值错误：{issue.Message}");
        }

        if (tag.Purpose == TagPurpose.QualityMeasurement && tag.LowerLimit is null && tag.UpperLimit is null)
        {
            findings.Add("质量测量点位未设置规格上下限，采集时将无法自动判定超限 NG。");
        }

        var overrideCount = recipes.Sum(r => r.Limits.Count(l => l.TagId == tag.Id));
        if (recipes.Count > 0)
        {
            findings.Add($"当前共有 {recipes.Count} 个型号配方，其中 {overrideCount} 个配置了本点位的型号限值覆盖。");
        }

        if (findings.Count == 0)
        {
            findings.Add("规格限、预警限与目标值逻辑一致。");
        }

        return new TagAiAdvice(
            ActionTitle: "AI 检查限值",
            EvidenceStatus: AiEvidenceStatus.Verified,
            Summary: limitIssues.Count > 0
                ? $"发现 {limitIssues.Count} 处限值逻辑冲突，请修正后再保存。"
                : "规格限与型号覆盖检查完成。",
            Findings: findings,
            ComparisonRows:
            [
                new("规格下限 / 上限", $"{tag.LowerLimit?.ToString("0.####") ?? "—"} ～ {tag.UpperLimit?.ToString("0.####") ?? "—"}", limitIssues.Count == 0 ? "合法" : "有冲突"),
                new("预警下限 / 上限", $"{tag.WarningLowerLimit?.ToString("0.####") ?? "—"} ～ {tag.WarningUpperLimit?.ToString("0.####") ?? "—"}", "已检查"),
                new("型号覆盖数", overrideCount.ToString(CultureInfo.InvariantCulture), $"{recipes.Count} 个型号")
            ]);
    }

    public static TagTableDraftSuggestion? ParseTagTableDraft(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        var lines = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#') || line.Contains("点位名称", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Contains('\t')
                ? line.Split('\t', StringSplitOptions.TrimEntries)
                : line.Contains(',')
                    ? line.Split(',', StringSplitOptions.TrimEntries)
                    : line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (parts.Length < 2)
            {
                continue;
            }

            var name = parts[0];
            var address = parts[1];
            var dataType = parts.Length > 2 && Enum.TryParse<PlcDataType>(parts[2], true, out var dt)
                ? dt
                : PlcDataType.Float;
            var scale = parts.Length > 3 && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)
                ? s
                : 1.0;
            var unit = parts.Length > 4 && !string.IsNullOrWhiteSpace(parts[4]) ? parts[4] : null;
            double? lower = parts.Length > 5 && double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var l) ? l : null;
            double? upper = parts.Length > 6 && double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var u) ? u : null;

            return new TagTableDraftSuggestion(name, address, dataType, scale, unit, lower, upper);
        }

        return null;
    }
}
