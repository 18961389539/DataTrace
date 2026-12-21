using System.IO.Compression;

namespace DataTrace.Application.Evaluation;

/// <summary>曲线数据异常类型。</summary>
public enum CurveDataAnomalyKind
{
    NaN = 0,
    Infinity = 1,
    EmptyCurve = 2,
    InsufficientPoints = 3,
    NonUniformSampling = 4,
    BackwardsTimestamp = 5,
    SuddenJump = 6,
    OutOfRange = 7,
    LengthMismatch = 8,
    DuplicateTimestamp = 9
}

/// <summary>异常归类：数据无效 / 设备故障 / 产品不合格 / 算法无法判定。</summary>
public enum CurveAnomalyCategory
{
    None = 0,
    InvalidData = 1,
    DeviceFault = 2,
    ProductNg = 3,
    Undecidable = 4
}

public sealed record CurveDataAnomaly(
    CurveDataAnomalyKind Kind,
    CurveAnomalyCategory Category,
    int? Index,
    string Message);

public sealed record CurveDataQualityOptions(
    int MinPoints = 2,
    double MinSampleIntervalMs = 0.5,
    double MaxSamplingJitterRatio = 0.25,
    double MaxAbsValue = 1e6,
    double? MinValue = null,
    double? MaxValue = null,
    double SuddenJumpRatio = 0.5);

public sealed record CurveDataQualityReport(
    bool IsUsable,
    CurveAnomalyCategory Category,
    IReadOnlyList<CurveDataAnomaly> Anomalies,
    int MissingPointCount,
    int OutlierCount,
    int PointCount)
{
    public bool HasAnomalies => Anomalies.Count > 0;

    /// <summary>数据无效时明确列出被跳过的判据，避免现场误以为已按判据判定。</summary>
    public IReadOnlyList<string> SkippedCriteria { get; init; } = [];

    /// <summary>给界面/错误信息直接使用的一句话摘要。</summary>
    public string Describe()
    {
        var summary = Anomalies.Count == 0
            ? $"曲线有效（{PointCount} 点）"
            : string.Join("；", Anomalies.Select(anomaly => anomaly.Message));
        return SkippedCriteria.Count == 0
            ? summary
            : $"{summary}；已保留原始波形，跳过判据：{string.Join("、", SkippedCriteria)}";
    }
}

/// <summary>
/// 曲线异常数据处理：显式识别 NaN/Infinity/空曲线/点数不足/采样间隔不均匀/时间戳倒退/
/// 突然跳变/超量程/曲线长度不一致，并区分数据无效、设备故障、产品不合格与算法无法判定。
/// </summary>
public static partial class CurveDataQualityAnalyzer
{
    public static CurveDataQualityReport Analyze(
        IReadOnlyList<float>? values,
        IReadOnlyList<double>? timestampsMs = null,
        int? expectedPointCount = null,
        CurveDataQualityOptions? options = null)
    {
        options ??= new CurveDataQualityOptions();
        var anomalies = new List<CurveDataAnomaly>();
        var list = values ?? [];

        if (list.Count == 0)
        {
            anomalies.Add(new CurveDataAnomaly(CurveDataAnomalyKind.EmptyCurve, CurveAnomalyCategory.InvalidData, null, "空曲线"));
            return Finish(anomalies, 0, 0, list.Count);
        }

        if (expectedPointCount is { } expected && expected != list.Count)
        {
            anomalies.Add(new CurveDataAnomaly(
                CurveDataAnomalyKind.LengthMismatch,
                CurveAnomalyCategory.InvalidData,
                null,
                $"曲线长度不一致：期望 {expected} 点，实际 {list.Count} 点"));
        }

        if (timestampsMs is { } timestamps && timestamps.Count != list.Count)
        {
            anomalies.Add(new CurveDataAnomaly(
                CurveDataAnomalyKind.LengthMismatch,
                CurveAnomalyCategory.InvalidData,
                null,
                $"时间轴长度不一致：值 {list.Count} 点，时间戳 {timestamps.Count} 点"));
        }

        if (list.Count < options.MinPoints)
        {
            anomalies.Add(new CurveDataAnomaly(
                CurveDataAnomalyKind.InsufficientPoints,
                CurveAnomalyCategory.Undecidable,
                null,
                $"点数不足：至少需要 {options.MinPoints} 点，实际 {list.Count} 点"));
        }

        var nanCount = 0;
        var infCount = 0;
        var outOfRange = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var value = list[i];
            if (float.IsNaN(value))
            {
                nanCount++;
                anomalies.Add(new CurveDataAnomaly(CurveDataAnomalyKind.NaN, CurveAnomalyCategory.InvalidData, i, $"第 {i} 点为 NaN"));
                continue;
            }

            if (float.IsInfinity(value))
            {
                infCount++;
                anomalies.Add(new CurveDataAnomaly(CurveDataAnomalyKind.Infinity, CurveAnomalyCategory.InvalidData, i, $"第 {i} 点为 Infinity"));
                continue;
            }

            if (Math.Abs(value) > options.MaxAbsValue
                || (options.MinValue is { } min && value < min)
                || (options.MaxValue is { } max && value > max))
            {
                outOfRange++;
                anomalies.Add(new CurveDataAnomaly(
                    CurveDataAnomalyKind.OutOfRange,
                    CurveAnomalyCategory.DeviceFault,
                    i,
                    $"第 {i} 点超出量程：{value}"));
            }
        }

