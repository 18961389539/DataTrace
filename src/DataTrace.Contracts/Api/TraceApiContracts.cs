namespace DataTrace.Contracts.Api;

[ContractVersion(ContractVersions.V1)]
public sealed record TraceStationStatusApiDto(
    int StationId,
    string Code,
    string Name,
    int Sequence,
    string Status,
    int VisitCount,
    string Description);

[ContractVersion(ContractVersions.V1)]
public sealed record TraceAnomalyApiDto(
    string Kind,
    string StationCode,
    string StationName,
    string Description,
    string? MonthKey,
    long? SessionId);

[ContractVersion(ContractVersions.V1)]
public sealed record TraceSessionRouteApiDto(
    string? MonthKey,
    long? SessionId,
    string RouteSourceText,
    bool RouteConfirmed,
    IReadOnlyList<TraceStationStatusApiDto> Stations,
    IReadOnlyList<TraceAnomalyApiDto> Anomalies);

[ContractVersion(ContractVersions.V1)]
public sealed record ProductTraceSummaryApiDto(
    string SerialNo,
    string RecipeCode,
    string RecipeName,
    string WorkOrderCode,
    string WorkOrderModel,
    IReadOnlyList<string> PalletCodes,
    DateTimeOffset? StartTime,
    DateTimeOffset? EndTime,
    int SessionCount,
    int RecordCount,
    string StatusText,
    string FirstPassJudgement,
    string FinalJudgement,
    int ReworkCount,
    int RetestCount,
    IReadOnlyList<string> ReworkReasons,
    IReadOnlyList<TraceSessionRouteApiDto> Routes,
    IReadOnlyList<CollectRecordApiDto> Records,
    string? DiagnosticsRaw = null);
