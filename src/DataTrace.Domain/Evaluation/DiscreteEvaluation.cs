using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 状态码映射的一行：PLC 数值 → 显示名称 → 判定 → 显示颜色。
/// 落库为 Tags.StatusCodeMapJson（JSON 数组），形状与视觉检测设备的状态码表一致。
/// </summary>
public sealed record StatusCodeEntry(string Code, string DisplayName, StatusVerdict Verdict, string Color)
{
    /// <summary>未填颜色时按结论取默认色（OK 绿 / NG 红 / 待处理 灰 / 异常 橙）。</summary>
    public string EffectiveColor
        => string.IsNullOrWhiteSpace(Color) ? StatusVerdictRules.DefaultColor(Verdict) : Color;
}

/// <summary>状态码映射表的解析/序列化（宽容解析：坏 JSON 当空表，不让一条坏配置拖垮采集）。</summary>
public static class StatusCodeMap
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static IReadOnlyList<StatusCodeEntry> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<StatusCodeEntry>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>空表序列化为 null（老库列保持 NULL，不写噪声）。</summary>
    public static string? Serialize(IEnumerable<StatusCodeEntry>? entries)
    {
        var list = entries?.Where(entry => entry is not null).ToList() ?? [];
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, JsonOptions);
    }

    /// <summary>按码值查找映射行（不区分大小写，数字码统一走 <see cref="DiscreteCode.KeyOf"/> 归一）。</summary>
    public static StatusCodeEntry? Find(IReadOnlyList<StatusCodeEntry> entries, string codeKey)
        => entries.FirstOrDefault(entry => string.Equals(entry.Code.Trim(), codeKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>允许/禁止值集合：JSON 字符串数组。空集合序列化为 null。</summary>
    public static IReadOnlyList<string> ParseSet(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string? SerializeSet(IEnumerable<string>? values)
    {
        var list = values?
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, JsonOptions);
    }
}

/// <summary>离散码值归一：数值按「0.######」不变量格式化，文本去空白，保证 1 与 "1" 命中同一行。</summary>
public static class DiscreteCode
{
    public static string KeyOf(double? numeric, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text.Trim();
        }

        return numeric is { } value && double.IsFinite(value)
            ? value.ToString("0.######", CultureInfo.InvariantCulture)
            : "";
    }
}

/// <summary>
/// 离散/状态码判定结果。质量结论只有三种落点：
/// OK → 合格；NG → 质量判废；待处理/异常/未知 → 采集失败（不算质量废，但绝不放行）。
/// </summary>
public sealed record DiscreteEvaluationResult(
    LimitStatus Status,
    StatusVerdict? Verdict,
    string? DisplayName,
    string? Color,
    string Rule,
    string Message,
    bool QualityRejected,
    bool ValidationError)
{
    /// <summary>产品位初判：未判定不投票（None），其余按结论投票。</summary>
    public Judgement Judgement => Status switch
    {
        LimitStatus.InSpec => Judgement.Ok,
        LimitStatus.OutOfSpec => Judgement.Ng,
        _ => Judgement.None
    };
}

/// <summary>
/// 离散结果与状态码判定（非数值范围模式的统一入口）。
/// </summary>
/// <remarks>
/// 与 <see cref="LimitEvaluator"/> 同级的纯计算：给定点位配置与读数，产出结论/解释/落库快照字段。
/// 试读（<c>TrialTagDecoder</c>）与正式采集（<c>QualityEvaluator</c>）共用这里，保证两边口径一致。
/// 语义要点：
/// 1. 身份/诊断用途（<see cref="TagPurposeRules.CanJudgeAgainstLimits"/> 为 false）只做解释映射，
///    状态码映射照样给出显示名/结论/颜色，但不参与产品质量判定；
/// 2. 判定用途下，只有映射为 OK 才放行；NG 计质量判废，待处理/异常/未知码按采集失败处理；
/// 3. 未配置判定值（集合为空、指定值为空）视为"无从判定"，与未配置限值同口径（不投票、不判废）。
/// </remarks>
public static class DiscreteEvaluator
{
    public const string RuleEquals = "Equals";
    public const string RuleNotEquals = "NotEquals";
    public const string RuleAllowedSet = "AllowedSet";
    public const string RuleForbiddenSet = "ForbiddenSet";
    public const string RuleStatusCodeMap = "StatusCodeMap";
    public const string RuleRecordOnly = "RecordOnly";

