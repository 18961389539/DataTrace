using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 智能点位诊断的异常类型。每一类都对应现场一种"PLC 通信正常但数据不对"的典型故障。
/// </summary>
/// <remarks>
/// 枚举值会写进诊断结果的序列化与审计，新增只能往后加，不能插中间。
/// </remarks>
public enum TagAnomalyKind
{
    /// <summary>数据长期不变：连续生产周期变化量为零。检查地址或设备是否还在更新。</summary>
    StuckValue = 0,

    /// <summary>数值突然放大：相对历史分布整体偏移一个数量级。检查倍率及单位。</summary>
    ScaleJump = 1,

    /// <summary>数值明显异常：与数据类型对照解码结果不符。检查 Int、Float 类型。</summary>
    TypeMismatch = 2,

    /// <summary>浮点数异常：疑似字序/字节序解错。检查 PLC 字序。</summary>
    FloatWordOrder = 3,

    /// <summary>周期性丢失：应采周期里时有时无。检查通信及触发时序。</summary>
    PeriodicLoss = 4,

    /// <summary>点位重复：地址或数值与另一点位高度重合。检查重复配置。</summary>
    DuplicateTag = 5,

    /// <summary>数据跳变：滑动窗口内出现远超历史波动的突变。检查干扰或设备状态。</summary>
    ValueJump = 6,

    /// <summary>频繁无效值：无效值比例过高。检查传感器及配置。</summary>
    FrequentInvalid = 7,

    /// <summary>数值长期贴近上限：趋势贴边。检查工艺稳定性。</summary>
    NearLimit = 8,

    /// <summary>文件数据未更新：文件源内容/时间未随生产推进。检查设备文件输出。</summary>
    FileStale = 9
}

/// <summary>异常类型的中文名与推荐提示（界面与导出共用同一套说法）。</summary>
public static class TagAnomalyKindInfo
{
    public static string DisplayName(this TagAnomalyKind kind) => kind switch
    {
        TagAnomalyKind.StuckValue => "数据长期不变",
        TagAnomalyKind.ScaleJump => "数值突然放大",
        TagAnomalyKind.TypeMismatch => "数值明显异常",
        TagAnomalyKind.FloatWordOrder => "浮点数异常",
        TagAnomalyKind.PeriodicLoss => "周期性丢失",
        TagAnomalyKind.DuplicateTag => "点位重复",
        TagAnomalyKind.ValueJump => "数据跳变",
        TagAnomalyKind.FrequentInvalid => "频繁无效值",
        TagAnomalyKind.NearLimit => "数值长期贴近上限",
        TagAnomalyKind.FileStale => "文件数据未更新",
        _ => kind.ToString()
    };

    public static string RecommendedHint(this TagAnomalyKind kind) => kind switch
    {
        TagAnomalyKind.StuckValue => "检查地址或设备更新",
        TagAnomalyKind.ScaleJump => "检查倍率及单位",
        TagAnomalyKind.TypeMismatch => "检查 Int、Float 类型",
        TagAnomalyKind.FloatWordOrder => "检查 PLC 字序",
        TagAnomalyKind.PeriodicLoss => "检查通信及触发时序",
        TagAnomalyKind.DuplicateTag => "检查重复配置",
        TagAnomalyKind.ValueJump => "检查干扰或设备状态",
        TagAnomalyKind.FrequentInvalid => "检查传感器及配置",
        TagAnomalyKind.NearLimit => "检查工艺稳定性",
        TagAnomalyKind.FileStale => "检查设备文件输出",
        _ => "检查点位配置"
    };
}

/// <summary>
/// 一次诊断用的单点样本（比 <c>TagTrendPoint</c> 多带质量标记与原始值，
/// 否则"频繁无效值""对照类型解码"这两类没有判据）。
/// </summary>
public sealed class TagQualitySample
{
    public DateTime Time { get; init; }

    /// <summary>换算后的工程值；无效样本可能为 null。</summary>
    public double? NumericValue { get; init; }

    /// <summary>解码后的原始值（未应用倍率/偏置）；历史 null 表示未记录。</summary>
    public double? RawValue { get; init; }

    /// <summary>采集当时倍率快照；历史 null 表示未记录。</summary>
    public double? Scale { get; init; }

    public Domain.Enums.DataQuality Quality { get; init; } = Domain.Enums.DataQuality.Normal;

    public string? QualityReason { get; init; }

    public string RecipeCode { get; init; } = "";

    public string PalletCode { get; init; } = "";

    public bool IsOutOfLimit { get; init; }

    public double? LowerLimit { get; init; }

    public double? UpperLimit { get; init; }

    /// <summary>文件源归档字节 CRC；同一 CRC 连续出现说明设备没写新文件。</summary>
    public uint? ArchiveCrc32 { get; init; }
}

