using DataTrace.Domain.Entities;

namespace DataTrace.Application.Runtime;

public interface ILineRecordStore
{
    Task ObserveParameterAsync(
        int stationId,
        string stationCode,
        int tagId,
        string tagName,
        string address,
        string value,
        DateTime observedAt,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PlcParameterChange>> ListParameterChangesAsync(
        int take = 200,
        CancellationToken cancellationToken = default);

    Task ObserveDeviceStateAsync(
        int stationId,
        string stationCode,
        bool alarming,
        string reason,
        DateTime observedAt,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StationAlarmEpisode>> ListAlarmEpisodesAsync(
        int take = 200,
        CancellationToken cancellationToken = default);

    Task RecordNgHitsAsync(
        int stationId,
        string stationCode,
        IReadOnlyList<DataTrace.Domain.StationNgStatistics.NgHit> hits,
        DateTime occurredAt,
        string? palletCode,
        string? serialNo,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StationNgCounter>> ListNgCountersAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StationNgEvent>> ListNgEventsAsync(
        int take = 200,
        CancellationToken cancellationToken = default);
}
