using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

/// <summary>配置修改历史数据回测的请求参数。</summary>
public sealed record ConfigurationBacktestRequest
{
    /// <summary>候选配置草稿/修订号；与 CandidateSnapshot 二选一。</summary>
    public long? DraftId { get; init; }

    /// <summary>候选配置完整快照（页面未保存修改或测试直接传入）。</summary>
    public AppConfigurationSnapshot? CandidateSnapshot { get; init; }

    /// <summary>原始配置快照；为空时读取当前在线配置。历史记录若有采集时绑定的修订，优先按该修订还原。</summary>
    public AppConfigurationSnapshot? BaseSnapshot { get; init; }

    /// <summary>在候选快照（无候选时在原始快照）上叠加的临时参数调整。</summary>
    public IReadOnlyList<ConfigurationBacktestOverride>? Overrides { get; init; }

    /// <summary>时间范围起点（含）。未指定时对在线查询默认最近 30 天。</summary>
    public DateTime? From { get; init; }

    /// <summary>时间范围终点（含）。未指定时对在线查询默认当前时刻。</summary>
    public DateTime? To { get; init; }

    public int? StationId { get; init; }

    public string? StationCode { get; init; }

    /// <summary>型号编码：null = 不限；"" = 仅未选型号；其它 = 精确匹配。</summary>
    public string? RecipeCode { get; init; }

    public int? WorkOrderId { get; init; }

    /// <summary>按工单号快照过滤（工单删除或改名后仍可查）。</summary>
    public string? WorkOrderCode { get; init; }

    public int MaxRecords { get; init; } = 20000;

    /// <summary>原始配置是否优先使用记录采集时绑定的不可变配置修订，缺失时再回落到 BaseSnapshot。</summary>
    public bool UseRecordCapturedRevision { get; init; } = true;

    /// <summary>直接传入历史记录（测试或离线复算）；传入后不再查询运行库。</summary>
    public IReadOnlyList<CollectRecord>? Samples { get; init; }
}

public sealed record ConfigurationBacktestOverride(string ParameterKey, string NewValue);

public enum ConfigurationBacktestVerdict
{
    Ok,
    Ng,
    Unbacktestable
}

public enum ConfigurationBacktestOutcome
{
    UnchangedOk,
    UnchangedNg,
    OkToNg,
    NgToOk,
    Unbacktestable
}

/// <summary>无法回测的原因分类：原始值缺失、依赖缺失等单独标记，不混入合格/不合格统计。</summary>
public enum ConfigurationBacktestUnbacktestableReason
{
    MissingRawValue,
    MissingDependency,
    MissingHistoricalTagData,
    MissingCurveData,
    MissingStationConfig,
    InvalidConfiguration
}

public sealed record ConfigurationBacktestMetrics
{
    public int SampleCount { get; init; }
    public int EvaluatedCount { get; init; }
    public int UnbacktestableCount { get; init; }
    public int OriginalPassCount { get; init; }
    public int OriginalFailCount { get; init; }
    public int NewPassCount { get; init; }
    public int NewFailCount { get; init; }
    public double OriginalPassRate { get; init; }
    public double NewPassRate { get; init; }
    public int NewDefects { get; init; }
    public int FixedDefects { get; init; }
    public int UnchangedPass { get; init; }
    public int UnchangedFail { get; init; }
    public int VerdictChangedCount { get; init; }
    public double VerdictChangedRate { get; init; }
    public int OriginalMismatchCount { get; init; }
    public double OriginalConsistencyRate { get; init; }
    public IReadOnlyDictionary<ConfigurationBacktestUnbacktestableReason, int> UnbacktestableReasons { get; init; }
        = new Dictionary<ConfigurationBacktestUnbacktestableReason, int>();
}

public sealed record ConfigurationBacktestChange(
    string Category,
    string CategoryLabel,
    string ChangeKind,
    string EntityType,
    string EntityKey,
    string DisplayName,
    string? Field,
    string? FieldLabel,
    string? Before,
    string? After,
    bool Supported);

public sealed record ConfigurationBacktestTagResult(
    int TagId,
    string TagName,
    string? Unit,
    string OldValue,
    string NewValue,
    string OldVerdict,
    string NewVerdict,
    string? OldRule,
    string? NewRule,
    string? OldLimits,
    string? NewLimits,
    string? Detail);

public sealed record ConfigurationBacktestCurveResult(
    int CurveDefinitionId,
    string CurveCode,
    string CurveName,
    string SeriesName,
    string OldVerdict,
    string NewVerdict,
    string? OldReason,
    string? NewReason);

public sealed record ConfigurationBacktestRecordResult(
    string MonthKey,
    long RecordId,
    string SerialNo,
    string PalletCode,
    int StationId,
    string StationCode,
    string RecipeCode,
    int? WorkOrderId,
    string? WorkOrderCode,
    DateTime TriggerTime,
    short ResultCode,
    Judgement ActualJudgement,
    ConfigurationBacktestVerdict OriginalVerdict,
    ConfigurationBacktestVerdict NewVerdict,
    ConfigurationBacktestOutcome Outcome,
    bool Changed,
    string ChangeReason,
    bool? OriginalMatchesActual,
    string? ActualMismatchReason,
    long? OriginalConfigurationRevisionId,
    IReadOnlyList<ConfigurationBacktestUnbacktestableReason> UnbacktestableReasons,
    IReadOnlyList<string> UnbacktestableDetails,
    IReadOnlyList<ConfigurationBacktestTagResult> Tags,
    IReadOnlyList<ConfigurationBacktestCurveResult> Curves);

