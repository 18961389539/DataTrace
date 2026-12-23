using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Quality;

/// <summary>趋势预测与预警使用的五种算法（第一阶段的五项）。</summary>
public enum TrendAlgorithm
{
    Ewma = 0,
    Cusum = 1,
    LinearRegression = 2,
    RollingStandardDeviation = 3,
    ChangePoint = 4
}

/// <summary>趋势预警级别。Watch 只表示波动增大等关注信号，不计入回测的“已预警”。</summary>
public enum TrendAlertLevel
{
    None = 0,
    Watch = 1,
    Warning = 2,
    Critical = 3
}

public enum TrendDirection
{
    Stable = 0,
    Rising = 1,
    Falling = 2
}

/// <summary>
/// 按固定时间桶聚合后的均值点。算法都在桶均值序列上运行，避免逐件高频采样放大微小噪声。
/// </summary>
public sealed record TrendBucket(
    DateTime Time,
    double Value,
    int SampleCount,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit = null,
    double? WarningUpperLimit = null)
{
    public bool HasLimits => LowerLimit.HasValue || UpperLimit.HasValue;

    public bool IsOutOfSpec
        => (UpperLimit is { } upper && Value > upper)
           || (LowerLimit is { } lower && Value < lower);
}

/// <summary>单个点位的输入序列。时间桶按时间升序。</summary>
public sealed record TrendPredictionInput
{
    public int TagId { get; init; }
    public string TagName { get; init; } = "";
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public string Unit { get; init; } = "";
    public string RecipeCode { get; init; } = "";
    public int BucketMinutes { get; init; } = 60;
    public IReadOnlyList<TrendBucket> Buckets { get; init; } = [];
}

/// <summary>趋势算法阈值与回测设置。默认值面向小时桶，可按现场节拍调整。</summary>
public sealed record TrendPredictionOptions
{
    /// <summary>当前判断至少需要多少个时间桶。</summary>
    public int MinBuckets { get; init; } = 4;

    /// <summary>当前预警只看最近多少个桶（更早的桶仍参与历史回测）。</summary>
    public int AnalysisWindowBuckets { get; init; } = 24;

    /// <summary>EWMA 的平滑系数 λ（越大越灵敏）。</summary>
    public double EwmaLambda { get; init; } = 0.2;

    /// <summary>EWMA 控制限的 σ 倍数（常用 3）。</summary>
    public double EwmaControlLimit { get; init; } = 3.0;

    /// <summary>CUSUM 的允许松弛量 k（以基线 σ 为单位）。</summary>
    public double CusumSlack { get; init; } = 0.5;

    /// <summary>CUSUM 判定限 h。</summary>
    public double CusumDecision { get; init; } = 5.0;

    /// <summary>建立基线的初始桶数；不足时取窗口前半段（至少 3 个桶）。</summary>
    public int BaselineBuckets { get; init; } = 8;

    /// <summary>线性回归使用的最近桶数。</summary>
    public int ForecastWindowBuckets { get; init; } = 12;

    /// <summary>线性回归至少需要的桶数。</summary>
    public int MinForecastPoints { get; init; } = 4;

    /// <summary>线性回归趋势预警要求的最低拟合优度 R²，过滤纯噪声的偶然斜率。</summary>
    public double MinForecastRSquared { get; init; } = 0.30;

    /// <summary>预测提前窗口（多少个时间桶内到限触发预警）。</summary>
    public int ForecastHorizonBuckets { get; init; } = 4;

    /// <summary>滑动标准差窗口长度。</summary>
    public int VolatilityWindow { get; init; } = 5;

    /// <summary>最近滑动标准差超过历史参照的倍数阈值。</summary>
    public double VolatilityRatioThreshold { get; init; } = 1.8;

    /// <summary>变点检测每段最少桶数。</summary>
    public int ChangePointMinSegment { get; init; } = 3;

    /// <summary>变点检测的标准化均值差阈值。</summary>
    public double ChangePointThreshold { get; init; } = 3.0;

    /// <summary>回测从至少这么多个历史桶之后开始评估，保证当时有足够历史。</summary>
    public int BacktestMinTrainBuckets { get; init; } = 8;

    /// <summary>回测未来观察窗口（多少个时间桶内是否真实越限）。</summary>
    public int BacktestHorizonBuckets { get; init; } = 4;

