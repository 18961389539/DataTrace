using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

internal sealed class BacktestSideEvaluation
{
    public required string Label { get; init; }
    public required AppConfigurationSnapshot Snapshot { get; init; }
    public Station? Station { get; init; }
    public Recipe? Recipe { get; init; }
    public bool IsOriginal { get; init; }
    public bool Ng { get; set; }
    public Dictionary<int, BacktestTagOutcome> TagOutcomes { get; } = new();
    public List<BacktestCurveOutcome> CurveOutcomes { get; } = [];
    public HashSet<ConfigurationBacktestUnbacktestableReason> Reasons { get; } = [];
    public List<string> ReasonDetails { get; } = [];

    public ConfigurationBacktestVerdict Verdict => Reasons.Count > 0
        ? ConfigurationBacktestVerdict.Unbacktestable
        : Ng
            ? ConfigurationBacktestVerdict.Ng
            : ConfigurationBacktestVerdict.Ok;

    public void AddUnbacktestable(ConfigurationBacktestUnbacktestableReason reason, string detail)
    {
        Reasons.Add(reason);
        if (!string.IsNullOrWhiteSpace(detail) && !ReasonDetails.Contains(detail, StringComparer.Ordinal))
        {
            ReasonDetails.Add(detail);
        }
    }
}

internal sealed class BacktestTagOutcome
{
    public int TagId { get; init; }
    public string TagName { get; init; } = "";
    public string? Unit { get; init; }
    public string ValueText { get; init; } = "—";
    public string Verdict { get; init; } = ConfigurationBacktestVerdictTokens.Skipped;
    public string? Rule { get; init; }
    public string? Detail { get; init; }
    public string? LimitsText { get; init; }
    public bool Unbacktestable { get; init; }
}

internal sealed record BacktestCurveSeriesOutcome(
    int CurveDefinitionId,
    string CurveCode,
    string CurveName,
    string SeriesName,
    string Verdict,
    string? Reason);

internal sealed class BacktestCurveOutcome
{
    public List<BacktestCurveSeriesOutcome> Series { get; } = [];
}

internal enum BacktestValueState
{
    Normal,
    MissingRead,
    Invalid,
    Unbacktestable
}

internal sealed record BacktestResolvedValue
{
    public static readonly BacktestResolvedValue NoRow = new() { HasStoredRow = false, State = BacktestValueState.MissingRead };

    public bool HasStoredRow { get; init; }
    public BacktestValueState State { get; init; }
    public double? Numeric { get; init; }
    public string? Text { get; init; }
    public string? Reason { get; init; }
    public string? Detail { get; init; }
    public string? Rule { get; init; }
    public ConfigurationBacktestUnbacktestableReason? UnbacktestableReason { get; init; }
    public string? UnbacktestableDetail { get; init; }
    public bool FromComputed { get; init; }
}
