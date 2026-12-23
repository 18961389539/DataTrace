using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 无效值/传感器故障码识别规则。
/// 配置写法：多个值或区间用逗号/分号分隔，区间用 <c>~</c> 或 <c>..</c>，例如
/// <c>-9999, 9999, 65000~65535</c>。负号属于数字本身，不作为区间分隔符。
/// </summary>
public static class InvalidValueRules
{
    public const int MaxSpecLength = 512;

    public readonly record struct Range(double Low, double High, bool IsRange)
    {
        public bool Contains(double value)
            => IsRange
                ? value >= Low && value <= High
                : Math.Abs(value - Low) <= 1e-9;
    }

    public static string? ValidateSpec(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
        {
            return null;
        }

        if (spec.Length > MaxSpecLength)
        {
            return $"无效值规则过长（最多 {MaxSpecLength} 个字符）";
        }

        var tokens = spec.Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return "无效值规则为空";
        }

        foreach (var token in tokens)
        {
            if (!TryParseToken(token, out _, out var error))
            {
                return error;
            }
        }

        return null;
    }

    public static bool TryParse(string? spec, out IReadOnlyList<Range> ranges, out string? error)
    {
        ranges = [];
        error = ValidateSpec(spec);
        if (error is not null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(spec))
        {
            return true;
        }

        var result = new List<Range>();
        foreach (var token in spec.Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryParseToken(token, out var range, out error))
            {
                return false;
            }

            result.Add(range);
        }

        ranges = result;
        return true;
    }

    /// <summary>判断原始值或换算值是否命中无效值规则；非有限数值本身也视为无效。</summary>
    public static bool IsInvalid(double? rawValue, double? engineeringValue, string? spec)
    {
        if (rawValue is { } raw && !double.IsFinite(raw))
        {
            return true;
        }

        if (engineeringValue is { } eng && !double.IsFinite(eng))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(spec) || !TryParse(spec, out var ranges, out _))
        {
            return false;
        }

        foreach (var range in ranges)
        {
            if (rawValue is { } rawCandidate && range.Contains(rawCandidate))
            {
                return true;
            }

            if (engineeringValue is { } engCandidate && range.Contains(engCandidate))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryParseToken(string token, out Range range, out string? error)
    {
        range = default;
        error = null;
        var separatorIndex = token.IndexOf("..", StringComparison.Ordinal);
        var separatorLength = 2;
        if (separatorIndex < 0)
        {
            separatorIndex = token.IndexOf('~');
            separatorLength = 1;
        }

        if (separatorIndex < 0)
        {
            if (!TryParseNumber(token, out var value))
            {
                error = $"无效值规则中的「{token}」不是有效数字";
                return false;
            }

            range = new Range(value, value, false);
            return true;
        }

        var lowText = token[..separatorIndex].Trim();
        var highText = token[(separatorIndex + separatorLength)..].Trim();
        if (!TryParseNumber(lowText, out var low) || !TryParseNumber(highText, out var high))
        {
            error = $"无效值区间「{token}」格式不正确，应为 下限~上限";
            return false;
        }

        if (low > high)
        {
            error = $"无效值区间「{token}」的下限不能大于上限";
            return false;
        }

        range = new Range(low, high, true);
        return true;
    }

    private static bool TryParseNumber(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    /// <summary>界面摘要：把配置还原成统一可读文本。</summary>
    public static string Describe(string? spec)
    {
        if (!TryParse(spec, out var ranges, out _) || ranges.Count == 0)
        {
            return string.IsNullOrWhiteSpace(spec) ? "未配置" : spec.Trim();
        }

        return string.Join("、", ranges.Select(r => r.IsRange
            ? $"{r.Low.ToString("0.######", CultureInfo.InvariantCulture)}~{r.High.ToString("0.######", CultureInfo.InvariantCulture)}"
            : r.Low.ToString("0.######", CultureInfo.InvariantCulture)));
    }
}