    /// <summary>基线标准差的下限比例（相对 |均值| 或 1），避免常数基线导致任何微小波动都触发。</summary>
    public double SigmaFloorRatio { get; init; } = 0.001;
}

/// <summary>趋势分析请求。From/To 是历史数据范围，历史回测也在该范围内完成。</summary>
public sealed record TrendPredictionRequest
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }

    /// <summary>可选点位；为空时扫描所选工站下全部启用的测量点位。</summary>
    public int? TagId { get; init; }

    /// <summary>可选工站编码过滤；为空表示全部工站。</summary>
    public string? StationCode { get; init; }

    /// <summary>可选产品型号过滤；为空表示全部型号。</summary>
    public string? RecipeCode { get; init; }

    /// <summary>时间桶长度（分钟），支持 15、30、60。</summary>
    public int BucketMinutes { get; init; } = 60;

    /// <summary>当前窗口最多读取多少个时间桶（含回测历史），0 表示使用服务端默认值。</summary>
    public int MaxBuckets { get; init; } = 720;
}

public sealed record TrendEwmaResult
{
    public bool Evaluated { get; init; }
    public bool Triggered { get; init; }
    public double BaselineMean { get; init; }
    public double BaselineSigma { get; init; }
    public double EwmaValue { get; init; }
    public double UpperControlLimit { get; init; }
    public double LowerControlLimit { get; init; }
    public string Direction { get; init; } = "稳定";
    public string Summary { get; init; } = "";
}

public sealed record TrendCusumResult
{
    public bool Evaluated { get; init; }
    public bool Triggered { get; init; }
    public double Positive { get; init; }
    public double Negative { get; init; }
    public double DecisionLimit { get; init; }
    public string Direction { get; init; } = "稳定";
    public string Summary { get; init; } = "";
}

public sealed record TrendForecastResult
{
    public bool Evaluated { get; init; }
    public bool Triggered { get; init; }
    public double SlopePerHour { get; init; }
    public double RSquared { get; init; }
    public double? ForecastAtHorizon { get; init; }
    public double? HoursToLimit { get; init; }
    public DateTime? PredictedLimitTime { get; init; }
    public string? LimitSide { get; init; }
    public double? LimitValue { get; init; }
    public string Summary { get; init; } = "";
}

public sealed record TrendVolatilityResult
{
    public bool Evaluated { get; init; }
    public bool Triggered { get; init; }
    public double LatestRollingStdDev { get; init; }
    public double BaselineRollingStdDev { get; init; }
    public double Ratio { get; init; }
    public string Summary { get; init; } = "";
}

public sealed record TrendChangePointResult
{
    public bool Evaluated { get; init; }
    public bool Triggered { get; init; }
    public DateTime? ChangeTime { get; init; }
    public int? ChangeIndex { get; init; }
    public double BeforeMean { get; init; }
    public double AfterMean { get; init; }
    public double Score { get; init; }
    public string Summary { get; init; } = "";
}

public sealed record TrendAlgorithmSignal(
    TrendAlgorithm Algorithm,
    bool Triggered,
    string Summary);

public sealed record TrendBacktestEvent(
    DateTime Time,
    double Value,
    TrendAlertLevel AlertLevel,
    bool WarningRaised,
    bool ActualExceeded,
    DateTime? FirstExceededTime,
    double? LeadTimeHours,
    IReadOnlyList<TrendAlgorithm> TriggeredAlgorithms);

/// <summary>
/// 历史数据滚动回测结果：每个历史时刻只使用当时及之前的数据判断是否预警，
/// 再看之后 BacktestHorizonBuckets 个桶内是否真实越限。
/// 误报率 = 未发生真实越限的预警次数 / 全部预警次数；提前时间 = 首次未来越限时刻 - 预警时刻。
/// </summary>
public sealed record TrendBacktestSummary
{
    public bool Evaluated { get; init; }
    public string Note { get; init; } = "";
    public int EvaluatedOrigins { get; init; }
    public int WarningCount { get; init; }
    public int TrueAlarms { get; init; }
    public int FalseAlarms { get; init; }
    public int ActualEvents { get; init; }
    public int MissedEvents { get; init; }
    public int SkippedAlreadyOutOfSpec { get; init; }
    public double? FalseAlarmRate { get; init; }
    public double? DetectionRate { get; init; }
    public double? AverageLeadTimeHours { get; init; }
    public double? MedianLeadTimeHours { get; init; }
    public IReadOnlyList<TrendBacktestEvent> Events { get; init; } = [];
}

