using DataTrace.Application.Realtime;
using DataTrace.Application.Diagnostics;

namespace DataTrace.Infrastructure.Realtime;

/// <summary>
/// 未接入采集器时的无操作诊断实现：只保证依赖可解析，不伪造任何运行指标。
/// </summary>
internal sealed class NullCollectorDiagnostics : ICollectorDiagnostics
{
    public IReadOnlyList<StationLatencyView> RecentStationLatencies => [];

    public IReadOnlyList<ActiveCollectionView> ActiveCollections => [];

    public IReadOnlyList<ActiveCollectionView> OverdueCollections => [];

    public int CollectionMaxAgeSeconds => 0;

    public IReadOnlyList<PlcTrafficView> PlcTraffic => [];

    public CollectorLoopView Loop => CollectorLoopView.Empty(0);

    public RuntimeMetricSnapshot Metrics => RuntimeMetricSnapshot.Empty;

    public void BeginCollection(string stationCode, DateTime startedAt)
    {
    }

    public void EndCollection(string stationCode)
    {
    }

    public void RecordPlcReadMs(double milliseconds)
    {
    }

    public void RecordDbWriteMs(double milliseconds)
    {
    }

    public PlcReadLatencyTrend GetPlcReadTrend(int plcConnectionId, int windowMinutes)
        => PlcReadLatencyTrend.Empty;

    public void RecordMesSendMs(double milliseconds)
    {
    }

    public void RecordCollectOutcome(bool succeeded)
    {
    }

    public void RecordAlarmRecovery(TimeSpan duration)
    {
    }

    public void SetBackfillBacklog(int count)
    {
    }

    public void PublishPlcTraffic(PlcTrafficView traffic)
    {
    }

    public void PublishLoopTick(CollectorLoopTick tick)
    {
    }

    public void ForgetPlc(int plcConnectionId)
    {
    }
}
