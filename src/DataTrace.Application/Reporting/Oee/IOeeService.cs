namespace DataTrace.Application.Reporting.Oee;

public interface IOeeService
{
    Task<OeeReport> GetOeeReportAsync(OeeQuery query, CancellationToken cancellationToken = default);

    Task AdjustDowntimeReasonAsync(
        AdjustDowntimeReasonRequest request,
        string actorUserName,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlannedDowntimeScheduleDto>> ListPlannedDowntimesAsync(
        DateTime from,
        DateTime to,
        int? lineId = null,
        int? stationId = null,
        CancellationToken cancellationToken = default);

    Task<PlannedDowntimeScheduleDto> SavePlannedDowntimeAsync(
        PlannedDowntimeScheduleDto schedule,
        string actorUserName,
        CancellationToken cancellationToken = default);

    Task DeletePlannedDowntimeAsync(
        int id,
        string actorUserName,
        CancellationToken cancellationToken = default);
}
