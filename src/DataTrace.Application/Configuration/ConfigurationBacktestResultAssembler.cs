using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

internal static class ConfigurationBacktestResultAssembler
{
    public static ConfigurationBacktestRecordResult Build(string monthKey, BacktestRecordEvaluation evaluation)
    {
        var record = evaluation.Record;
        var outcome = evaluation.Outcome;
        var changed = outcome is ConfigurationBacktestOutcome.OkToNg or ConfigurationBacktestOutcome.NgToOk;
        var originalVerdict = evaluation.Original.Verdict;
        var newVerdict = evaluation.Candidate.Verdict;

        var reasons = evaluation.Original.Reasons
            .Concat(evaluation.Candidate.Reasons)
            .Distinct()
            .OrderBy(r => r)
            .ToList();
        var details = new List<string>();
        foreach (var detail in evaluation.Original.ReasonDetails)
        {
            details.Add($"原配置：{detail}");
        }

        foreach (var detail in evaluation.Candidate.ReasonDetails)
        {
            details.Add($"新配置：{detail}");
        }

        var tags = BuildTagResults(evaluation);
        var curves = BuildCurveResults(evaluation);
        var changeReason = outcome == ConfigurationBacktestOutcome.Unbacktestable
            ? BuildUnbacktestableReason(reasons, evaluation)
            : changed
                ? BuildChangeReason(evaluation, tags, curves)
                : "判定未变化";

        var (matchesActual, mismatchReason) = EvaluateOriginalConsistency(evaluation);

        return new ConfigurationBacktestRecordResult(
            monthKey,
            record.Id,
            record.SerialNo,
            record.PalletCode,
            record.StationId,
            record.StationCode,
            record.RecipeCode,
            record.WorkOrderId,
            record.WorkOrderCodeSnapshot,
            record.TriggerTime,
            record.ResultCode,
            record.Judgement,
            originalVerdict,
            newVerdict,
            outcome,
            changed,
            changeReason,
            matchesActual,
            mismatchReason,
            evaluation.UsedCapturedRevision ? evaluation.OriginalRevisionId : null,
            reasons,
            details,
            tags,
            curves);
    }

    private static List<ConfigurationBacktestTagResult> BuildTagResults(BacktestRecordEvaluation evaluation)
    {
        var results = new List<ConfigurationBacktestTagResult>();
        var tagIds = evaluation.Original.TagOutcomes.Keys
            .Union(evaluation.Candidate.TagOutcomes.Keys)
            .OrderBy(id => id);
        foreach (var tagId in tagIds)
        {
            evaluation.Original.TagOutcomes.TryGetValue(tagId, out var oldOutcome);
            evaluation.Candidate.TagOutcomes.TryGetValue(tagId, out var newOutcome);
            if (!ShouldIncludeTag(oldOutcome, newOutcome))
            {
                continue;
            }

            var name = newOutcome?.TagName ?? oldOutcome?.TagName ?? $"#{tagId}";
            var unit = newOutcome?.Unit ?? oldOutcome?.Unit;
            var detail = CombineDetail(oldOutcome?.Detail, newOutcome?.Detail);
            results.Add(new ConfigurationBacktestTagResult(
                tagId,
                name,
                unit,
                oldOutcome?.ValueText ?? "—",
                newOutcome?.ValueText ?? "—",
                oldOutcome?.Verdict ?? "—",
                newOutcome?.Verdict ?? "—",
                oldOutcome?.Rule,
                newOutcome?.Rule,
                oldOutcome?.LimitsText,
                newOutcome?.LimitsText,
                detail));
        }

        return results;
    }

