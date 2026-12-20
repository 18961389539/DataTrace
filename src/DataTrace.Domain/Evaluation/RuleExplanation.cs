using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 判定解释：把"为什么判为 NG / 预警"固化在结果旁，现场无需重新分析原始数据即可看到
/// 触发规则、实际值、上下限、结论与规则版本。
/// 默认按 camelCase 序列化，字段形状与审计/查询接口约定一致。
/// </summary>
public sealed record RuleExplanation
{
    /// <summary>质量判定规则口径版本；规则语义变更时必须递增。</summary>
    public const string DefaultRuleVersion = "2026.12.1";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>规则名称：UpperLimit / LowerLimit / WarningUpperLimit / WarningLowerLimit / Required / NonFinite / InSpec / Spc…。</summary>
    public required string Rule { get; init; }

    /// <summary>触发该规则的点位名称（可空）。</summary>
    public string? TagName { get; init; }

    public double? Actual { get; init; }

    public double? LowerLimit { get; init; }

    public double? UpperLimit { get; init; }

    public double? WarningLowerLimit { get; init; }

    public double? WarningUpperLimit { get; init; }

    /// <summary>判定结论：Ok / Warning / Ng / None。</summary>
    public string Result { get; init; } = "None";

    /// <summary>规则版本（例如 2026.12.1 或 spc-nelson-we-5rules-v1）。</summary>
    public string RuleVersion { get; init; } = DefaultRuleVersion;

    /// <summary>可读说明（中文）。</summary>
    public string? Message { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static string SerializeList(IEnumerable<RuleExplanation>? explanations)
    {
        if (explanations is null)
        {
            return "";
        }

        var list = explanations.ToList();
        return list.Count == 0 ? "" : JsonSerializer.Serialize(list, JsonOptions);
    }

    public static IReadOnlyList<RuleExplanation> DeserializeList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<RuleExplanation>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static RuleExplanation FromJson(string json)
        => JsonSerializer.Deserialize<RuleExplanation>(json, JsonOptions)
           ?? throw new InvalidDataException("无法解析规则解释 JSON");
}

/// <summary>单点位限值判定结果与其解释（一次计算同时给出结论与原因）。</summary>
public readonly record struct LimitEvaluation(LimitStatus Status, RuleExplanation Explanation);