    /// <summary>数值范围模式不走这里（继续用 <see cref="LimitEvaluator"/>），调用方按模式分流。</summary>
    public static DiscreteEvaluationResult Evaluate(TagDefinition tag, double? numeric, string? text)
    {
        var canJudge = tag.Purpose.CanJudgeAgainstLimits();

        if (tag.EvaluationMode == TagEvaluationMode.RecordOnly)
        {
            return new DiscreteEvaluationResult(
                LimitStatus.None, null, null, null, RuleRecordOnly,
                "仅记录，不参与判定", false, false);
        }

        // 非有限数值与限值链同口径：读数无效不是产品 NG，是采集侧问题。
        if (numeric is { } raw && !double.IsFinite(raw))
        {
            return new DiscreteEvaluationResult(
                LimitStatus.OutOfSpec, null, null, null, RuleOf(tag.EvaluationMode),
                "读数不是有限数值", false, true);
        }

        var codeKey = DiscreteCode.KeyOf(numeric, text);
        if (codeKey.Length == 0)
        {
            // 没读到值不等于超限：必填取空按缺测处理，非必填只记录。
            return tag.IsRequired
                ? new DiscreteEvaluationResult(
                    LimitStatus.OutOfSpec, null, null, null, RuleOf(tag.EvaluationMode),
                    "必填点位无有效读数", false, true)
                : new DiscreteEvaluationResult(
                    LimitStatus.None, null, null, null, RuleOf(tag.EvaluationMode),
                    "点位非必填且无读数", false, false);
        }

        return tag.EvaluationMode switch
        {
            TagEvaluationMode.StatusCodeMap => EvaluateStatusMap(tag, codeKey, canJudge),
            TagEvaluationMode.Equals => CompareSingle(tag, codeKey, canJudge, RuleEquals,
                match => match, value => $"状态码 {value} 不等于指定值"),
            TagEvaluationMode.NotEquals => CompareSingle(tag, codeKey, canJudge, RuleNotEquals,
                match => !match, value => $"状态码 {value} 等于禁止的指定值"),
            TagEvaluationMode.AllowedSet => CompareSet(tag, codeKey, canJudge, RuleAllowedSet,
                inSet => inSet, value => $"状态码 {value} 不在允许值集合内"),
            TagEvaluationMode.ForbiddenSet => CompareSet(tag, codeKey, canJudge, RuleForbiddenSet,
                inSet => !inSet, value => $"状态码 {value} 命中禁止值集合"),
            // NumericRange 由调用方分流到 LimitEvaluator；兜底按仅记录处理，绝不误判废。
            _ => new DiscreteEvaluationResult(
                LimitStatus.None, null, null, null, RuleRecordOnly,
                "仅记录，不参与判定", false, false)
        };
    }

    private static string RuleOf(TagEvaluationMode mode) => mode switch
    {
        TagEvaluationMode.Equals => RuleEquals,
        TagEvaluationMode.NotEquals => RuleNotEquals,
        TagEvaluationMode.AllowedSet => RuleAllowedSet,
        TagEvaluationMode.ForbiddenSet => RuleForbiddenSet,
        TagEvaluationMode.StatusCodeMap => RuleStatusCodeMap,
        _ => RuleRecordOnly
    };