public sealed record TrendPredictionResult
{
    public int TagId { get; init; }
    public string TagName { get; init; } = "";
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public string Unit { get; init; } = "";
    public string RecipeCode { get; init; } = "";
    public DateTime From { get; init; }
    public DateTime To { get; init; }

    /// <summary>分析范围内按时间升序的时间桶（用于图表与窗口展示）。</summary>
    public IReadOnlyList<TrendBucket> Buckets { get; init; } = [];

    /// <summary>当前预警实际使用的时间桶数（最近的一段）。</summary>
    public int AnalysisBucketCount { get; init; }

    public bool HasEnoughData { get; init; }
    public TrendAlertLevel AlertLevel { get; init; }
    public string AlertMessage { get; init; } = "";
    public string Recommendation { get; init; } = "";
    public TrendDirection Direction { get; init; }

    public double? LatestValue { get; init; }
    public DateTime? LatestBucketTime { get; init; }
    public double? LowerLimit { get; init; }
    public double? UpperLimit { get; init; }
    public double? WarningLowerLimit { get; init; }
    public double? WarningUpperLimit { get; init; }

    public TrendEwmaResult Ewma { get; init; } = new();
    public TrendCusumResult Cusum { get; init; } = new();
    public TrendForecastResult Forecast { get; init; } = new();
    public TrendVolatilityResult Volatility { get; init; } = new();
    public TrendChangePointResult ChangePoint { get; init; } = new();
    public TrendBacktestSummary Backtest { get; init; } = new();

    public IReadOnlyList<TrendAlgorithmSignal> Signals =>
    [
        new(TrendAlgorithm.Ewma, Ewma.Triggered, Ewma.Summary),
        new(TrendAlgorithm.Cusum, Cusum.Triggered, Cusum.Summary),
        new(TrendAlgorithm.LinearRegression, Forecast.Triggered, Forecast.Summary),
        new(TrendAlgorithm.RollingStandardDeviation, Volatility.Triggered, Volatility.Summary),
        new(TrendAlgorithm.ChangePoint, ChangePoint.Triggered, ChangePoint.Summary)
    ];

    public IReadOnlyList<TrendAlgorithm> TriggeredAlgorithms
        => Signals.Where(item => item.Triggered).Select(item => item.Algorithm).ToList();
}

public sealed record TrendPredictionReport
{
    public DateTime GeneratedAt { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int BucketMinutes { get; init; }
    public int ScannedTagCount { get; init; }
    public int TagsWithDataCount { get; init; }
    public IReadOnlyList<TrendPredictionResult> Tags { get; init; } = [];
    public TrendBacktestSummary Backtest { get; init; } = new();
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> Notes { get; init; } = [];

    public IReadOnlyList<TrendPredictionResult> Warnings
        => Tags.Where(item => item.AlertLevel >= TrendAlertLevel.Warning).ToList();

    public int WarningCount => Tags.Count(item => item.AlertLevel >= TrendAlertLevel.Warning);
    public int CriticalCount => Tags.Count(item => item.AlertLevel == TrendAlertLevel.Critical);
    public int WatchCount => Tags.Count(item => item.AlertLevel == TrendAlertLevel.Watch);
}

/// <summary>只读趋势预测服务：取历史样本、按时间桶聚合、运行五项算法并回测。</summary>
public interface ITrendPredictionService
{
    Task<TrendPredictionReport> AnalyzeAsync(
        TrendPredictionRequest request,
        CancellationToken cancellationToken = default);
}

public static class TrendPredictionLabels
{
    public static string Name(this TrendAlgorithm algorithm) => algorithm switch
    {
        TrendAlgorithm.Ewma => "EWMA",
        TrendAlgorithm.Cusum => "CUSUM",
        TrendAlgorithm.LinearRegression => "线性回归",
        TrendAlgorithm.RollingStandardDeviation => "滑动标准差",
        TrendAlgorithm.ChangePoint => "变点检测",
        _ => algorithm.ToString()
    };

    public static string Name(this TrendAlertLevel level) => level switch
    {
        TrendAlertLevel.Critical => "紧急",
        TrendAlertLevel.Warning => "预警",
        TrendAlertLevel.Watch => "关注",
        _ => "正常"
    };

    public static string Name(this TrendDirection direction) => direction switch
    {
        TrendDirection.Rising => "上升",
        TrendDirection.Falling => "下降",
        _ => "平稳"
    };
}