        if (timestampsMs is { Count: > 1 } && timestampsMs.Count == list.Count)
        {
            CheckTimestamps(timestampsMs, options, anomalies);
        }

        CheckSuddenJumps(list, options, anomalies);

        var missing = nanCount + infCount;
        var outliers = outOfRange + anomalies.Count(a => a.Kind == CurveDataAnomalyKind.SuddenJump);
        return Finish(anomalies, missing, outliers, list.Count);
    }

    private static void CheckTimestamps(
        IReadOnlyList<double> timestampsMs,
        CurveDataQualityOptions options,
        List<CurveDataAnomaly> anomalies)
    {
        var intervals = new List<double>();
        for (var i = 1; i < timestampsMs.Count; i++)
        {
            var delta = timestampsMs[i] - timestampsMs[i - 1];
            if (delta < 0)
            {
                anomalies.Add(new CurveDataAnomaly(
                    CurveDataAnomalyKind.BackwardsTimestamp,
                    CurveAnomalyCategory.DeviceFault,
                    i,
                    $"时间戳倒退：第 {i - 1} 点 {timestampsMs[i - 1]}ms → 第 {i} 点 {timestampsMs[i]}ms"));
                continue;
            }

            if (delta == 0)
            {
                anomalies.Add(new CurveDataAnomaly(
                    CurveDataAnomalyKind.DuplicateTimestamp,
                    CurveAnomalyCategory.DeviceFault,
                    i,
                    $"时间戳重复：第 {i - 1} 点与第 {i} 点均为 {timestampsMs[i]}ms"));
                continue;
            }

            if (delta < options.MinSampleIntervalMs)
            {
                anomalies.Add(new CurveDataAnomaly(
                    CurveDataAnomalyKind.NonUniformSampling,
                    CurveAnomalyCategory.DeviceFault,
                    i,
                    $"采样间隔过小：第 {i} 点间隔 {delta}ms"));
            }

            if (delta > 0)
            {
                intervals.Add(delta);
            }
        }

        if (intervals.Count >= 2)
        {
            var median = Median(intervals);
            if (median > 0)
            {
                for (var i = 0; i < intervals.Count; i++)
                {
                    var jitter = Math.Abs(intervals[i] - median) / median;
                    if (jitter > options.MaxSamplingJitterRatio)
                    {
                        anomalies.Add(new CurveDataAnomaly(
                            CurveDataAnomalyKind.NonUniformSampling,
                            CurveAnomalyCategory.DeviceFault,
                            i + 1,
                            $"采样间隔不均匀：{intervals[i]:0.###}ms 偏离中位数 {median:0.###}ms（{jitter:P0}）"));
                    }
                }
            }
        }
    }

    private static void CheckSuddenJumps(
        IReadOnlyList<float> values,
        CurveDataQualityOptions options,
        List<CurveDataAnomaly> anomalies)
    {
        var finite = values.Where(float.IsFinite).ToList();
        if (finite.Count < 3 || options.SuddenJumpRatio <= 0)
        {
            return;
        }

        var span = Math.Max(finite.Max() - finite.Min(), 0);
        if (span <= 0)
        {
            return;
        }

        for (var i = 1; i < values.Count; i++)
        {
            if (!float.IsFinite(values[i]) || !float.IsFinite(values[i - 1]))
            {
                continue;
            }

            var step = Math.Abs(values[i] - values[i - 1]);
            if (step > span * options.SuddenJumpRatio)
            {
                anomalies.Add(new CurveDataAnomaly(
                    CurveDataAnomalyKind.SuddenJump,
                    CurveAnomalyCategory.ProductNg,
                    i,
                    $"第 {i} 点突然跳变：单步 {step:0.###} 超过量程 {span:0.###} 的 {options.SuddenJumpRatio:P0}"));
            }
        }
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2 : sorted[mid];
    }

    private static CurveDataQualityReport Finish(
        List<CurveDataAnomaly> anomalies,
        int missing,
        int outliers,
        int pointCount)
    {
        var category = anomalies.Count == 0
            ? CurveAnomalyCategory.None
            : anomalies.Select(a => a.Category)
                .OrderByDescending(SeverityOf)
                .First();
        var usable = category is CurveAnomalyCategory.None or CurveAnomalyCategory.ProductNg;
        return new CurveDataQualityReport(usable, category, anomalies, missing, outliers, pointCount);
    }

    private static int SeverityOf(CurveAnomalyCategory category) => category switch
    {
        CurveAnomalyCategory.InvalidData => 4,
        CurveAnomalyCategory.DeviceFault => 3,
        CurveAnomalyCategory.Undecidable => 2,
        CurveAnomalyCategory.ProductNg => 1,
        _ => 0
    };
}

