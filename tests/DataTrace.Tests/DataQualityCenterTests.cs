using DataTrace.Application.DataQuality;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Diagnostics;

namespace DataTrace.Tests;

public sealed class DataQualityCenterTests
{
    [Fact]
    public void Scorer_computes_line_and_station_scores_and_excludes_ignored_or_repaired()
    {
        var summary = DataQualityScorer.Compute(
        [
            new DataQualityScoreInput(
                "Line-A", 1, "ST01", "压装站", 20,
                [(DataQualitySeverity.Error, DataQualityIssueStatus.Open), (DataQualitySeverity.Warning, DataQualityIssueStatus.Ignored)]),
            new DataQualityScoreInput(
                "Line-A", 2, "ST02", "终检站", 20,
                [(DataQualitySeverity.Critical, DataQualityIssueStatus.Repaired)]),
            new DataQualityScoreInput(
                "Line-B", 3, "ST03", "包装站", 40,
                [(DataQualitySeverity.Warning, DataQualityIssueStatus.Quarantined)])
        ]);

        Assert.Equal(2, summary.LineScores.Count);
        Assert.Equal(3, summary.StationScores.Count);

        var st01 = summary.StationScores.Single(s => s.StationCode == "ST01");
        Assert.Equal(92.0, st01.Score);
        Assert.Equal(1, st01.IssueCount);

        var st02 = summary.StationScores.Single(s => s.StationCode == "ST02");
        Assert.Equal(100.0, st02.Score);
        Assert.Equal(0, st02.IssueCount);

        var lineA = summary.LineScores.Single(l => l.LineName == "Line-A");
        Assert.Equal(96.0, lineA.Score);

        var lineB = summary.LineScores.Single(l => l.LineName == "Line-B");
        Assert.Equal(98.5, lineB.Score);
    }

    [Fact]
    public void DetectorRules_resolve_line_and_detect_basic_conditions()
    {
        var plc = new PlcConnection { Id = 1, Name = "PLC-Main" };
        var stWithLine = new Station { Code = "ST01", LineName = "装配一线", PlcConnection = plc };
        var stFallback = new Station { Code = "ST02", LineName = null, PlcConnection = plc };
        var stDefault = new Station { Code = "ST03", LineName = null, PlcConnection = null };

        Assert.Equal("装配一线", DataQualityDetectorRules.ResolveLineName(stWithLine, plc));
        Assert.Equal("PLC-Main", DataQualityDetectorRules.ResolveLineName(stFallback, plc));
        Assert.Equal(DataQualityDetectorRules.DefaultLineName, DataQualityDetectorRules.ResolveLineName(stDefault, null));

        var utc = new DateTime(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);
        Assert.True(DataQualityDetectorRules.HasPlcClockSkew(utc.AddSeconds(45), utc, 30, out var skew));
        Assert.Equal(45.0, skew, 1);
        Assert.False(DataQualityDetectorRules.HasPlcClockSkew(utc.AddSeconds(10), utc, 30, out _));

        Assert.True(DataQualityDetectorRules.IsTimeRollback(utc, utc.AddSeconds(-5)));
        Assert.True(DataQualityDetectorRules.IsTimeRollback(utc, utc.AddSeconds(5), utc.AddSeconds(2)));
        Assert.False(DataQualityDetectorRules.IsTimeRollback(utc, utc.AddSeconds(5), utc.AddSeconds(6)));

        Assert.True(DataQualityDetectorRules.IsUnitInconsistent("mm", "cm"));
        Assert.False(DataQualityDetectorRules.IsUnitInconsistent("mm", "MM"));
    }
}
