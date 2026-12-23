using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataTrace.Domain.Evaluation;

public enum TagCalibrationMode
{
    /// <summary>分段线性插值：按原始值区间逐段线性换算。</summary>
    PiecewiseLinear = 0,

    /// <summary>多点最小二乘线性拟合。</summary>
    LinearFit = 1,

    /// <summary>多点最小二乘二次多项式拟合。</summary>
    QuadraticFit = 2
}

public sealed record CalibrationPoint(
    [property: JsonPropertyName("raw")] double Raw,
    [property: JsonPropertyName("eng")] double Engineering);

public sealed record TagCalibrationConfig(
    [property: JsonPropertyName("mode")] TagCalibrationMode Mode,
    [property: JsonPropertyName("points")] IReadOnlyList<CalibrationPoint> Points);

public sealed record TagCalibrationCoefficients(TagCalibrationMode Mode, double[] Values);

/// <summary>
/// 多点标定配置与换算：支持分段线性插值与多点最小二乘拟合（线性 / 二次多项式）。
/// 配置以 JSON 存在点位 CalibrationJson 中，旧点位为空时继续沿用倍率/偏移。
/// </summary>
public static class TagCalibration
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string ToJson(TagCalibrationMode mode, IEnumerable<CalibrationPoint> points)
    {
        var config = new TagCalibrationConfig(mode, points.ToList());
        return JsonSerializer.Serialize(config, JsonOptions);
    }

    public static string? Validate(TagCalibrationMode mode, IReadOnlyList<CalibrationPoint> points)
    {
        if (points.Count < 2)
        {
            return "多点标定至少需要 2 个标定点";
        }

        if (points.Any(p => !double.IsFinite(p.Raw) || !double.IsFinite(p.Engineering)))
        {
            return "标定点不能包含空值或非有限数值";
        }

        var duplicate = points.GroupBy(p => p.Raw).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            return $"标定点原始值 {duplicate.Key.ToString("0.######", CultureInfo.InvariantCulture)} 重复";
        }

        if (mode == TagCalibrationMode.QuadraticFit && points.Count < 3)
        {
            return "二次多项式拟合至少需要 3 个标定点";
        }

        if (mode == TagCalibrationMode.PiecewiseLinear)
        {
            var sorted = points.OrderBy(p => p.Raw).ToList();
            var sameEng = sorted.All(p => Math.Abs(p.Engineering - sorted[0].Engineering) <= 1e-12);
            if (sameEng)
            {
                return "分段线性标定的工程值不能全部相同";
            }
        }

        return null;
    }

    public static string? ValidateJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        return TryParse(json, out _, out var error) ? null : error;
    }

    public static bool TryParse(string? json, out TagCalibrationConfig? config, out string? error)
    {
        config = null;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<TagCalibrationConfig>(json, JsonOptions);
            if (parsed is null)
            {
                error = "多点标定配置为空";
                return false;
            }

            if (parsed.Points is null || parsed.Points.Count == 0)
            {
                error = "多点标定缺少标定点";
                return false;
            }

            if (!Enum.IsDefined(parsed.Mode))
            {
                error = "多点标定模式无效";
                return false;
            }

            var validation = Validate(parsed.Mode, parsed.Points);
            if (validation is not null)
            {
                error = validation;
                return false;
            }

            config = parsed with { Points = parsed.Points.OrderBy(p => p.Raw).ToList() };
            return true;
        }
        catch (JsonException ex)
        {
            error = $"多点标定配置不是合法 JSON：{ex.Message}";
            return false;
        }
    }

    /// <summary>按配置对原始值应用多点标定。</summary>
    public static bool TryApply(TagCalibrationConfig config, double raw, out double engineering, out string? error)
    {
        engineering = raw;
        error = null;
        if (!double.IsFinite(raw))
        {
            error = "原始值不是有限数值，无法标定";
            return false;
        }

        return config.Mode switch
        {
            TagCalibrationMode.PiecewiseLinear => ApplyPiecewise(config.Points, raw, out engineering, out error),
            TagCalibrationMode.LinearFit => ApplyPolynomial(config, raw, 1, out engineering, out error),
            TagCalibrationMode.QuadraticFit => ApplyPolynomial(config, raw, 2, out engineering, out error),
            _ => Fail("不支持的多点标定模式", out error)
        };
    }

    /// <summary>直接按点位配置（CalibrationJson）换算；未配置时返回 false，由调用方回落倍率/偏移。</summary>
    public static bool TryApplyJson(string? json, double raw, out double engineering, out string? error)
    {
        engineering = raw;
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        if (!TryParse(json, out var config, out error) || config is null)
        {
            return false;
        }

        return TryApply(config, raw, out engineering, out error);
    }

    public static bool TryGetCoefficients(TagCalibrationConfig config, out TagCalibrationCoefficients? coefficients, out string? error)
    {
        coefficients = null;
        error = null;
        switch (config.Mode)
        {
            case TagCalibrationMode.LinearFit:
                {
                    if (!TrySolvePolynomial(config.Points, 1, out var values, out error))
                    {
                        return false;
                    }

                    coefficients = new TagCalibrationCoefficients(config.Mode, values);
                    return true;
                }
            case TagCalibrationMode.QuadraticFit:
                {
                    if (!TrySolvePolynomial(config.Points, 2, out var values, out error))
                    {
                        return false;
                    }

                    coefficients = new TagCalibrationCoefficients(config.Mode, values);
                    return true;
                }
            default:
                return true;
        }
    }

    private static bool ApplyPiecewise(IReadOnlyList<CalibrationPoint> points, double raw, out double engineering, out string? error)
    {
        engineering = raw;
        error = null;
        if (points.Count < 2)
        {
            error = "分段线性标定至少需要 2 个标定点";
            return false;
        }

        var ordered = points.OrderBy(p => p.Raw).ToList();
        if (raw <= ordered[0].Raw)
        {
            engineering = Interpolate(ordered[0], ordered[1], raw);
            return CheckFinite(engineering, out error);
        }

        if (raw >= ordered[^1].Raw)
        {
            engineering = Interpolate(ordered[^2], ordered[^1], raw);
            return CheckFinite(engineering, out error);
        }

        for (var i = 0; i < ordered.Count - 1; i++)
        {
            var left = ordered[i];
            var right = ordered[i + 1];
            if (raw >= left.Raw && raw <= right.Raw)
            {
                engineering = Interpolate(left, right, raw);
                return CheckFinite(engineering, out error);
            }
        }

        error = "原始值不在标定区间内";
        return false;
    }

    private static double Interpolate(CalibrationPoint left, CalibrationPoint right, double raw)
    {
        var span = right.Raw - left.Raw;
        if (Math.Abs(span) <= 1e-15)
        {
            return left.Engineering;
        }

        return left.Engineering + (raw - left.Raw) * (right.Engineering - left.Engineering) / span;
    }

    private static bool ApplyPolynomial(TagCalibrationConfig config, double raw, int degree, out double engineering, out string? error)
    {
        engineering = raw;
        if (config.Mode == TagCalibrationMode.QuadraticFit && config.Points.Count < 3)
        {
            error = "二次多项式拟合至少需要 3 个标定点";
            return false;
        }

        if (!TrySolvePolynomial(config.Points, degree, out var coefficients, out error))
        {
            return false;
        }

        var value = 0d;
        for (var i = coefficients.Length - 1; i >= 0; i--)
        {
            value = value * raw + coefficients[i];
        }

        engineering = value;
        return CheckFinite(engineering, out error);
    }

    /// <summary>最小二乘拟合幂次 1 或 2（正规方程 + 高斯消元）。</summary>
    private static bool TrySolvePolynomial(IReadOnlyList<CalibrationPoint> points, int degree, out double[] coefficients, out string? error)
    {
        coefficients = [];
        error = null;
        var count = degree + 1;
        if (points.Count < count)
        {
            error = degree == 1 ? "线性拟合至少需要 2 个标定点" : "二次多项式拟合至少需要 3 个标定点";
            return false;
        }

        var matrix = new double[count, count + 1];
        for (var row = 0; row < count; row++)
        {
            for (var col = 0; col < count; col++)
            {
                matrix[row, col] = points.Sum(p => Math.Pow(p.Raw, row + col));
            }

            matrix[row, count] = points.Sum(p => p.Engineering * Math.Pow(p.Raw, row));
        }

        for (var pivot = 0; pivot < count; pivot++)
        {
            var maxRow = pivot;
            for (var row = pivot + 1; row < count; row++)
            {
                if (Math.Abs(matrix[row, pivot]) > Math.Abs(matrix[maxRow, pivot]))
                {
                    maxRow = row;
                }
            }

            if (Math.Abs(matrix[maxRow, pivot]) <= 1e-12)
            {
                error = "标定点数值退化，无法完成拟合（请检查原始值是否全部相同）";
                return false;
            }

            if (maxRow != pivot)
            {
                for (var col = pivot; col <= count; col++)
                {
                    (matrix[pivot, col], matrix[maxRow, col]) = (matrix[maxRow, col], matrix[pivot, col]);
                }
            }

            for (var row = pivot + 1; row < count; row++)
            {
                var factor = matrix[row, pivot] / matrix[pivot, pivot];
                for (var col = pivot; col <= count; col++)
                {
                    matrix[row, col] -= factor * matrix[pivot, col];
                }
            }
        }

        coefficients = new double[count];
        for (var row = count - 1; row >= 0; row--)
        {
            var sum = matrix[row, count];
            for (var col = row + 1; col < count; col++)
            {
                sum -= matrix[row, col] * coefficients[col];
            }

            coefficients[row] = sum / matrix[row, row];
        }

        if (coefficients.Any(c => !double.IsFinite(c)))
        {
            error = "拟合系数不是有限数值";
            coefficients = [];
            return false;
        }

        return true;
    }

    private static bool CheckFinite(double value, out string? error)
    {
        error = double.IsFinite(value) ? null : "标定结果超出数值范围";
        return error is null;
    }

    private static bool Fail(string message, out string? error)
    {
        error = message;
        return false;
    }
}
