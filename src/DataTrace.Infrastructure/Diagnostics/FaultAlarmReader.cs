using DataTrace.Application.Alarms;
using DataTrace.Application.Diagnostics;

namespace DataTrace.Infrastructure.Diagnostics;

/// <summary>
/// 基于报警仓储的诊断读取口。
/// </summary>
/// <remarks>
/// 未关闭与近期关闭的报警一起看：刚恢复但还没人关闭的报警，仍然是现场正在处理的线索，
/// 只看未关闭会漏掉"已经恢复、但问题还没收尾"的情况。
/// </remarks>
public sealed class FaultAlarmReader : IFaultAlarmReader
{
    private readonly IAlarmIncidents _incidents;

    public FaultAlarmReader(IAlarmIncidents incidents) => _incidents = incidents;

    public async Task<IReadOnlyList<FaultAlarmEvidence>> GetStationAlarmsAsync(
        int stationId,
        CancellationToken cancellationToken = default)
    {
        var attention = await _incidents.ListAttentionAsync(cancellationToken).ConfigureAwait(false);
        var recentClosed = await _incidents.ListRecentClosedAsync(20, cancellationToken).ConfigureAwait(false);

        return attention
            .Concat(recentClosed)
            .Where(item => item.StationId == stationId)
            .Select(item => new FaultAlarmEvidence(
                ((LineAlarmKind)item.Kind).ToString(),
                item.Message,
                item.RaisedAt))
            .ToList();
    }
}
