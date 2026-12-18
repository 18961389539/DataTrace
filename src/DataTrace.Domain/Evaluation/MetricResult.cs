using System.Globalization;

namespace DataTrace.Domain.Evaluation;

/// <summary>
/// 一次统计计算所依据的版本信息。公式、算法或参数变化后，历史报表仍可凭这份记录还原当时的计算口径。
/// </summary>
/// <param name="FormulaVersion">指标公式版本，例如 yield-fpy-v1。</param>
/// <param name="AlgorithmVersion">算法/规则版本，例如 spc-imr-nelson1-5-v1。</param>
/// <param name="ParameterVersion">参数版本：配置版本、班次窗口、型号过滤与 SPC 规则掩码等。</param>
/// <param name="CalculatedAt">实际完成计算的时刻。</param>
/// <param name="SampleFrom">原始样本起始时间（含）。</param>
/// <param name="SampleTo">原始样本截止时间（含）。</param>
/// <param name="SampleScope">原始样本范围说明：工站、型号、点位或整件口径。</param>
public sealed record StatisticsVersion(
    string FormulaVersion,
    string AlgorithmVersion,
    string ParameterVersion,
    DateTimeOffset CalculatedAt,
    DateTime SampleFrom,
    DateTime SampleTo,
    string SampleScope)
{
    public static StatisticsVersion Empty { get; } = new("", "", "", default, default, default, "");

    public bool IsEmpty => string.IsNullOrEmpty(FormulaVersion)
                           && string.IsNullOrEmpty(AlgorithmVersion)
                           && string.IsNullOrEmpty(ParameterVersion);

    public string RawSampleRange
        => $"{SampleFrom.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ~ {SampleTo.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";

    /// <summary>用于缓存键：公式/算法/参数任一变化都必须落到新的缓存项上。</summary>
    public string CacheTag => $"{FormulaVersion}|{AlgorithmVersion}|{ParameterVersion}";

    public string Describe()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"公式={FormulaVersion}; 算法={AlgorithmVersion}; 参数={ParameterVersion}; 计算时间={CalculatedAt:yyyy-MM-dd HH:mm:ss}; 原始样本={RawSampleRange}（{SampleScope}）");
}

/// <summary>统计版本的统一口径与构造。所有报表/看板/导出使用同一份版本串。</summary>
public static class StatisticsVersions
{
    public const string ThroughputFormula = "throughput-fpy-v1";
    public const string ThroughputAlgorithm = "judgement-aggregate-v1";

    public const string PieceYieldFormula = "yield-fpy-v1";
    public const string PieceYieldAlgorithm = "piece-yield-v1";

    public const string DefectTopFormula = "defect-top-v1";
    public const string WarningTopFormula = "warning-top-v1";
    public const string IssueAlgorithm = "issue-top-v1";

    public const string SpcFormula = "spc-imr-cpk-v1";
    public const string SpcAlgorithm = "spc-imr-nelson1-5-v1";

    public const string TrendFormula = "trend-summary-v1";
    public const string TrendAlgorithm = "trend-moments-v1";

    public static StatisticsVersion Build(
        string formulaVersion,
        string algorithmVersion,
        string parameterVersion,
        DateTimeOffset calculatedAt,
        DateTime sampleFrom,
        DateTime sampleTo,
        string sampleScope)
        => new(formulaVersion, algorithmVersion, parameterVersion, calculatedAt, sampleFrom, sampleTo, sampleScope);

    /// <summary>参数版本：配置版本 + 班次窗口 + 型号过滤（可选 SPC 规则掩码）。</summary>
    public static string ParameterVersionOf(
        int configVersion,
        int shiftStartHour,
        int shiftLengthHours,
        string? recipeCode,
        int? spcRuleMask = null)
    {
        var recipe = recipeCode switch
        {
            null => "all",
            "" => "none",
            _ => recipeCode.Trim()
        };
        var rules = spcRuleMask is { } mask ? $";rules={mask.ToString(CultureInfo.InvariantCulture)}" : "";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"cfg={configVersion};shift={shiftStartHour:00}+{shiftLengthHours}h;recipe={recipe}{rules}");
    }

    public static string ShiftRuleText(int shiftStartHour, int shiftLengthHours)
        => $"每班 {shiftLengthHours} 小时，首班从 {shiftStartHour:00}:00 开始，跨零点归同一班";

    public static string TimeRangeText(DateTime from, DateTime to)
        => $"{from.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ~ {to.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";

    public static string RecipeText(string? recipeCode)
        => recipeCode switch
        {
            null => "全部型号",
            "" => "未选型号",
            _ => recipeCode.Trim()
        };
}

/// <summary>
/// 每个统计指标的口径。页面、PDF 与 MCP 展示同一份定义，避免只给一个"直通率"或"过程能力"。
/// </summary>
public sealed record MetricMetadata
{
    /// <summary>指标稳定键，例如 yield.fpy、spc.cpk。</summary>
    public string Key { get; init; } = "";

    /// <summary>统计时间范围，含起止时间。</summary>
    public string TimeRange { get; init; } = "";

    /// <summary>班次规则；不按班次切分的指标也要明确写出。</summary>
    public string ShiftRule { get; init; } = "";

    /// <summary>被排除、未参与计算的样本数（例如未判定件、非统计用途采样）。</summary>
    public int ExcludedCount { get; init; }

    /// <summary>缺失数据数量（没采成、没读到数）。</summary>
    public int MissingCount { get; init; }

    /// <summary>异常数据数量（质量不合格、超规格、预警等）。</summary>
    public int AbnormalCount { get; init; }

    /// <summary>计算公式，含分子分母与单位。</summary>
    public string Formula { get; init; } = "";

    /// <summary>使用的配方/型号版本口径。</summary>
    public string RecipeVersion { get; init; } = "";

    /// <summary>公式/算法/参数版本与原始样本范围。</summary>
    public StatisticsVersion Version { get; init; } = StatisticsVersion.Empty;
}

/// <summary>
/// 统一统计指标模型：页面只渲染模型里的值，不在模板里直接拼接变量名或临时表达式。
/// </summary>
/// <param name="Name">指标名称。</param>
/// <param name="Value">指标值；无法计算时为 null。</param>
/// <param name="Unit">单位，例如 %、次、kN；无量纲指标为空串。</param>
/// <param name="SampleCount">参与计算的样本数量。</param>
/// <param name="CalculatedAt">计算时刻。</param>
/// <param name="IsStale">结果是否已过期（配置或统计版本变化）。</param>
/// <param name="Error">无法计算时的原因。</param>
public sealed record MetricResult(
    string Name,
    decimal? Value,
    string Unit,
    int SampleCount,
    DateTimeOffset CalculatedAt,
    bool IsStale,
    string? Error)
{
    /// <summary>该指标的完整口径。</summary>
    public MetricMetadata Metadata { get; init; } = new();

    public bool HasValue => Value is not null && string.IsNullOrWhiteSpace(Error);

    /// <summary>把值格式化为显示文本；空值显示破折号，绝不把内部表达式名带到界面上。</summary>
    public string FormatValue(string format = "0.##")
        => Value is { } value ? value.ToString(format, CultureInfo.InvariantCulture) : "—";

    /// <summary>带单位的值文本；无单位时不追加空格。</summary>
    public string FormatWithUnit(string format = "0.##")
    {
        var text = FormatValue(format);
        return text == "—" || string.IsNullOrWhiteSpace(Unit) ? text : $"{text} {Unit}";
    }
}
