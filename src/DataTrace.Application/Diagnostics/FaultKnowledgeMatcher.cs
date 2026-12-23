using System.Globalization;
using System.Text.RegularExpressions;

namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 纯相似度匹配器：把当前故障现象/工站/报警代码/PLC 品牌与历史案例逐项比较，
/// 输出达到阈值的案例总数、前 N 条最相似案例、相似度与命中理由。
/// </summary>
public static partial class FaultKnowledgeMatcher
{
    public const double DefaultSimilarityThreshold = 0.20;

    [GeneratedRegex(@"[a-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsciiTokenRegex();

    [GeneratedRegex(@"[\u4e00-\u9fff]+", RegexOptions.CultureInvariant)]
    private static partial Regex ChineseRunRegex();

    public static FaultKnowledgeMatchResult Match(
        FaultKnowledgeMatchRequest? request,
        IReadOnlyList<FaultKnowledgeCaseDetail>? cases,
        double threshold = DefaultSimilarityThreshold)
    {
        if (request is null || cases is null || cases.Count == 0)
        {
            return new FaultKnowledgeMatchResult(0, []);
        }

        var stationCode = NormalizeCode(request.StationCode);
        var alarmCode = NormalizeCode(request.AlarmCode);
        var brand = NormalizeText(request.PlcBrand);
        var equipmentTokens = Tokens(request.EquipmentName);
        var symptomTokens = Tokens($"{request.Symptom} {request.FaultData}");
        var rootCauseTokens = Tokens(request.RootCause);
        var hasQuery = stationCode.Length > 0 || alarmCode.Length > 0 || brand.Length > 0
                       || equipmentTokens.Count > 0 || symptomTokens.Count > 0 || rootCauseTokens.Count > 0;
        if (!hasQuery)
        {
            return new FaultKnowledgeMatchResult(0, []);
        }

        var take = Math.Clamp(request.Take, 1, 20);
        var candidates = new List<FaultKnowledgeMatch>();
        foreach (var item in cases)
        {
            if (request.ExcludeCaseId is { } excluded && item.Id == excluded)
            {
                continue;
            }

            var score = 0.0;
            var reasons = new List<string>();

            var caseStation = NormalizeCode(item.StationCode);
            if (stationCode.Length > 0 && caseStation.Length > 0
                && string.Equals(stationCode, caseStation, StringComparison.OrdinalIgnoreCase))
            {
                score += 0.25;
                reasons.Add($"同工站：{item.StationCode}");
            }

            var caseAlarm = NormalizeCode(item.AlarmCode);
            if (alarmCode.Length > 0 && caseAlarm.Length > 0)
            {
                if (string.Equals(alarmCode, caseAlarm, StringComparison.OrdinalIgnoreCase))
                {
                    score += 0.25;
                    reasons.Add($"同报警代码：{item.AlarmCode}");
                }
                else if (alarmCode.Length >= 3 && caseAlarm.Length >= 3
                         && (alarmCode.Contains(caseAlarm, StringComparison.OrdinalIgnoreCase)
                             || caseAlarm.Contains(alarmCode, StringComparison.OrdinalIgnoreCase)))
                {
                    score += 0.12;
                    reasons.Add($"报警代码相近：{item.AlarmCode}");
                }
            }

            if (brand.Length > 0 && string.Equals(brand, NormalizeText(item.PlcBrand), StringComparison.OrdinalIgnoreCase))
            {
                score += 0.05;
                reasons.Add($"同 PLC 品牌：{item.PlcBrand}");
            }

            if (equipmentTokens.Count > 0)
            {
                var equipmentSimilarity = Dice(equipmentTokens, Tokens(item.EquipmentName));
                if (equipmentSimilarity > 0)
                {
                    score += 0.10 * equipmentSimilarity;
                    if (equipmentSimilarity >= 0.35)
                    {
                        reasons.Add($"设备名称相似（{Percent(equipmentSimilarity)}）");
                    }
                }
            }

            if (symptomTokens.Count > 0)
            {
                var symptomSimilarity = Dice(symptomTokens, Tokens($"{item.Symptom} {item.FaultData}"));
                if (symptomSimilarity > 0)
                {
                    score += 0.30 * symptomSimilarity;
                    if (symptomSimilarity >= 0.22)
                    {
                        reasons.Add($"故障现象相似（{Percent(symptomSimilarity)}）");
                    }
                }
            }

            if (rootCauseTokens.Count > 0)
            {
                var rootSimilarity = Dice(rootCauseTokens, Tokens(item.RootCause));
                if (rootSimilarity > 0)
                {
                    score += 0.05 * rootSimilarity;
                    if (rootSimilarity >= 0.35)
                    {
                        reasons.Add($"根本原因描述相似（{Percent(rootSimilarity)}）");
                    }
                }
            }

            score = Math.Round(Math.Clamp(score, 0, 1), 4);
            if (score >= threshold - 1e-9 && reasons.Count > 0)
            {
                candidates.Add(new FaultKnowledgeMatch(item, score, reasons));
            }
        }

        var ordered = candidates
            .OrderByDescending(item => item.SimilarityScore)
            .ThenByDescending(item => item.Case.UpdatedAt)
            .ThenByDescending(item => item.Case.Id)
            .ToList();
        return new FaultKnowledgeMatchResult(ordered.Count, ordered.Take(take).ToList());
    }

    public static FaultKnowledgeMatchRequest FromDraft(FaultKnowledgeDraft draft, long? excludeCaseId = null)
        => new()
        {
            Symptom = draft.Symptom,
            EquipmentName = draft.EquipmentName,
            StationCode = draft.StationCode,
            PlcBrand = draft.PlcBrand,
            AlarmCode = draft.AlarmCode,
            FaultData = draft.FaultData,
            RootCause = draft.RootCause,
            ExcludeCaseId = excludeCaseId
        };

    public static FaultKnowledgeCaseDetail ToDetail(FaultKnowledgeDraft draft, long id = 0)
        => new(
            id,
            "",
            draft.Symptom,
            draft.EquipmentName,
            draft.StationId,
            draft.StationCode,
            draft.PlcBrand,
            draft.AlarmCode,
            draft.FaultData,
            draft.RootCause,
            draft.Solution,
            draft.HandlingDurationMinutes,
            draft.VerificationResult,
            draft.ConfigChangeRecord,
            draft.OccurredAt,
            draft.SourceIncidentId,
            draft.SourceIncidentNumber,
            draft.SourceIncidentTitle,
            draft.EvidenceLinks,
            false,
            "",
            draft.OccurredAt,
            "",
            DateTime.MinValue);

    private static IReadOnlySet<string> Tokens(string? text)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        var normalized = text.Trim().ToLowerInvariant();
        foreach (Match match in AsciiTokenRegex().Matches(normalized))
        {
            if (match.Value.Length >= 2)
            {
                result.Add(match.Value);
            }
        }

        foreach (Match match in ChineseRunRegex().Matches(normalized))
        {
            var run = match.Value;
            if (run.Length == 1)
            {
                result.Add(run);
                continue;
            }

            for (var index = 0; index < run.Length - 1; index++)
            {
                result.Add(run.Substring(index, 2));
            }

            if (run.Length <= 10)
            {
                result.Add(run);
            }
        }

        return result;
    }

    private static double Dice(IReadOnlySet<string> left, IReadOnlySet<string> right)
    {
        if (left.Count == 0 || right.Count == 0)
        {
            return 0;
        }

        var shared = left.Count(right.Contains);
        return shared == 0 ? 0 : 2.0 * shared / (left.Count + right.Count);
    }

    private static string NormalizeCode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        return new string(value.Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    private static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        return string.Join(' ', value.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Percent(double value)
        => (value * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
}