    private static bool ShouldIncludeTag(BacktestTagOutcome? oldOutcome, BacktestTagOutcome? newOutcome)
    {
        if (oldOutcome is null || newOutcome is null)
        {
            var present = oldOutcome ?? newOutcome;
            return present is not null
                   && present.Verdict is not (ConfigurationBacktestVerdictTokens.Skipped or ConfigurationBacktestVerdictTokens.NotJudged);
        }

        if (oldOutcome.Verdict != newOutcome.Verdict)
        {
            return true;
        }

        if (oldOutcome.ValueText != newOutcome.ValueText
            || oldOutcome.LimitsText != newOutcome.LimitsText
            || oldOutcome.Rule != newOutcome.Rule
            || oldOutcome.Detail != newOutcome.Detail)
        {
            return true;
        }

        return oldOutcome.Verdict is ConfigurationBacktestVerdictTokens.Ng
            or ConfigurationBacktestVerdictTokens.Invalid
            or ConfigurationBacktestVerdictTokens.Warning
            or ConfigurationBacktestVerdictTokens.Unbacktestable;
    }

    private static List<ConfigurationBacktestCurveResult> BuildCurveResults(BacktestRecordEvaluation evaluation)
    {
        var oldByKey = FlattenCurves(evaluation.Original);
        var newByKey = FlattenCurves(evaluation.Candidate);
        var results = new List<ConfigurationBacktestCurveResult>();
        foreach (var key in oldByKey.Keys.Union(newByKey.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            oldByKey.TryGetValue(key, out var oldItem);
            newByKey.TryGetValue(key, out var newItem);
            var oldVerdict = oldItem?.Verdict;
            var newVerdict = newItem?.Verdict;
            var include = oldVerdict != newVerdict
                          || oldVerdict == ConfigurationBacktestVerdictTokens.Ng
                          || newVerdict == ConfigurationBacktestVerdictTokens.Ng
                          || oldItem?.Reason != newItem?.Reason;
            if (!include)
            {
                continue;
            }

            var sample = newItem ?? oldItem!;
            results.Add(new ConfigurationBacktestCurveResult(
                sample.CurveDefinitionId,
                sample.CurveCode,
                sample.CurveName,
                sample.SeriesName,
                oldVerdict ?? "—",
                newVerdict ?? "—",
                oldItem?.Reason,
                newItem?.Reason));
        }

        return results;
    }

    private static Dictionary<string, BacktestCurveSeriesOutcome> FlattenCurves(BacktestSideEvaluation side)
    {
        var map = new Dictionary<string, BacktestCurveSeriesOutcome>(StringComparer.OrdinalIgnoreCase);
        foreach (var curve in side.CurveOutcomes)
        {
            foreach (var series in curve.Series)
            {
                var key = $"{series.CurveCode}|{series.SeriesName}";
                map.TryAdd(key, series);
            }
        }

        return map;
    }

    private static string BuildChangeReason(
        BacktestRecordEvaluation evaluation,
        IReadOnlyList<ConfigurationBacktestTagResult> tags,
        IReadOnlyList<ConfigurationBacktestCurveResult> curves)
    {
        var parts = new List<string>();
        foreach (var tag in tags)
        {
            var oldNg = tag.OldVerdict == ConfigurationBacktestVerdictTokens.Ng;
            var newNg = tag.NewVerdict == ConfigurationBacktestVerdictTokens.Ng;
            if (oldNg == newNg)
            {
                continue;
            }

            var oldText = ConfigurationBacktestText.VerdictTokenText(tag.OldVerdict);
            var newText = ConfigurationBacktestText.VerdictTokenText(tag.NewVerdict);
            var detail = !string.IsNullOrWhiteSpace(tag.Detail) ? $"；{tag.Detail}" : "";
            var limits = !string.IsNullOrWhiteSpace(tag.NewLimits) && newNg ? $"（新限值：{tag.NewLimits}）" : "";
            parts.Add($"{tag.TagName}：{oldText}→{newText}{limits}{detail}");
        }

        foreach (var curve in curves)
        {
            var oldNg = curve.OldVerdict == ConfigurationBacktestVerdictTokens.Ng;
            var newNg = curve.NewVerdict == ConfigurationBacktestVerdictTokens.Ng;
            if (oldNg == newNg)
            {
                continue;
            }

            var reason = newNg ? curve.NewReason : curve.OldReason;
            parts.Add($"{curve.CurveCode}/{curve.SeriesName}：{ConfigurationBacktestText.VerdictTokenText(curve.OldVerdict)}→{ConfigurationBacktestText.VerdictTokenText(curve.NewVerdict)}{(string.IsNullOrWhiteSpace(reason) ? "" : $"（{reason}）")}");
        }

        if (parts.Count > 0)
        {
            return string.Join("；", parts);
        }

        return $"判定由{ConfigurationBacktestText.VerdictText(evaluation.Original.Verdict)}变为{ConfigurationBacktestText.VerdictText(evaluation.Candidate.Verdict)}";
    }

    private static string BuildUnbacktestableReason(
        IReadOnlyList<ConfigurationBacktestUnbacktestableReason> reasons,
        BacktestRecordEvaluation evaluation)
    {
        var labels = reasons.Select(ConfigurationBacktestText.UnbacktestableReasonText).Distinct();
        var sampleDetail = evaluation.Original.ReasonDetails.Concat(evaluation.Candidate.ReasonDetails).FirstOrDefault();
        var labelText = string.Join("、", labels);
        return string.IsNullOrWhiteSpace(sampleDetail) ? labelText : $"{labelText}：{sampleDetail}";
    }

    private static (bool? Matches, string? MismatchReason) EvaluateOriginalConsistency(BacktestRecordEvaluation evaluation)
    {
        if (evaluation.IsUnbacktestable || evaluation.Original.Verdict == ConfigurationBacktestVerdict.Unbacktestable)
        {
            return (null, null);
        }

        var record = evaluation.Record;
        var actualNg = record.Judgement == Judgement.Ng;
        var originalNg = evaluation.Original.Verdict == ConfigurationBacktestVerdict.Ng;
        if (actualNg == originalNg)
        {
            return (true, null);
        }

        if (actualNg)
        {
            var codeText = ResultCodes.Describe(record.ResultCode);
            var isQualityCode = record.ResultCode is ResultCodes.Success or ResultCodes.QualityRejected;
            if (record.ResultCode == ResultCodes.DataValidationFailed)
            {
                return (false,
                    $"实际判定 NG（结果码：{codeText}），原配置按已保存数据复算为合格；差异可能来自采集侧缺测/无效值与可回算数据口径不同");
            }

            if (!isQualityCode)
            {
                return (false,
                    $"实际判定 NG（结果码：{codeText}），非质量超限导致；原配置按可回测数据复算为合格");
            }

            var errorText = string.IsNullOrWhiteSpace(record.ErrorMessage) ? "" : $"（{record.ErrorMessage}）";
            return (false, $"实际判定 NG{errorText}，原配置复算为合格");
        }

        var reasons = evaluation.Original.TagOutcomes.Values
            .Where(t => t.Verdict == ConfigurationBacktestVerdictTokens.Ng)
            .Select(t => $"{t.TagName}：{t.Detail ?? t.Rule}")
            .Take(3)
            .ToList();
        var reasonText = reasons.Count > 0 ? $"：{string.Join("；", reasons)}" : "";
        return (false, $"实际判定{JudgementText(record.Judgement)}，原配置复算为 NG{reasonText}");
    }

    private static string JudgementText(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "合格",
        Judgement.Ng => "不合格",
        _ => "未判定"
    };

    private static string? CombineDetail(string? oldDetail, string? newDetail)
    {
        if (string.IsNullOrWhiteSpace(oldDetail) && string.IsNullOrWhiteSpace(newDetail))
        {
            return null;
        }

        if (string.Equals(oldDetail ?? "", newDetail ?? "", StringComparison.Ordinal))
        {
            return oldDetail;
        }

        return $"原：{oldDetail ?? "—"}；新：{newDetail ?? "—"}";
    }
}