/// <summary>
/// 诊断分析的抑制上下文：停机、固定状态码、样本不足、身份/诊断用途
/// 都不该被当成故障。缺了这层，现场会天天被"停机时数值不变"刷屏。
/// </summary>
public sealed record TagAnalysisContext(
    int SampleCount,
    int ProductionCycleCount,
    bool EquipmentRunning,
    bool IsStatusLike,
    bool IsIdentityOrDiagnostic,
    string? DominantRecipeCode)
{
    /// <summary>样本不足时不报异常，只在报告里记"样本不足"。</summary>
    public bool HasEnoughSamples(int minSamples) => SampleCount >= minSamples;

    /// <summary>连续测量类且设备在跑、样本够，才允许报"看起来像坏了"的那几类。</summary>
    public bool CanReportProcessAnomaly(int minSamples)
        => EquipmentRunning
           && !IsStatusLike
           && !IsIdentityOrDiagnostic
           && HasEnoughSamples(minSamples);
}

/// <summary>倍率试算候选。只读展示，落配置必须工程师确认。</summary>
public sealed record ScaleCandidate(
    double Scale,
    double ConvertedValue,
    string Unit,
    bool LandsInHistoricalRange,
    string Reason)
{
    public string Display => $"{Scale.ToString("0.####")} → {ConvertedValue.ToString("0.####")}{Unit}";
}

/// <summary>
/// 一条智能点位诊断结论。全部只读：界面上的"试算倍率""打开配置"都不改参数，
/// 真正改倍率/类型/字序必须工程师在点位配置里确认后保存。
/// </summary>
public sealed record TagQualityFinding(
    string FindingId,
    TagAnomalyKind Kind,
    int StationId,
    string StationCode,
    string StationName,
    int TagId,
    string TagName,
    string Title,
    string Hint,
    string Evidence,
    DateTime DetectedAt,
    int SampleCount,
    double Confidence,
    bool IsSuppressed,
    string? SuppressReason,
    double? CurrentValue = null,
    string? Unit = null,
    double? HistoricalMin = null,
    double? HistoricalMax = null,
    double? CurrentScale = null,
    double? CandidateScale = null,
    double? CandidateValue = null,
    IReadOnlyList<ScaleCandidate>? ScaleCandidates = null)
{
    /// <summary>界面卡片标题：有具体标题用具体标题，否则用异常类型名。</summary>
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Kind.DisplayName() : Title;

    /// <summary>抑制项默认折叠，但仍保留，方便工程师核对"为什么不报"。</summary>
    public bool IsActionable => !IsSuppressed && Confidence >= 0.5;
}

/// <summary>一次自动数据质量分析的汇总报告。</summary>
public sealed record TagQualityDiagnosisReport(
    DateTime GeneratedAt,
    TimeSpan Lookback,
    IReadOnlyList<TagQualityFinding> Findings,
    int ScannedTagCount,
    int ScannedSampleCount,
    string Summary)
{
    public static TagQualityDiagnosisReport Empty { get; } = new(
        DateTime.MinValue,
        TimeSpan.Zero,
        [],
        0,
        0,
        "尚未分析");

    public IReadOnlyList<TagQualityFinding> Actionable
        => Findings.Where(item => item.IsActionable).ToList();

    public int ActionableCount => Actionable.Count;
}

/// <summary>诊断服务：自动分析 + 手动重算 + 倍率试算（只读）。</summary>
public interface ITagQualityDiagnosisService
{
    /// <summary>当前缓存的报告；后台服务定期刷新，页面直接读。</summary>
    TagQualityDiagnosisReport Current { get; }

    /// <summary>立即跑一轮全量分析（页面"刷新"按钮 / 后台服务共用）。</summary>
    Task<TagQualityDiagnosisReport> AnalyzeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 倍率试算：给定当前倍率/当前值/历史中心，给出 10 的幂候选与换算结果。
    /// 纯计算，不读库、不改配置。
    /// </summary>
    IReadOnlyList<ScaleCandidate> TrialScale(
        double currentScale,
        double currentValue,
        double historicalMin,
        double historicalMax,
        string? unit);

    /// <summary>按工站过滤当前报告（页面筛选用）。</summary>
    IReadOnlyList<TagQualityFinding> FindByStation(int stationId);
}

/// <summary>诊断结果缓存：采集/页面/导出读同一份，避免各算各的。</summary>
public interface ITagQualityDiagnosisCache
{
    TagQualityDiagnosisReport Current { get; }

    void Publish(TagQualityDiagnosisReport report);
}

/// <summary>默认内存缓存。诊断是观测手段，不进库 —— 重启重算即可。</summary>
public sealed class TagQualityDiagnosisCache : ITagQualityDiagnosisCache
{
    private TagQualityDiagnosisReport _current = TagQualityDiagnosisReport.Empty;

    public TagQualityDiagnosisReport Current => Volatile.Read(ref _current);

    public void Publish(TagQualityDiagnosisReport report)
        => Volatile.Write(ref _current, report ?? TagQualityDiagnosisReport.Empty);
}
