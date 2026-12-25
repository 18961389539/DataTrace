namespace DataTrace.Web.Services;

/// <summary>工站配置健康检查结果分级；不使用单一健康评分，必须修复项必须单独暴露。</summary>
public enum StationHealthGrade
{
    MustFix = 0,
    Suggestion = 1,
    Unverified = 2,
    Verified = 3
}

/// <summary>单个检查项的总体状态。</summary>
public enum StationHealthCheckState
{
    Passed = 0,
    MustFix = 1,
    Suggestion = 2,
    Unverified = 3,
    NotEnabled = 4
}

/// <summary>健康检查问题上的快捷操作类型。</summary>
public static class StationHealthActionKinds
{
    public const string LocateField = "field";
    public const string OpenTab = "tab";
    public const string EditTag = "tag";
    public const string EditCurve = "curve";
    public const string EditAlarm = "alarm";
    public const string TrialRead = "trial";
    public const string OpenUrl = "url";
}

/// <summary>点击健康检查异常后可执行的定位/查看操作。</summary>
public sealed record StationHealthAction(
    string Label,
    string Kind,
    string? Target = null,
    int Tab = -1,
    int? EntityId = null);

/// <summary>一条带原因与处理建议的健康检查发现。</summary>
public sealed record StationHealthFinding(
    string CheckKey,
    StationHealthGrade Grade,
    string Title,
    string Reason,
    string Suggestion,
    IReadOnlyList<StationHealthAction>? Actions = null,
    string? TagName = null,
    string? CurveCode = null)
{
    public IReadOnlyList<StationHealthAction> SafeActions => Actions ?? [];

    public string GradeText => Grade switch
    {
        StationHealthGrade.MustFix => "必须修复",
        StationHealthGrade.Suggestion => "建议优化",
        StationHealthGrade.Unverified => "尚未验证",
        _ => "已验证通过"
    };

    public string GradeIcon => Grade switch
    {
        StationHealthGrade.MustFix => "🔴",
        StationHealthGrade.Suggestion => "🟡",
        StationHealthGrade.Unverified => "🟡",
        _ => "🟢"
    };
}

/// <summary>一个检查项目（PLC 通信 / 触发地址 / 点位配置 / 地址冲突 / 型号配置 / 曲线配置 / 数据存储 / MES 配置等）。</summary>
public sealed record StationHealthCheck(
    string Key,
    string Name,
    StationHealthCheckState State,
    string StatusText,
    string Summary,
    IReadOnlyList<StationHealthFinding> Findings)
{
    public bool IsAbnormal => State != StationHealthCheckState.Passed;

    public bool HasMustFix => Findings.Any(finding => finding.Grade == StationHealthGrade.MustFix);

    /// <summary>检查项的首个可执行操作，供直接点击异常状态时定位配置项。</summary>
    public StationHealthAction? PrimaryAction => Findings
        .OrderBy(finding => (int)finding.Grade)
        .SelectMany(finding => finding.SafeActions)
        .FirstOrDefault();

    public int MustFixCount => Findings.Count(finding => finding.Grade == StationHealthGrade.MustFix);

    public int SuggestionCount => Findings.Count(finding => finding.Grade == StationHealthGrade.Suggestion);

    public int UnverifiedCount => Findings.Count(finding => finding.Grade == StationHealthGrade.Unverified);
}

/// <summary>工站配置实时健康检查报告：按必须修复 / 建议优化 / 尚未验证 / 已验证通过四类呈现。</summary>
public sealed record StationHealthReport(
    string StationCode,
    IReadOnlyList<StationHealthCheck> Checks,
    IReadOnlyList<StationHealthFinding> Findings)
{
    public static StationHealthReport Empty { get; } = new("", [], []);

    public int MustFixCount => Findings.Count(finding => finding.Grade == StationHealthGrade.MustFix);

    public int SuggestionCount => Findings.Count(finding => finding.Grade == StationHealthGrade.Suggestion);

    public int UnverifiedCount => Findings.Count(finding => finding.Grade == StationHealthGrade.Unverified);

    /// <summary>已验证通过的检查项数量。</summary>
    public int VerifiedCount => Checks.Count(check => check.State == StationHealthCheckState.Passed);

    public IReadOnlyList<StationHealthFinding> MustFixFindings => OfGrade(StationHealthGrade.MustFix);

    public IReadOnlyList<StationHealthFinding> SuggestionFindings => OfGrade(StationHealthGrade.Suggestion);

    public IReadOnlyList<StationHealthFinding> UnverifiedFindings => OfGrade(StationHealthGrade.Unverified);

    public IReadOnlyList<StationHealthCheck> VerifiedChecks
        => Checks.Where(check => check.State == StationHealthCheckState.Passed).ToList();

    public bool HasMustFix => MustFixCount > 0;

    public StationHealthCheck? FindCheck(string key)
        => Checks.FirstOrDefault(check => string.Equals(check.Key, key, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<StationHealthFinding> OfGrade(StationHealthGrade grade)
        => Findings.Where(finding => finding.Grade == grade)
            .OrderBy(finding => CheckOrder(finding.CheckKey))
            .ThenBy(finding => finding.Title, StringComparer.Ordinal)
            .ToList();

    private static int CheckOrder(string key) => key switch
    {
        StationHealthCheckKeys.PlcCommunication => 0,
        StationHealthCheckKeys.TriggerAddress => 1,
        StationHealthCheckKeys.Points => 2,
        StationHealthCheckKeys.AddressConflict => 3,
        StationHealthCheckKeys.Recipes => 4,
        StationHealthCheckKeys.Curves => 5,
        StationHealthCheckKeys.DataStorage => 6,
        StationHealthCheckKeys.Mes => 7,
        StationHealthCheckKeys.Basic => 8,
        StationHealthCheckKeys.Alarms => 9,
        _ => 99
    };
}

public static class StationHealthCheckKeys
{
    public const string PlcCommunication = "plc-communication";
    public const string TriggerAddress = "trigger-address";
    public const string Points = "points";
    public const string AddressConflict = "address-conflict";
    public const string Recipes = "recipes";
    public const string Curves = "curves";
    public const string DataStorage = "data-storage";
    public const string Mes = "mes";
    public const string Basic = "basic";
    public const string Alarms = "alarms";
}
