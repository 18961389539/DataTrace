using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;

namespace DataTrace.Collector;

/// <summary>单点试读解码后的限值判定结果。</summary>
public sealed record TagLimitEvaluation(LimitStatus Status, string Message, TagLimits Limits);

/// <summary>单点试读的解码结果：原始值、工程值、文本、原始字与判定，口径与正式采集一致。</summary>
public sealed record TrialTagDecodeResult(
    bool FromFile,
    bool ReadFailed,
    double? RawNumeric,
    double? EngineeringValue,
    string? Text,
    string RawText,
    LimitStatus Status,
    string StatusMessage,
    TagLimits Limits,
    string Display,
    string LimitText);

/// <summary>
/// 试读解码器：把「原始字/文件字段 → 工程值 → 生效限值与判定」集中在一处。
/// </summary>
/// <remarks>
/// 与正式采集（<c>CollectEvaluator</c> + <c>QualityEvaluator</c>）使用同一条解释链：
/// <see cref="ValueCodec.DecodeRawNumeric"/> 只解码原始值，再按点位倍率/偏移
/// <see cref="ValueCodec.ApplyConversion"/>；字符串按连接的高字节序
/// <see cref="ValueCodec.DecodeAscii"/>；限值走 <see cref="RecipeLimitResolver"/> 解析后
/// 交给 <see cref="LimitEvaluator.Explain"/>，且只对参与判定的字段用途出判定。
/// 工站整站试读、单点试读都走这里，避免两处各自拼一遍解码而慢慢漂移。
/// </remarks>
public static class TrialTagDecoder
{
    public const int MaxRawWords = 8;

    /// <summary>
    /// 解析生效限值并判定单个读数；字符串、身份/诊断字段一律不做数值限值判定。
    /// 非数值范围模式（离散码比较/状态码映射/仅记录）走 <see cref="DiscreteEvaluator"/>，与正式采集同口径。
    /// </summary>
    public static TagLimitEvaluation EvaluateLimits(TagDefinition tag, double? numeric, Recipe? recipe, string? text = null)
    {
        if (tag.EvaluationMode != TagEvaluationMode.NumericRange)
        {
            var discrete = DiscreteEvaluator.Evaluate(tag, numeric, text);
            return new TagLimitEvaluation(discrete.Status, discrete.Message, default);
        }

        var limits = RecipeLimitResolver.Resolve(tag, recipe);
        if (tag.DataType == PlcDataType.String || !tag.Purpose.CanJudgeAgainstLimits())
        {
            return new TagLimitEvaluation(LimitStatus.None, "该点位不参与限值判定", limits);
        }

        var evaluation = LimitEvaluator.Explain(limits, numeric, tag.IsRequired);
        return new TagLimitEvaluation(
            evaluation.Status,
            evaluation.Explanation.Message ?? "已按当前限值判定",
            limits);
    }

    /// <summary>解码 PLC 源点位；<paramref name="words"/> 为空表示没读到。</summary>
    public static TrialTagDecodeResult DecodePlc(
        TagDefinition tag,
        PlcConnection connection,
        ReadOnlySpan<ushort> words,
        Recipe? recipe)
    {
        var fromFile = false;
        var readFailed = words.Length == 0;
        double? rawNumeric = null;
        double? engineering = null;
        string? text = null;
        if (!readFailed)
        {
            if (tag.DataType == PlcDataType.String)
            {
                text = ValueCodec.DecodeAscii(words, tag.Length, connection.StringHighByteFirst);
            }
            else
            {
                // 与 CollectEvaluator 一致：先解原始值，再按点位倍率/偏移换算。
                rawNumeric = ValueCodec.DecodeRawNumeric(words, tag.DataType, connection.FloatWordOrder);
                engineering = ValueCodec.ApplyConversion(rawNumeric.Value, tag.Scale, tag.Offset);
            }
        }

        return Build(
            tag,
            fromFile,
            readFailed,
            rawNumeric,
            engineering,
            text,
            FormatRawWords(words),
            recipe);
    }

