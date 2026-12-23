using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Quality;

/// <summary>智能不良原因分析覆盖的十一个维度。</summary>
public enum DefectAnalysisDimension
{
    Station = 0,
    ProductModel = 1,
    ComponentBatch = 2,
    WorkOrder = 3,
    Shift = 4,
    TestEquipment = 5,
    CalibrationStatus = 6,
    ProcessParameter = 7,
    ConfigurationRevision = 8,
    Alarm = 9,
    CurveFeature = 10
}

/// <summary>排查优先级：只表示统计线索的强弱，不是已确认的根因。</summary>
public enum DefectRiskPriority
{
    Low = 0,
    Medium = 1,
    High = 2
}

/// <summary>
/// 分析阈值与数据上限。集中在这里，界面提示、判定说明和单测使用同一套口径。
/// </summary>
public sealed record DefectCauseAnalysisOptions
{
    /// <summary>当前组至少需要的判定记录数，避免个位数样本制造高优先级噪音。</summary>
    public int MinGroupSampleSize { get; init; } = 5;

    /// <summary>对照组至少需要的判定记录数。</summary>
    public int MinControlSampleSize { get; init; } = 5;

    /// <summary>高优先级要求的双样本比例 z 值。</summary>
    public double HighZScore { get; init; } = 2.58;

    /// <summary>中优先级要求的最低 z 值。</summary>
    public double MediumZScore { get; init; } = 1.0;

    /// <summary>高优先级要求的最小不良率差（百分点，0–1）。</summary>
    public double HighAbsoluteDelta { get; init; } = 0.03;

    /// <summary>中优先级要求的最小不良率差（0–1）。</summary>
    public double MediumAbsoluteDelta { get; init; } = 0.01;

    /// <summary>高优先级要求的最低不良率倍数（当前组 / 对照组）。</summary>
    public double HighRateRatio { get; init; } = 1.5;

    /// <summary>中优先级要求的最低不良率倍数。</summary>
    public double MediumRateRatio { get; init; } = 1.2;

    /// <summary>最多返回的线索条数，按优先级、z 值、差值排序后截断。</summary>
    public int MaxFindings { get; init; } = 60;

    /// <summary>每条线索最多附带的原始不良记录链接数。</summary>
    public int MaxRawLinksPerFinding { get; init; } = 20;

    /// <summary>一次读取的最大采集记录数（包含上期对照范围），超限会明确告警。</summary>
    public int MaxRecords { get; init; } = 30000;

    /// <summary>单次分析窗口的最大天数。</summary>
    public int MaxWindowDays { get; init; } = 90;

    /// <summary>是否加载等长的上一周期作为同组趋势参照。</summary>
    public bool IncludePriorPeriod { get; init; } = true;

    /// <summary>工艺参数“正常基线”偏离的 sigma 倍数。</summary>
    public double ParameterBaselineSigma { get; init; } = 1.5;

    /// <summary>曲线特征“正常基线”偏离的 sigma 倍数。</summary>
    public double CurveBaselineSigma { get; init; } = 2.0;

    /// <summary>建立 OK 基线至少需要多少条 OK 样本。</summary>
    public int MinBaselineSampleSize { get; init; } = 5;
}

/// <summary>分析请求。时间窗口按采集记录触发时间圈定。</summary>
public sealed record DefectCauseAnalysisRequest
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }

    /// <summary>可选工站过滤；为空表示整线。</summary>
    public string? StationCode { get; init; }

    /// <summary>可选产品型号过滤；为空表示全部型号。</summary>
    public string? RecipeCode { get; init; }

    /// <summary>是否加载上一周期用于同组趋势参照。</summary>
    public bool IncludePriorPeriod { get; init; } = true;
}

/// <summary>一条判定记录在某个维度上的分组归属。</summary>
public sealed record DefectGroupMembership(
    DefectAnalysisDimension Dimension,
    string Value,
    string Label);

/// <summary>原始采集记录的定位信息，用于从分析结果直接跳到记录明细。</summary>
public sealed record DefectRawRecordLink(
    string MonthKey,
    long RecordId,
    string SerialNo,
    string StationCode,
    DateTime TriggerTime,
    Judgement Judgement)
{
    public string Url => $"/query/{Uri.EscapeDataString(MonthKey)}/{RecordId}";
}

