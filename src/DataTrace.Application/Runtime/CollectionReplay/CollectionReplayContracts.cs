using DataTrace.Application.Configuration;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Runtime.CollectionReplay;

public enum PlcOperationKind
{
    Connect = 0,
    Disconnect = 1,
    ReadWords = 2,
    ReadBit = 3,
    WriteWords = 4
}

public sealed record PlcRecordingOptions
{
    public string Name { get; init; } = "";
    public IReadOnlyList<int> ConnectionIds { get; init; } = [];
    public int MaxDurationMinutes { get; init; } = 30;
    public int MaxOperations { get; init; } = 100_000;
    public bool CaptureSnapshot { get; init; } = true;
}

public sealed record PlcRecordingStatus(
    bool IsRecording,
    string? ActiveSessionId,
    string? SessionName,
    IReadOnlyList<int> ConnectionIds,
    DateTime? StartedAtUtc,
    int OperationCount,
    int TriggerCount,
    int ErrorCount,
    int? RemainingSeconds);

public sealed record PlcRecordedOperation(
    long Sequence,
    long TimestampOffsetMs,
    int ConnectionId,
    PlcOperationKind OperationKind,
    string AddressText,
    int WordCount,
    ushort[]? RawWords,
    bool? BitValue,
    double LatencyMs,
    bool Succeeded,
    string? ExceptionType = null,
    string? ExceptionMessage = null);

public sealed record PlcRecordedTrigger(
    long Sequence,
    long TimestampOffsetMs,
    int ConnectionId,
    int StationId,
    string StationCode,
    string TriggerAddress,
    string PalletCode,
    string SerialNo,
    string RecipeCode,
    long? DeviceEventId,
    IReadOnlyDictionary<string, ushort[]> RawWordsByAddress,
    IReadOnlyDictionary<string, bool> RawBitsByAddress,
    Judgement OriginalJudgement,
    short OriginalResultCode,
    int DurationMs,
    string? ErrorMessage = null);

public sealed record PlcRecordingSession
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public IReadOnlyList<int> PlcConnectionIds { get; init; } = [];
    public DateTime StartedAtUtc { get; init; }
    public DateTime? StoppedAtUtc { get; init; }
    public int ConfigVersion { get; init; }
    public string? ConfigSnapshotJson { get; init; }
    public string StopReason { get; init; } = "";
    public IReadOnlyList<PlcRecordedOperation> Operations { get; init; } = [];
    public IReadOnlyList<PlcRecordedTrigger> Triggers { get; init; } = [];
}

public sealed record PlcRecordingSummary(
    string Id,
    string Name,
    IReadOnlyList<int> PlcConnectionIds,
    DateTime StartedAtUtc,
    DateTime? StoppedAtUtc,
    int ConfigVersion,
    int OperationCount,
    int TriggerCount,
    int ErrorCount,
    string StopReason,
    long FileSizeBytes);

public sealed record PlcSessionReplayRequest
{
    public string RecordingId { get; init; } = "";
    public AppConfigurationSnapshot? BaselineSnapshot { get; init; }
    public AppConfigurationSnapshot? CandidateSnapshot { get; init; }
    public long? CandidateDraftId { get; init; }
    public IReadOnlyList<ConfigurationBacktestOverride>? Overrides { get; init; }
    public bool SimulateLatency { get; init; }
    public bool SimulateFaults { get; init; } = true;
    public int? StationIdFilter { get; init; }
    public bool SaveReport { get; init; }
    public string? ReportName { get; init; }
}

public sealed record PlcReplayTagDiff(
    int TagId,
    string TagName,
    string Address,
    string OldRawValue,
    string NewRawValue,
    double? OldScaledValue,
    double? NewScaledValue,
    string OldVerdict,
    string NewVerdict,
    bool Changed);

public sealed record PlcReplayTriggerResult(
    long Sequence,
    long TriggerOffsetMs,
    int StationId,
    string StationCode,
    string PalletCode,
    string SerialNo,
    string RecipeCode,
    Judgement BaselineJudgement,
    Judgement CandidateJudgement,
    short BaselineResultCode,
    short CandidateResultCode,
    double BaselineDurationMs,
    double CandidateDurationMs,
    double NetworkLatencyMs,
    int NetworkFaultCount,
    IReadOnlyList<PlcReplayTagDiff> TagDiffs,
    IReadOnlyList<string> BaselineCurveReasons,
    IReadOnlyList<string> CandidateCurveReasons,
    IReadOnlyList<string> BaselineAlarmMessages,
    IReadOnlyList<string> CandidateAlarmMessages,
    bool VerdictChanged,
    string EvaluationStatus,
    string? Note = null);

public sealed record PlcReplaySummaryMetrics(
    int TotalTriggers,
    int EvaluatedCount,
    int FaultedCount,
    int BaselinePassCount,
    int BaselineFailCount,
    int CandidatePassCount,
    int CandidateFailCount,
    double BaselinePassRate,
    double CandidatePassRate,
    int NewDefects,
    int FixedDefects,
    int VerdictChangedCount,
    double VerdictChangedRate,
    double AvgLatencyMs,
    double MaxLatencyMs,
    int TotalOperations,
    int NetworkErrorCount);

public sealed record PlcSessionReplayResult(
    string ReportId,
    string RecordingId,
    string RecordingName,
    DateTime ReplayedAtUtc,
    int BaselineVersion,
    int CandidateVersion,
    long? CandidateDraftId,
    bool SimulateLatency,
    bool SimulateFaults,
    IReadOnlyList<PlcReplayTriggerResult> TriggerResults,
    PlcReplaySummaryMetrics Summary,
    IReadOnlyList<string> Warnings,
    string WriteMode = "replay-readonly")
{
    public bool IsReadOnly => string.Equals(WriteMode, "replay-readonly", StringComparison.OrdinalIgnoreCase);
}

public sealed record PlcReplayReportSummary(
    string ReportId,
    string ReportName,
    string RecordingId,
    string RecordingName,
    DateTime ReplayedAtUtc,
    int BaselineVersion,
    int CandidateVersion,
    int TotalTriggers,
    int VerdictChangedCount,
    int NetworkErrorCount,
    long FileSizeBytes);

public sealed record PlcSavedReplayReport(
    string ReportId,
    string ReportName,
    DateTime SavedAtUtc,
    PlcSessionReplayResult Result);

public interface IPlcRecordingStore
{
    Task SaveAsync(PlcRecordingSession session, CancellationToken cancellationToken = default);
    Task<PlcRecordingSession?> LoadAsync(string recordingId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlcRecordingSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string recordingId, CancellationToken cancellationToken = default);
}

public interface IPlcReplayReportStore
{
    Task SaveAsync(PlcSavedReplayReport report, CancellationToken cancellationToken = default);
    Task<PlcSavedReplayReport?> LoadAsync(string reportId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlcReplayReportSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string reportId, CancellationToken cancellationToken = default);
}

public interface IPlcRecordingController
{
    PlcRecordingStatus GetStatus();
    Task<PlcRecordingStatus> StartAsync(PlcRecordingOptions options, CancellationToken cancellationToken = default);
    Task<PlcRecordingSession?> StopAsync(string reason = "手动停止", CancellationToken cancellationToken = default);
}

public interface ICollectionSessionReplayService
{
    Task<PlcSessionReplayResult> ReplayAsync(
        PlcSessionReplayRequest request,
        CancellationToken cancellationToken = default);
}