public sealed record ConfigurationBacktestResult
{
    public int BaseVersion { get; init; }
    public string BaseContentHash { get; init; } = "";
    public int CandidateVersion { get; init; }
    public string CandidateContentHash { get; init; } = "";
    public long? CandidateDraftId { get; init; }
    public DateTime GeneratedAt { get; init; }
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string FilterSummary { get; init; } = "";
    public bool Truncated { get; init; }
    public int RecordsUsingCapturedRevision { get; init; }
    public int RecordsUsingBaseSnapshot { get; init; }
    public ConfigurationBacktestMetrics Metrics { get; init; } = new();
    public IReadOnlyList<string> SupportedChangeTypes { get; init; } = ConfigurationBacktestSupportedChanges.All;
    public IReadOnlyList<ConfigurationBacktestChange> Changes { get; init; } = [];
    public IReadOnlyList<string> ValidationErrors { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public IReadOnlyList<ConfigurationBacktestRecordResult> ChangedRecords { get; init; } = [];
    public IReadOnlyList<ConfigurationBacktestRecordResult> UnbacktestableRecords { get; init; } = [];
    public IReadOnlyList<ConfigurationBacktestRecordResult> OriginalMismatchRecords { get; init; } = [];

    /// <summary>回测全程只读，绝不改写历史生产数据。</summary>
    public bool HistoricalRecordsModified => false;

    /// <summary>回测结果只作参考，实际发布仍需独立确认，不自动发布或改配置。</summary>
    public bool RequiresIndependentConfirmation => true;

    public string Disclaimer => ConfigurationBacktestText.Disclaimer;
}

public interface IConfigurationBacktestService
{
    Task<ConfigurationBacktestResult> RunAsync(
        ConfigurationBacktestRequest request,
        CancellationToken cancellationToken = default);
}

public static class ConfigurationBacktestSupportedChanges
{
    public static readonly IReadOnlyList<string> All =
    [
        "上下限修改",
        "倍率和偏移修改",
        "标定曲线修改",
        "状态码映射修改",
        "型号配方修改",
        "曲线判据修改",
        "计算点位表达式修改"
    ];
}

public static class ConfigurationBacktestVerdictTokens
{
    public const string Ok = "OK";
    public const string Ng = "NG";
    public const string Warning = "Warning";
    public const string Invalid = "Invalid";
    public const string Missing = "Missing";
    public const string Skipped = "Skipped";
    public const string NotJudged = "NotJudged";
    public const string Unbacktestable = "Unbacktestable";
}

public static class ConfigurationBacktestText
{
    public const string Disclaimer = "回测仅基于历史数据评估配置修改影响，不会修改任何历史生产记录或在线配置，也不会自动发布；实际发布前仍需由工程师/管理员独立确认。";

    public static string VerdictText(ConfigurationBacktestVerdict verdict) => verdict switch
    {
        ConfigurationBacktestVerdict.Ok => "合格",
        ConfigurationBacktestVerdict.Ng => "不合格",
        _ => "无法回测"
    };

    public static string VerdictTokenText(string token) => token switch
    {
        ConfigurationBacktestVerdictTokens.Ok => "合格",
        ConfigurationBacktestVerdictTokens.Ng => "不合格",
        ConfigurationBacktestVerdictTokens.Warning => "预警",
        ConfigurationBacktestVerdictTokens.Invalid => "无效",
        ConfigurationBacktestVerdictTokens.Missing => "缺测",
        ConfigurationBacktestVerdictTokens.Skipped => "跳过",
        ConfigurationBacktestVerdictTokens.NotJudged => "不判定",
        ConfigurationBacktestVerdictTokens.Unbacktestable => "无法回测",
        _ => token
    };

    public static string OutcomeText(ConfigurationBacktestOutcome outcome) => outcome switch
    {
        ConfigurationBacktestOutcome.UnchangedOk => "合格→合格",
        ConfigurationBacktestOutcome.UnchangedNg => "不合格→不合格",
        ConfigurationBacktestOutcome.OkToNg => "合格→不合格",
        ConfigurationBacktestOutcome.NgToOk => "不合格→合格",
        _ => "无法回测"
    };

    public static string UnbacktestableReasonText(ConfigurationBacktestUnbacktestableReason reason) => reason switch
    {
        ConfigurationBacktestUnbacktestableReason.MissingRawValue => "历史原始值缺失",
        ConfigurationBacktestUnbacktestableReason.MissingDependency => "依赖点位缺失",
        ConfigurationBacktestUnbacktestableReason.MissingHistoricalTagData => "历史点位数据缺失",
        ConfigurationBacktestUnbacktestableReason.MissingCurveData => "历史曲线数据缺失",
        ConfigurationBacktestUnbacktestableReason.MissingStationConfig => "工站配置缺失",
        _ => "配置无法求值"
    };
}