/// <summary>曲线数据分层：原始曲线不可变，派生数据可重算。</summary>
public enum CurveLayer
{
    Raw = 0,
    Cleaned = 1,
    Resampled = 2,
    Feature = 3,
    Judgement = 4,
    ReportAggregate = 5
}

public sealed record CurveLayerData(
    CurveLayer Layer,
    IReadOnlyList<float> Values,
    CurveLayer? SourceLayer = null,
    string? Transform = null);

public static class CurveLayerPolicy
{
    public static bool IsImmutable(CurveLayer layer) => layer == CurveLayer.Raw;

    public static bool CanRecompute(CurveLayer layer) => layer != CurveLayer.Raw;

    public static void EnsureRawImmutable(CurveLayer targetLayer, CurveLayerData data)
    {
        if (targetLayer == CurveLayer.Raw && data.SourceLayer is not null)
        {
            throw new InvalidOperationException("原始曲线不可变，不能由其他层覆盖或派生回写。");
        }
    }

    public static IReadOnlyList<CurveLayer> DerivationOrder { get; } =
    [
        CurveLayer.Raw, CurveLayer.Cleaned, CurveLayer.Resampled,
        CurveLayer.Feature, CurveLayer.Judgement, CurveLayer.ReportAggregate
    ];
}

/// <summary>长期曲线二进制压缩存储：魔数 + 版本 + 点数 + GZip 浮点数组，兼容原始曲线下载。</summary>
public static class CurveBinaryCodec
{
    private static readonly byte[] Magic = "DTC1"u8.ToArray();

    public static byte[] Encode(IReadOnlyList<float> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        using var output = new MemoryStream();
        output.Write(Magic);
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var writer = new BinaryWriter(gzip))
        {
            writer.Write(values.Count);
            foreach (var value in values)
            {
                writer.Write(value);
            }
        }

        return output.ToArray();
    }

    public static float[] Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < Magic.Length || !data[..Magic.Length].SequenceEqual(Magic))
        {
            throw new InvalidDataException("曲线压缩数据格式无效");
        }

        using var input = new MemoryStream(data[Magic.Length..].ToArray());
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip);
        var count = reader.ReadInt32();
        if (count is < 0 or > 50_000_000)
        {
            throw new InvalidDataException("曲线点数超出合理范围");
        }

        var values = new float[count];
        for (var i = 0; i < count; i++)
        {
            values[i] = reader.ReadSingle();
        }

        return values;
    }
}
