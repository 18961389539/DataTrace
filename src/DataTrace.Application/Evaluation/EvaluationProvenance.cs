using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DataTrace.Domain.Snapshots;

namespace DataTrace.Application.Evaluation;

/// <summary>
/// 判定溯源信息：每次曲线或 SPC 判定记录算法名称/版本、参数版本、输入数据哈希、
/// 输出结果、判定规则、限值来源、采样率、缺失点与异常点数量，保证历史结果可复现。
/// </summary>
public sealed record EvaluationProvenance(
    string AlgorithmName,
    string AlgorithmVersion,
    string ParameterVersion,
    string InputDataHash,
    string OutputResult,
    string? JudgementRule,
    string LimitSource,
    double? SampleRateHz,
    int MissingPointCount,
    int OutlierCount,
    DateTime EvaluatedAtUtc)
{
    public string Describe()
        => $"{AlgorithmName}@{AlgorithmVersion} 输入 {InputDataHash[..Math.Min(12, InputDataHash.Length)]} 输出 {OutputResult}";
}

/// <summary>判定溯源构建器：统一哈希口径与版本来源。</summary>
public static class EvaluationProvenanceBuilder
{
    public const string QualityAlgorithm = "quality-limit-evaluator";
    public const string CurveAlgorithm = "curve-criterion-evaluator";
    public const string SpcAlgorithm = "spc-i-mr";
    public const string DefaultParameterVersion = "params-v1";

    public static string HashInput(IEnumerable<double?> values)
    {
        var builder = new StringBuilder();
        foreach (var value in values ?? [])
        {
            if (value is null)
            {
                builder.Append("null;");
            }
            else if (double.IsNaN(value.Value))
            {
                builder.Append("NaN;");
            }
            else if (double.IsPositiveInfinity(value.Value))
            {
                builder.Append("+Inf;");
            }
            else if (double.IsNegativeInfinity(value.Value))
            {
                builder.Append("-Inf;");
            }
            else
            {
                builder.Append(value.Value.ToString("R", CultureInfo.InvariantCulture)).Append(';');
            }
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string HashInput(IEnumerable<float> values)
        => HashInput(values.Select(v => (double?)v));

    public static EvaluationProvenance ForQuality(
        string outputResult,
        string? judgementRule,
        string limitSource,
        IEnumerable<double?> values,
        int missingPointCount = 0,
        int outlierCount = 0,
        string? parameterVersion = null,
        DateTime? evaluatedAtUtc = null)
    {
        var list = values.ToList();
        return new EvaluationProvenance(
            QualityAlgorithm,
            EvaluationVersions.Evaluator,
            parameterVersion ?? DefaultParameterVersion,
            HashInput(list),
            outputResult,
            judgementRule,
            limitSource,
            null,
            missingPointCount > 0 ? missingPointCount : list.Count(v => v is null),
            outlierCount,
            evaluatedAtUtc ?? DateTime.UtcNow);
    }

    public static EvaluationProvenance ForSpc(
        string outputResult,
        string? judgementRule,
        string limitSource,
        IReadOnlyList<double> values,
        int missingPointCount = 0,
        int outlierCount = 0,
        double? sampleRateHz = null,
        string? parameterVersion = null,
        DateTime? evaluatedAtUtc = null)
        => new(
            SpcAlgorithm,
            EvaluationVersions.SpcRules,
            parameterVersion ?? DefaultParameterVersion,
            HashInput(values.Select(v => (double?)v)),
            outputResult,
            judgementRule,
            limitSource,
            sampleRateHz,
            missingPointCount,
            outlierCount,
            evaluatedAtUtc ?? DateTime.UtcNow);

    /// <summary>按采集耗时与点数估算采样率（Hz）；耗时非正时返回 null。</summary>
    public static double? EstimateSampleRate(int pointCount, int durationMs)
        => pointCount > 1 && durationMs > 0
            ? pointCount / (durationMs / 1000.0)
            : null;
}
