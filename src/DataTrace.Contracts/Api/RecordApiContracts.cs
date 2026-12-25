namespace DataTrace.Contracts.Api;

[ContractVersion(ContractVersions.V1)]
public sealed record RecordTagValueApiDto(
    int TagId,
    string Name,
    string? Unit,
    double? Value,
    string? Text,
    bool OutOfLimit,
    bool Warning,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit);

[ContractVersion(ContractVersions.V1)]
public sealed record RecordCurveSummaryApiDto(
    string Code,
    string Name,
    int PointCount,
    long FileSize);

[ContractVersion(ContractVersions.V1)]
public sealed record CollectRecordApiDto(
    string MonthKey,
    long Id,
    long SessionId,
    string SerialNo,
    string PalletCode,
    int StationId,
    string StationCode,
    DateTimeOffset TriggerTime,
    DateTimeOffset CompleteTime,
    int DurationMs,
    short ResultCode,
    string Judgement,
    string RecipeCode,
    string? ErrorMessage,
    string? PlcEndpoint = null,
    string? DiagnosticsRaw = null,
    string? OperatorNotes = null,
    string? SourceIp = null,
    IReadOnlyList<RecordTagValueApiDto>? TagValues = null,
    IReadOnlyList<RecordCurveSummaryApiDto>? Curves = null);

[ContractVersion(ContractVersions.V1)]
public sealed record PalletSessionApiDto(
    string MonthKey,
    long Id,
    string SerialNo,
    string PalletCode,
    DateTimeOffset StartTime,
    DateTimeOffset? EndTime,
    string Status,
    string Judgement,
    string? FirstNgStationCode,
    DateTimeOffset? FirstNgAt,
    short? FirstNgResultCode,
    string? FirstNgReason,
    string RecipeCode,
    int RecordCount);