/// <summary>归并到单条采集记录的分析样本。只有判定为 OK 或 NG 的记录会进入样本。</summary>
public sealed record DefectSample(
    string SampleKey,
    string MonthKey,
    long SessionId,
    long RecordId,
    string SerialNo,
    int StationId,
    string StationCode,
    string RecipeCode,
    DateTime TriggerTime,
    DateTime CompleteTime,
    Judgement Judgement,
    IReadOnlyList<DefectGroupMembership> Memberships,
    DefectRawRecordLink RawRecord)
{
    public bool IsDefect => Judgement == Judgement.Ng;
}

/// <summary>来自已关闭质量异常单的已验证根因，与统计关联线索分开展示。</summary>
public sealed record VerifiedRootCauseRecord(
    long IncidentId,
    string IncidentNumber,
    string Title,
    string RootCauseCategory,
    string RootCauseAnalysis,
    string? VerificationResult,
    DateTime? ClosedAt,
    string? StationCode,
    string? RecipeCode,
    string? SourceMonthKey = null,
    long? SourceRecordId = null)
{
    public string Url => $"/quality/incidents/{IncidentId}";
}

/// <summary>
/// 数据源读取到的事实集合。此处不做归并或判断，便于用真实 SQLite 集成测试覆盖读取层，
/// 也便于用纯内存数据单测分组与统计逻辑。
/// </summary>
public sealed record DefectAnalysisRawData
{
    public IReadOnlyList<ConfigurationBacktestRecordRow> RecordRows { get; init; } = [];
    public IReadOnlyList<ProductGenealogyBinding> GenealogyBindings { get; init; } = [];
    public IReadOnlyList<TestEquipment> Equipment { get; init; } = [];
    public IReadOnlyList<Station> Stations { get; init; } = [];
    public IReadOnlyList<AlarmIncident> Alarms { get; init; } = [];
    public IReadOnlyList<VerifiedRootCauseRecord> VerifiedRootCauses { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool RecordLimitReached { get; init; }
}

/// <summary>供分析器消费的样本集合：当前窗口、上一周期、已核实根因和读取告警。</summary>
public sealed record DefectAnalysisDataset
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public DateTime? PriorFrom { get; init; }
    public DateTime? PriorTo { get; init; }
    public IReadOnlyList<DefectSample> Samples { get; init; } = [];
    public IReadOnlyList<DefectSample> PriorSamples { get; init; } = [];
    public IReadOnlyList<VerifiedRootCauseRecord> VerifiedRootCauses { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool RecordLimitReached { get; init; }
}

/// <summary>某个维度的覆盖情况，明确哪些维度没有数据、哪些已分析但没有显著线索。</summary>
public sealed record DefectDimensionCoverage(
    DefectAnalysisDimension Dimension,
    string DimensionName,
    int SampleCount,
    int GroupCount,
    int FindingCount,
    string Status,
    string Note);

/// <summary>一条统计关联线索：当前组与同期其余样本的比较结果。</summary>
public sealed record DefectFinding
{
    public required string Id { get; init; }
    public DefectAnalysisDimension Dimension { get; init; }
    public required string DimensionName { get; init; }
    public required string GroupValue { get; init; }
    public required string GroupLabel { get; init; }

    /// <summary>当前组判定记录数（分母）。</summary>
    public int SampleSize { get; init; }
    public int DefectCount { get; init; }
    public double CurrentRate { get; init; }

    /// <summary>同期其余样本（对照组）的判定记录数。</summary>
    public int ControlSampleSize { get; init; }
    public int ControlDefectCount { get; init; }
    public double ControlRate { get; init; }

    public double AbsoluteDelta { get; init; }

    /// <summary>当前组不良率 / 对照组不良率；对照组 0 不良时为 null，界面按“对照组无不良”展示。</summary>
    public double? RateRatio { get; init; }

    /// <summary>双样本比例 z 值（合并比例标准误），只用于提示差异强度，不等同于因果证据。</summary>
    public double ZScore { get; init; }

    public DefectRiskPriority Priority { get; init; }
    public required string PriorityRationale { get; init; }
    public required string SuggestedAction { get; init; }

    /// <summary>上一周期同一分组的样本量；未加载上期或无同组数据时为 null。</summary>
    public int? PriorSampleSize { get; init; }
    public int? PriorDefectCount { get; init; }
    public double? PriorRate { get; init; }

    /// <summary>当前组中不良原始记录的链接（最新的在前，数量受 MaxRawLinksPerFinding 限制）。</summary>
    public IReadOnlyList<DefectRawRecordLink> RawRecords { get; init; } = [];

