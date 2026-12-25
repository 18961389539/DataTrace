using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Storage;
using Xunit;

namespace DataTrace.Tests.Replay;

public sealed class ReplayReportBuilderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dt-rep-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task BuildHtmlAndCsv_AndStoreRoundTrip_IncludesMetricsAndPointByPointDiff()
    {
        var result = new PlcSessionReplayResult(
            ReportId: "rep-001",
            RecordingId: "rec-001",
            RecordingName: "Line1 Capture",
            ReplayedAtUtc: new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc),
            BaselineVersion: 1,
            CandidateVersion: 2,
            CandidateDraftId: 9,
            SimulateLatency: true,
            SimulateFaults: true,
            TriggerResults:
            [
                new PlcReplayTriggerResult(
                    Sequence: 1,
                    TriggerOffsetMs: 120,
                    StationId: 1,
                    StationCode: "ST01",
                    PalletCode: "P001",
                    SerialNo: "SN001",
                    RecipeCode: "R1",
                    BaselineJudgement: Judgement.Ok,
                    CandidateJudgement: Judgement.Ng,
                    BaselineResultCode: ResultCodes.Success,
                    CandidateResultCode: ResultCodes.QualityRejected,
                    BaselineDurationMs: 1.2,
                    CandidateDurationMs: 1.4,
                    NetworkLatencyMs: 18.5,
                    NetworkFaultCount: 0,
                    TagDiffs:
                    [
                        new PlcReplayTagDiff(10, "Torque", "D100", "95", "95", 95.0, 95.0, "Ok", "Ng", true)
                    ],
                    BaselineCurveReasons: [],
                    CandidateCurveReasons: [],
                    BaselineAlarmMessages: [],
                    CandidateAlarmMessages: [],
                    VerdictChanged: true,
                    EvaluationStatus: "Evaluated")
            ],
            Summary: new PlcReplaySummaryMetrics(1, 1, 0, 1, 0, 0, 1, 1.0, 0.0, 1, 0, 1, 1.0, 18.5, 18.5, 3, 0),
            Warnings: [],
            WriteMode: "replay-readonly");

        var html = CollectionReplayReportBuilder.BuildHtml(result);
        var csv = CollectionReplayReportBuilder.BuildCsv(result);

        Assert.Contains("Line1 Capture", html);
        Assert.Contains("replay-readonly", html);
        Assert.Contains("Torque", html);
        Assert.Contains("Torque", csv);
        Assert.Contains("18.5", csv);

        var store = new FilePlcReplayReportStore(_tempDir);
        await store.SaveAsync(new PlcSavedReplayReport("rep-001", "Audit Report", DateTime.UtcNow, result));
        var loaded = await store.LoadAsync("rep-001");
        Assert.NotNull(loaded);
        Assert.Equal("Audit Report", loaded!.ReportName);
        Assert.Single(await store.ListAsync());
    }
}
