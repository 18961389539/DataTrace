using System.Collections.Concurrent;

namespace DataTrace.Plc.Diagnostics;

/// <summary>单台 PLC 连接重试与断线/重连次数统计。</summary>
public sealed record PlcRetrySnapshot(
    int PlcConnectionId,
    int RetryCount,
    int DisconnectCount,
    int ReconnectCount,
    DateTime? LastRetryAt);

public sealed class PlcConnectionRetryTracker
{
    private sealed class Counter
    {
        public int RetryCount;
        public int DisconnectCount;
        public int ReconnectCount;
        public DateTime? LastRetryAt;
    }

    private readonly ConcurrentDictionary<int, Counter> _counters = new();

    public void RecordRetry(int plcConnectionId, DateTime at)
    {
        var c = _counters.GetOrAdd(plcConnectionId, _ => new Counter());
        lock (c)
        {
            c.RetryCount++;
            c.LastRetryAt = at;
        }
    }

    public void RecordDisconnect(int plcConnectionId)
    {
        var c = _counters.GetOrAdd(plcConnectionId, _ => new Counter());
        lock (c)
        {
            c.DisconnectCount++;
        }
    }

    public void RecordReconnect(int plcConnectionId)
    {
        var c = _counters.GetOrAdd(plcConnectionId, _ => new Counter());
        lock (c)
        {
            c.ReconnectCount++;
        }
    }

    public PlcRetrySnapshot Get(int plcConnectionId)
    {
        if (!_counters.TryGetValue(plcConnectionId, out var c))
        {
            return new PlcRetrySnapshot(plcConnectionId, 0, 0, 0, null);
        }

        lock (c)
        {
            return new PlcRetrySnapshot(plcConnectionId, c.RetryCount, c.DisconnectCount, c.ReconnectCount, c.LastRetryAt);
        }
    }
}
