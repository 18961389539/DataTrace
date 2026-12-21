using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 参与限值一致性校验的字段。枚举按点位弹窗里的控件顺序排列：
/// 规格下限、预警下限、目标值、预警上限、规格上限——"第一个错误字段"按此顺序取。
/// </summary>
public enum LimitField
{
    /// <summary>规格下限。</summary>
    SpecLower = 0,

    /// <summary>预警下限。</summary>
    WarningLower = 1,

    /// <summary>目标值。</summary>
    TargetValue = 2,

    /// <summary>预警上限。</summary>
    WarningUpper = 3,

    /// <summary>规格上限。</summary>
    SpecUpper = 4
}

/// <summary>字段级限值错误：哪一项越界，以及带实际数值、可直接展示给工程师的说明。</summary>
public sealed record LimitFieldIssue(LimitField Field, string Message);

/// <summary>
/// 字段级限值一致性校验：把原先只有一句话的 <see cref="TagLimits.ConsistencyError"/> 拆到具体字段，
/// 让界面能把提示挂到对应输入框下并标红。
/// </summary>
/// <remarks>
/// 规则与 <see cref="TagLimits.ConsistencyError"/> 完全一致（同一套限值口径），只是带上了字段归属与数值；
/// 持久化、型号限值解析等仍以 <see cref="TagLimits.ConsistencyError"/> 为准，避免两处规则漂移。
/// </remarks>
public static class LimitFieldValidator
{
    /// <summary>数值展示：至少保留 1 位小数（6 → 6.0），最多 12 位有效小数，不出现浮点尾差。</summary>
    private const string NumberFormat = "0.0############";

    public static IReadOnlyList<LimitFieldIssue> Validate(TagLimits limits)
    {
        var issues = new List<LimitFieldIssue>();

        // 规格上下限必须严格递增：上限不高于下限时，问题归结到规格上限。
        if (limits.Upper is { } upper && limits.Lower is { } lower && upper <= lower)
        {
            issues.Add(new LimitFieldIssue(
                LimitField.SpecUpper,
                $"规格上限 {Format(upper)} 不高于规格下限 {Format(lower)}，请调整。"));
        }

        // 预警上限必须大于预警下限：问题归结到预警上限。
        if (limits.WarningUpper is { } warningUpper && limits.WarningLower is { } warningLower
            && warningUpper <= warningLower)
        {
            issues.Add(new LimitFieldIssue(
                LimitField.WarningUpper,
                $"预警上限 {Format(warningUpper)} 不高于预警下限 {Format(warningLower)}，请调整。"));
        }

        // 黄线必须在红线内侧：预警下限不能低于规格下限。
        if (limits.WarningLower is { } warnLow && limits.Lower is { } specLow && warnLow < specLow)
        {
            issues.Add(new LimitFieldIssue(
                LimitField.WarningLower,
                $"预警下限 {Format(warnLow)} 低于规格下限 {Format(specLow)}，请调整。"));
        }

        // 黄线必须在红线内侧：预警上限不能高于规格上限。
        if (limits.WarningUpper is { } warnHigh && limits.Upper is { } specHigh && warnHigh > specHigh)
        {
            issues.Add(new LimitFieldIssue(
                LimitField.WarningUpper,
                $"预警上限 {Format(warnHigh)} 超过规格上限 {Format(specHigh)}，请调整。"));
        }

        // 目标值必须落在规格带内：越界都归结到目标值。
        if (limits.Target is { } target)
        {
            if (limits.Lower is { } targetLow && target < targetLow)
            {
                issues.Add(new LimitFieldIssue(
                    LimitField.TargetValue,
                    $"目标值 {Format(target)} 低于规格下限 {Format(targetLow)}，请调整。"));
            }

            if (limits.Upper is { } targetHigh && target > targetHigh)
            {
                issues.Add(new LimitFieldIssue(
                    LimitField.TargetValue,
                    $"目标值 {Format(target)} 超过规格上限 {Format(targetHigh)}，请调整。"));
            }
        }

        // 按控件顺序输出：保存时聚焦的第一个错误字段就是界面从上往下最先看到的那个。
        return issues.OrderBy(issue => (int)issue.Field).ToList();
    }

    private static string Format(double value) => value.ToString(NumberFormat, CultureInfo.InvariantCulture);
}