    private static DiscreteEvaluationResult EvaluateStatusMap(TagDefinition tag, string codeKey, bool canJudge)
    {
        var entries = StatusCodeMap.Parse(tag.StatusCodeMapJson);
        var entry = StatusCodeMap.Find(entries, codeKey);
        if (entry is null)
        {
            // 映射表没盖住的码值是配置缺口：身份/诊断只提示，判定用途按无效数据拦下。
            return canJudge
                ? new DiscreteEvaluationResult(
                    LimitStatus.OutOfSpec, StatusVerdict.Unknown, null, null, RuleStatusCodeMap,
                    $"状态码 {codeKey} 未在映射表中定义", false, true)
                : new DiscreteEvaluationResult(
                    LimitStatus.None, StatusVerdict.Unknown, null, null, RuleStatusCodeMap,
                    $"状态码 {codeKey} 未在映射表中定义（该用途不参与产品质量判定）", false, false);
        }

        var verdict = entry.Verdict;
        var display = string.IsNullOrWhiteSpace(entry.DisplayName) ? codeKey : entry.DisplayName.Trim();
        var color = entry.EffectiveColor;
        if (!canJudge)
        {
            // 诊断/状态用途：允许状态码映射解释数值，但不参与产品质量判定。
            return new DiscreteEvaluationResult(
                LimitStatus.None, verdict, display, color, RuleStatusCodeMap,
                $"状态码 {codeKey} → {display}（{VerdictLabel(verdict)}，仅解释显示，不参与产品质量判定）",
                false, false);
        }

        return verdict switch
        {
            StatusVerdict.Ok => new DiscreteEvaluationResult(
                LimitStatus.InSpec, verdict, display, color, RuleStatusCodeMap,
                $"状态码 {codeKey} → {display}（OK）", false, false),
            StatusVerdict.Ng => new DiscreteEvaluationResult(
                LimitStatus.OutOfSpec, verdict, display, color, RuleStatusCodeMap,
                $"状态码 {codeKey} → {display}（NG）", true, false),
            // 待处理/异常绝不放行，但也不算产品质量 NG：归入采集失败（没采成）。
            StatusVerdict.Pending => new DiscreteEvaluationResult(
                LimitStatus.OutOfSpec, verdict, display, color, RuleStatusCodeMap,
                $"状态码 {codeKey} → {display}（待处理）", false, true),
            _ => new DiscreteEvaluationResult(
                LimitStatus.OutOfSpec, verdict, display, color, RuleStatusCodeMap,
                $"状态码 {codeKey} → {display}（{VerdictLabel(verdict)}）", false, true)
        };
    }

    private static DiscreteEvaluationResult CompareSingle(
        TagDefinition tag,
        string codeKey,
        bool canJudge,
        string rule,
        Func<bool, bool> verdictOf,
        Func<string, string> failMessage)
    {
        var matchValue = tag.MatchValue?.Trim() ?? "";
        if (matchValue.Length == 0)
        {
            return NotConfigured(rule);
        }

        if (!canJudge)
        {
            return NotJudged(rule);
        }

        var matched = string.Equals(codeKey, matchValue, StringComparison.OrdinalIgnoreCase);
        return Finish(rule, codeKey, verdictOf(matched), failMessage);
    }

    private static DiscreteEvaluationResult CompareSet(
        TagDefinition tag,
        string codeKey,
        bool canJudge,
        string rule,
        Func<bool, bool> verdictOf,
        Func<string, string> failMessage)
    {
        var set = StatusCodeMap.ParseSet(tag.MatchSetJson);
        if (set.Count == 0)
        {
            return NotConfigured(rule);
        }

        if (!canJudge)
        {
            return NotJudged(rule);
        }

        var inSet = set.Any(value => string.Equals(value.Trim(), codeKey, StringComparison.OrdinalIgnoreCase));
        return Finish(rule, codeKey, verdictOf(inSet), failMessage);
    }

    private static DiscreteEvaluationResult Finish(string rule, string codeKey, bool ok, Func<string, string> failMessage)
        => ok
            ? new DiscreteEvaluationResult(
                LimitStatus.InSpec, StatusVerdict.Ok, null, null, rule,
                $"状态码 {codeKey} 符合规则", false, false)
            : new DiscreteEvaluationResult(
                LimitStatus.OutOfSpec, StatusVerdict.Ng, null, null, rule,
                failMessage(codeKey), true, false);

    private static DiscreteEvaluationResult NotConfigured(string rule)
        => new(LimitStatus.None, null, null, null, rule, "未配置判定值，不参与判定", false, false);

    private static DiscreteEvaluationResult NotJudged(string rule)
        => new(LimitStatus.None, null, null, null, rule, "该点位不参与产品质量判定", false, false);

    private static string VerdictLabel(StatusVerdict verdict) => verdict switch
    {
        StatusVerdict.Ok => "OK",
        StatusVerdict.Ng => "NG",
        StatusVerdict.Pending => "待处理",
        StatusVerdict.Abnormal => "异常",
        _ => "未知状态"
    };
}
