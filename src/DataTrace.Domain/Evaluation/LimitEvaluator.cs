using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 点位限值判定。区间为闭区间（等于边界算合格）。
/// 分三级限值：规格限（红线，超出判废）、预警限（黄线，只提示）、目标值（不参与判定）。
/// </summary>
/// <remarks>
/// 判定吃的是 <see cref="TagLimits"/>（生效限值），而不是点位自身的字段 ——
/// 这样切换产品型号时不需要改动点位定义。要按点位默认限值判定，
/// 用 <see cref="TagLimits.From(TagDefinition)"/> 取一组再传进来。
/// </remarks>
public static class LimitEvaluator
{
    /// <summary>单点位三态判定。只有 <see cref="LimitStatus.OutOfSpec"/> 意味着判废。</summary>
    public static LimitStatus Evaluate(TagLimits limits, double? numeric, bool isRequired)
        => Explain(limits, numeric, isRequired).Status;

    /// <summary>单点位判定并生成规则解释（规则名、实际值、生效限值、结论与规则版本）。</summary>
    public static LimitEvaluation Explain(TagLimits limits, double? numeric, bool isRequired)
    {
        RuleExplanation Make(string rule, string result, string message, double? actual = null, string version = RuleExplanation.DefaultRuleVersion)
            => new()
            {
                Rule = rule,
                Actual = actual,
                LowerLimit = limits.Lower,
                UpperLimit = limits.Upper,
                WarningLowerLimit = limits.WarningLower,
                WarningUpperLimit = limits.WarningUpper,
                Result = result,
                RuleVersion = version,
                Message = message
            };

        if (numeric is null)
        {
            // 空值无法判限，是否算异常完全取决于该点位是否必填（与限值无关）。
            return isRequired
                ? new(LimitStatus.OutOfSpec, Make("Required", "Ng", "必填点位无有效读数"))
                : new(LimitStatus.None, Make("None", "None", "点位非必填且无读数"));
        }

        var value = numeric.Value;
        if (!double.IsFinite(value))
        {
            return new(LimitStatus.OutOfSpec, Make("NonFinite", "Ng", "读数不是有限数值"));
        }

        // 规格限优先：一旦越界直接判废，不再看预警带。
        if (limits.Lower is { } lower && value < lower)
        {
            return new(LimitStatus.OutOfSpec,
                Make("LowerLimit", "Ng", $"实测值 {value:0.###} 低于规格下限 {lower:0.###}", value));
        }

        if (limits.Upper is { } upper && value > upper)
        {
            return new(LimitStatus.OutOfSpec,
                Make("UpperLimit", "Ng", $"实测值 {value:0.###} 高于规格上限 {upper:0.###}", value));
        }

        // 预警带只朝规格带内侧生效。若现场把黄线配到了红线之外，
        // 这里按红线收敛，避免出现"既不超规格又算预警"的矛盾状态。
        if (limits.WarningLower is { } warningLower && value < EffectiveLower(limits, warningLower))
        {
            return new(LimitStatus.Warning,
                Make("WarningLowerLimit", "Warning",
                    $"实测值 {value:0.###} 低于预警下限 {warningLower:0.###}", value));
        }

        if (limits.WarningUpper is { } warningUpper && value > EffectiveUpper(limits, warningUpper))
        {
            return new(LimitStatus.Warning,
                Make("WarningUpperLimit", "Warning",
                    $"实测值 {value:0.###} 高于预警上限 {warningUpper:0.###}", value));
        }

        return limits.HasAny
            ? new(LimitStatus.InSpec, Make("InSpec", "Ok", "实测值在规格限内", value))
            : new(LimitStatus.None, Make("None", "None", "未配置限值，不参与判定", value));
    }

    /// <summary>按点位默认限值判定（不含型号覆盖）。</summary>
    public static LimitStatus Evaluate(TagDefinition tag, double? numeric)
        => Evaluate(TagLimits.From(tag), numeric, tag.IsRequired);

    /// <summary>是否超出规格限（规格限越界，或必填点位取空）。</summary>
    public static bool IsOutOfLimit(TagDefinition tag, double? numeric)
        => Evaluate(tag, numeric) == LimitStatus.OutOfSpec;

    /// <summary>预警下界的实际生效值：不严于规格下限。</summary>
    private static double EffectiveLower(TagLimits limits, double warningLower)
        => limits.Lower is { } spec ? Math.Max(warningLower, spec) : warningLower;

    /// <summary>预警上界的实际生效值：不宽于规格上限。</summary>
    private static double EffectiveUpper(TagLimits limits, double warningUpper)
        => limits.Upper is { } spec ? Math.Min(warningUpper, spec) : warningUpper;

    public static Judgement Combine(IEnumerable<Judgement> items)
    {
        var list = items.ToList();
        if (list.Count == 0)
        {
            return Judgement.None;
        }

        if (list.Any(x => x == Judgement.Ng))
        {
            return Judgement.Ng;
        }

        if (list.All(x => x == Judgement.None))
        {
            return Judgement.None;
        }

        return Judgement.Ok;
    }
}
