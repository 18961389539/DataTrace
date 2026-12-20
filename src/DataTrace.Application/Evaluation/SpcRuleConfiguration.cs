using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Evaluation;

/// <summary>SPC 规则与能力指数配置：支持不同产品独立基线、班次与工站分组。</summary>
public sealed record SpcRuleConfiguration(
    bool SinglePointBeyondLimit = true,
    int ConsecutiveSameSideCount = 9,
    int ConsecutiveMonotonicCount = 6,
    int? RunRuleLength = 14,
    int TwoOfThreeWindow = 3,
    int TwoOfThreeCount = 2,
    bool EnableCpk = true,
    bool EnablePpl = true,
    bool EnablePpu = true,
    double CpkTarget = 1.33,
    double CpkMinimum = 1.0,
    bool UseProductBaseline = true,
    bool GroupByShift = true,
    bool GroupByStation = true,
    IReadOnlyDictionary<string, double>? ProductBaselines = null,
    IReadOnlyDictionary<string, double>? ShiftBaselines = null)
{
    public static SpcRuleConfiguration Default { get; } = new();

    /// <summary>转换为领域层 SPC 判异规则位掩码。</summary>
    public int ToRuleMask()
    {
        var mask = 0;
        if (SinglePointBeyondLimit)
        {
            mask |= 1 << (int)SpcRule.BeyondControlLimit;
        }

        if (ConsecutiveSameSideCount > 0)
        {
            mask |= 1 << (int)SpcRule.NineOnOneSide;
        }

        if (ConsecutiveMonotonicCount > 0)
        {
            mask |= 1 << (int)SpcRule.SixMonotonic;
        }

        if (RunRuleLength is > 0)
        {
            mask |= 1 << (int)SpcRule.FourteenAlternating;
        }

        if (TwoOfThreeWindow > 0 && TwoOfThreeCount > 0)
        {
            mask |= 1 << (int)SpcRule.TwoOfThreeBeyondTwoSigma;
        }

        return mask;
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (ConsecutiveSameSideCount is > 0 and < 2)
        {
            errors.Add("连续同侧点数必须至少为 2，或设为 0 关闭");
        }

        if (ConsecutiveMonotonicCount is > 0 and < 3)
        {
            errors.Add("连续单调点数必须至少为 3，或设为 0 关闭");
        }

        if (TwoOfThreeWindow > 0 && TwoOfThreeCount > TwoOfThreeWindow)
        {
            errors.Add("窗口内超限点数不能大于窗口长度");
        }

        if (CpkTarget < CpkMinimum)
        {
            errors.Add("Cpk 目标值不能低于最低接受值");
        }

        return errors;
    }

    /// <summary>按型号/班次/工站解析独立基线偏移（没有专用基线时回退全局 0）。</summary>
    public double ResolveBaselineOffset(string? recipeCode, string? shiftCode, string? stationCode)
    {
        if (!UseProductBaseline)
        {
            return 0;
        }

        if (!string.IsNullOrWhiteSpace(recipeCode) && ProductBaselines is { Count: > 0 })
        {
            foreach (var pair in ProductBaselines)
            {
                if (string.Equals(pair.Key, recipeCode, StringComparison.OrdinalIgnoreCase))
                {
                    return GroupByShift && !string.IsNullOrWhiteSpace(shiftCode) && ShiftBaselines is { Count: > 0 }
                        ? pair.Value + ShiftBaselines.GetValueOrDefault(shiftCode)
                        : pair.Value;
                }
            }
        }

        if (GroupByStation && !string.IsNullOrWhiteSpace(stationCode) && ProductBaselines is { Count: > 0 })
        {
            var stationKey = $"{recipeCode}:{stationCode}";
            if (ProductBaselines.TryGetValue(stationKey, out var offset))
            {
                return offset;
            }
        }

        return 0;
    }

    /// <summary>对过程能力报告按配置计算能力结论与指数判定。</summary>
    public SpcCapabilityAssessment AssessCapability(SpcSummary summary)
    {
        var indices = new List<string>();
        if (EnableCpk) indices.Add($"Cpk={summary.Cpk:0.##}");
        if (EnablePpl) indices.Add($"Ppl={summary.Cpl:0.##}");
        if (EnablePpu) indices.Add($"Ppu={summary.Cpu:0.##}");

        var worst = new[] { EnableCpk ? summary.Cpk : null, EnablePpl ? summary.Cpl : null, EnablePpu ? summary.Cpu : null }
            .Where(x => x is not null)
            .Select(x => x!.Value)
            .DefaultIfEmpty(double.NaN)
            .Min();
        var verdict = double.IsNaN(worst)
            ? SpcVerdict.InsufficientData
            : worst >= CpkTarget ? SpcVerdict.Capable
            : worst >= CpkMinimum ? SpcVerdict.Marginal
            : SpcVerdict.Incapable;
        return new SpcCapabilityAssessment(verdict, indices, summary.Cpk, summary.Cpl, summary.Cpu);
    }
}

public sealed record SpcCapabilityAssessment(
    SpcVerdict Verdict,
    IReadOnlyList<string> Indices,
    double? Cpk,
    double? Ppl,
    double? Ppu);
