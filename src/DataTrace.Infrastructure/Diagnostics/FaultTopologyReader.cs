using DataTrace.Application.Diagnostics;
using DataTrace.Application.Configuration;

namespace DataTrace.Infrastructure.Diagnostics;

/// <summary>
/// 基于配置库的诊断拓扑读取口。
/// </summary>
/// <remarks>
/// 只读工站与 PLC 连接，不碰修订链与审核流程 —— 诊断助手没有理由碰那些。
/// </remarks>
public sealed class FaultTopologyReader : IFaultTopologyReader
{
    private readonly IConfigRepository _config;

    public FaultTopologyReader(IConfigRepository config) => _config = config;

    public async Task<IReadOnlyList<StationTopology>> GetEnabledStationsAsync(CancellationToken cancellationToken = default)
    {
        var stations = await _config.GetStationsAsync(cancellationToken).ConfigureAwait(false);
        return stations
            .Where(station => station.Enabled)
            .OrderBy(station => station.Sequence)
            .Select(station => new StationTopology(
                station.Id,
                station.Code,
                station.Name,
                station.PlcConnectionId,
                station.Enabled))
            .ToList();
    }

    public async Task<string?> GetPlcNameAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        var connections = await _config.GetPlcConnectionsAsync(cancellationToken).ConfigureAwait(false);
        return connections.FirstOrDefault(connection => connection.Id == plcConnectionId)?.Name;
    }

    public async Task<MesOutboxCounts> GetMesOutboxCountsAsync(CancellationToken cancellationToken = default)
    {
        var status = await _config.GetMesOutboxStatusAsync(cancellationToken).ConfigureAwait(false);
        return new MesOutboxCounts(
            status.PendingCount,
            status.RetryWaitingCount,
            status.DeadLetterCount,
            status.BookedCount);
    }
}