    /// <summary>解码文件源点位；数值不经过倍率/偏移换算，文本只做必填校验。</summary>
    public static TrialTagDecodeResult DecodeFile(
        TagDefinition tag,
        double? numeric,
        string? text,
        Recipe? recipe)
    {
        var readFailed = tag.DataType == PlcDataType.String
            ? string.IsNullOrWhiteSpace(text)
            : numeric is null;
        return Build(tag, fromFile: true, readFailed, numeric, numeric, text, "", recipe);
    }

    /// <summary>原始字转十六进制：最多展示 8 个字，带 0x 前缀，超出部分标注总字数。</summary>
    public static string FormatRawWords(ReadOnlySpan<ushort> words)
    {
        if (words.Length == 0)
        {
            return "";
        }

        var shown = new List<string>(Math.Min(words.Length, MaxRawWords));
        for (var i = 0; i < words.Length && i < MaxRawWords; i++)
        {
            shown.Add($"0x{words[i]:X4}");
        }

        var text = string.Join(' ', shown);
        return words.Length > MaxRawWords ? $"{text} …（共 {words.Length} 字）" : text;
    }

    private static TrialTagDecodeResult Build(
        TagDefinition tag,
        bool fromFile,
        bool readFailed,
        double? rawNumeric,
        double? engineeringValue,
        string? text,
        string rawText,
        Recipe? recipe)
    {
        // 没读到值不等于超限：一个说"采集坏了"，一个说"这件不合格"，混在一起会误导现场。
        var evaluation = readFailed
            ? new TagLimitEvaluation(LimitStatus.None, "未读到值，不做限值判定", RecipeLimitResolver.Resolve(tag, recipe))
            : EvaluateLimits(tag, engineeringValue, recipe, text);
        var display = readFailed
            ? "—"
            : Display(tag.DataType == PlcDataType.String ? text : null, engineeringValue, tag.Unit);
        return new TrialTagDecodeResult(
            fromFile,
            readFailed,
            rawNumeric,
            engineeringValue,
            text,
            readFailed ? "" : rawText,
            evaluation.Status,
            evaluation.Message,
            evaluation.Limits,
            display,
            tag.EvaluationMode == TagEvaluationMode.NumericRange
                ? DescribeLimits(evaluation.Limits)
                : DescribeRule(tag));
    }

    private static string Display(string? text, double? numeric, string? unit)
    {
        if (text is not null)
        {
            return string.IsNullOrWhiteSpace(text) ? "（空）" : text;
        }

        if (numeric is not double value)
        {
            return "—";
        }

        return string.IsNullOrWhiteSpace(unit)
            ? value.ToString("0.###", CultureInfo.InvariantCulture)
            : $"{value.ToString("0.###", CultureInfo.InvariantCulture)} {unit}";
    }

    private static string DescribeLimits(TagLimits limits)
    {
        if (!limits.HasAny)
        {
            return "不判定";
        }

        static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        return (limits.Lower, limits.Upper) switch
        {
            (double lower, double upper) => $"{Number(lower)}–{Number(upper)}",
            (double lower, null) => $"≥ {Number(lower)}",
            (null, double upper) => $"≤ {Number(upper)}",
            _ => "不判定"
        };
    }

    /// <summary>非数值范围模式的判据描述：试读面板"判据"列不再显示数值限值区间。</summary>
    private static string DescribeRule(TagDefinition tag) => tag.EvaluationMode switch
    {
        TagEvaluationMode.Equals => $"等于 {tag.MatchValue?.Trim() ?? "（未配置）"}",
        TagEvaluationMode.NotEquals => $"不等于 {tag.MatchValue?.Trim() ?? "（未配置）"}",
        TagEvaluationMode.AllowedSet => $"允许集合（{StatusCodeMap.ParseSet(tag.MatchSetJson).Count} 项）",
        TagEvaluationMode.ForbiddenSet => $"禁止集合（{StatusCodeMap.ParseSet(tag.MatchSetJson).Count} 项）",
        TagEvaluationMode.StatusCodeMap => $"状态码映射（{StatusCodeMap.Parse(tag.StatusCodeMapJson).Count} 条）",
        _ => "仅记录"
    };
}