    public bool IsStatisticallySignificant => ZScore >= 1.96;
    public string EvidenceType => "统计关联（待验证）";
}

/// <summary>分析结果。Findings 永远是统计关联；只有 VerifiedRootCauses 来自已关闭并填写根因的质量异常单。</summary>
public sealed record DefectCauseAnalysisReport
{
    public const string AssociationDisclaimer =
        "以下线索为基于历史数据的统计关联，不等同于已验证根因；根因需结合现场核查、实验或已关闭质量异常单的结论确认。";

    public DateTime GeneratedAt { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public DateTime? PriorFrom { get; init; }
    public DateTime? PriorTo { get; init; }

    /// <summary>当前窗口内参与分析的判定记录数（OK + NG；同一件多站分别计入）。</summary>
    public int SampleSize { get; init; }
    public int DefectCount { get; init; }
    public double DefectRate { get; init; }

    /// <summary>上一周期判定记录数；上期无数据或未加载时为 null。</summary>
    public int? PriorSampleSize { get; init; }
    public int? PriorDefectCount { get; init; }
    public double? PriorDefectRate { get; init; }

    public IReadOnlyList<DefectFinding> Findings { get; init; } = [];
    public IReadOnlyList<VerifiedRootCauseRecord> VerifiedRootCauses { get; init; } = [];
    public IReadOnlyList<DefectDimensionCoverage> DimensionCoverage { get; init; } = [];
    public string Summary { get; init; } = "";
    public IReadOnlyList<string> RecommendedActions { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public bool RecordLimitReached { get; init; }

    public int HighPriorityCount => Findings.Count(item => item.Priority == DefectRiskPriority.High);
    public int MediumPriorityCount => Findings.Count(item => item.Priority == DefectRiskPriority.Medium);
    public int LowPriorityCount => Findings.Count(item => item.Priority == DefectRiskPriority.Low);
}

/// <summary>只读分析数据源：读取窗口及上一周期的记录、配置台账、报警与已关闭异常单。</summary>
public interface IDefectAnalysisDataSource
{
    Task<DefectAnalysisRawData> LoadAsync(
        DefectCauseAnalysisRequest request,
        DefectCauseAnalysisOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>智能不良原因分析服务入口。</summary>
public interface IDefectCauseAnalysisService
{
    Task<DefectCauseAnalysisReport> AnalyzeAsync(
        DefectCauseAnalysisRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>维度与优先级的中文名称集中在这里，分析摘要、表格与测试使用同一套文案。</summary>
public static class DefectAnalysisLabels
{
    public static string Name(this DefectAnalysisDimension dimension) => dimension switch
    {
        DefectAnalysisDimension.Station => "工站",
        DefectAnalysisDimension.ProductModel => "产品型号",
        DefectAnalysisDimension.ComponentBatch => "零部件批次",
        DefectAnalysisDimension.WorkOrder => "工单",
        DefectAnalysisDimension.Shift => "班次",
        DefectAnalysisDimension.TestEquipment => "测试设备",
        DefectAnalysisDimension.CalibrationStatus => "设备校准状态",
        DefectAnalysisDimension.ProcessParameter => "工艺参数",
        DefectAnalysisDimension.ConfigurationRevision => "配置版本",
        DefectAnalysisDimension.Alarm => "报警记录",
        DefectAnalysisDimension.CurveFeature => "曲线特征",
        _ => dimension.ToString()
    };

    public static string Name(this DefectRiskPriority priority) => priority switch
    {
        DefectRiskPriority.High => "高",
        DefectRiskPriority.Medium => "中",
        _ => "低"
    };

    public static string NoDataHint(this DefectAnalysisDimension dimension) => dimension switch
    {
        DefectAnalysisDimension.ComponentBatch => "所选记录没有有效的零部件批次绑定",
        DefectAnalysisDimension.WorkOrder => "所选记录没有工单绑定快照",
        DefectAnalysisDimension.Shift => "所选记录没有班次快照",
        DefectAnalysisDimension.TestEquipment => "相关工站尚未登记测试设备台账",
        DefectAnalysisDimension.CalibrationStatus => "相关工站未登记带校准信息的测试设备",
        DefectAnalysisDimension.ProcessParameter => "所选记录没有可比较的数值工艺参数",
        DefectAnalysisDimension.ConfigurationRevision => "所选记录没有配置修订号",
        DefectAnalysisDimension.Alarm => "分析窗口内没有与记录时间/工站匹配的报警",
        DefectAnalysisDimension.CurveFeature => "所选记录没有带特征的曲线数据",
        _ => "所选范围内没有该维度的可用数据"
    };
}
