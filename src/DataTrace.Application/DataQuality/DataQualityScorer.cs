using DataTrace.Domain.Enums;

namespace DataTrace.Application.DataQuality;

public sealed record DataQualityScoreInput(
    string LineName,
    int? StationId,
    string? StationCode,
    string? StationName,
    int ScannedCount,
    IReadOnlyList<(DataQualitySeverity Severity, DataQualityIssueStatus Status)> Issues);

public sealed record DataQualityScoreSummary(
    double OverallScore,
    IReadOnlyList<DataQualityScoreDto> LineScores,
    IReadOnlyList<DataQualityScoreDto> StationScores);

/// <summary>
/// 按产线与工站统计数据质量分数（0–100）。
/// 已忽略（Ignored）与已修复（Repaired）的异常不再扣分，以反映当前有效数据质量。
/// </summary>
public static class DataQualityScorer
{
    public static double SeverityWeight(DataQualitySeverity severity) => severity switch
    {
        DataQualitySeverity.Critical => 20.0,
        DataQualitySeverity.Error => 8.0,
        DataQualitySeverity.Warning => 3.0,
        DataQualitySeverity.Info => 1.0,
        _ => 1.0
    };

    public static double ComputeScore(
        int scannedCount,
        IEnumerable<(DataQualitySeverity Severity, DataQualityIssueStatus Status)> issues)
    {
        var penalty = 0.0;
        foreach (var (severity, status) in issues)
        {
            if (status is DataQualityIssueStatus.Ignored or DataQualityIssueStatus.Repaired)
            {
                continue;
            }

            penalty += SeverityWeight(severity);
        }

        if (penalty <= 0.0)
        {
            return 100.0;
        }

        var effectiveVolume = Math.Max(scannedCount, 20);
        var normalizedPenalty = penalty * (20.0 / effectiveVolume);
        return Math.Round(Math.Clamp(100.0 - normalizedPenalty, 0.0, 100.0), 1);
    }

    public static DataQualityScoreSummary Compute(IEnumerable<DataQualityScoreInput> stationInputs)
    {
        var inputs = stationInputs.ToList();
        var stationScores = new List<DataQualityScoreDto>();

        foreach (var item in inputs)
        {
            var activeIssues = item.Issues
                .Where(x => x.Status is not DataQualityIssueStatus.Ignored and not DataQualityIssueStatus.Repaired)
                .ToList();

            var score = ComputeScore(item.ScannedCount, item.Issues);
            stationScores.Add(new DataQualityScoreDto(
                DataQualityScoreScope.Station,
                item.LineName,
                item.StationId,
                item.StationCode,
                item.StationName,
                score,
                item.ScannedCount,
                activeIssues.Count,
                activeIssues.Count(x => x.Severity == DataQualitySeverity.Critical),
                activeIssues.Count(x => x.Severity == DataQualitySeverity.Error),
                activeIssues.Count(x => x.Severity == DataQualitySeverity.Warning),
                activeIssues.Count(x => x.Severity == DataQualitySeverity.Info)));
        }

        var lineScores = inputs
            .GroupBy(x => x.LineName, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var lineIssues = group.SelectMany(x => x.Issues).ToList();
                var activeIssues = lineIssues
                    .Where(x => x.Status is not DataQualityIssueStatus.Ignored and not DataQualityIssueStatus.Repaired)
                    .ToList();
                var totalScanned = group.Sum(x => x.ScannedCount);
                var score = ComputeScore(totalScanned, lineIssues);

                return new DataQualityScoreDto(
                    DataQualityScoreScope.Line,
                    group.Key,
                    null,
                    null,
                    null,
                    score,
                    totalScanned,
                    activeIssues.Count,
                    activeIssues.Count(x => x.Severity == DataQualitySeverity.Critical),
                    activeIssues.Count(x => x.Severity == DataQualitySeverity.Error),
                    activeIssues.Count(x => x.Severity == DataQualitySeverity.Warning),
                    activeIssues.Count(x => x.Severity == DataQualitySeverity.Info));
            })
            .OrderBy(x => x.Score)
            .ThenBy(x => x.LineName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        double overallScore;
        if (lineScores.Count == 0)
        {
            overallScore = 100.0;
        }
        else
        {
            var allScanned = inputs.Sum(x => x.ScannedCount);
            var allIssues = inputs.SelectMany(x => x.Issues);
            overallScore = ComputeScore(allScanned, allIssues);
        }

        return new DataQualityScoreSummary(
            overallScore,
            lineScores,
            stationScores.OrderBy(x => x.Score).ThenBy(x => x.StationCode, StringComparer.OrdinalIgnoreCase).ToList());
    }
}
