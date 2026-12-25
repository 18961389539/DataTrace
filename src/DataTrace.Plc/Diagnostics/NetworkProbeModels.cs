namespace DataTrace.Plc.Diagnostics;

/// <summary>单次网络探测样本（ICMP Ping + TCP 握手 RTT），独立于 PLC 读写队列。</summary>
public sealed record NetworkProbeSample(
    DateTime At,
    bool PingOk,
    double? PingRttMs,
    bool TcpOk,
    double? TcpRttMs,
    string? Error = null);

/// <summary>单台 PLC 的网络探测滑动窗口汇总。</summary>
public sealed record PlcNetworkWindowSummary(
    int SampleCount,
    int PingSuccessCount,
    int PingFailureCount,
    double PacketLossRate,
    double? LastPingMs,
    double? AvgPingMs,
    double? P95PingMs,
    double? BaselinePingP95Ms,
    double? LastTcpMs,
    double? AvgTcpMs,
    double? P95TcpMs,
    double? BaselineTcpP95Ms,
    int TcpFailureCount,
    DateTime? LastProbeAt,
    string? LastError)
{
    public static PlcNetworkWindowSummary Empty { get; } = new(
        0, 0, 0, 0, null, null, null, null, null, null, null, null, 0, null, null);
}

/// <summary>线程安全的网络探测环形窗口，计算丢包率、P95 与基线对比。</summary>
public sealed class NetworkProbeWindow
{
    private readonly object _gate = new();
    private readonly Queue<NetworkProbeSample> _samples;
    private readonly int _capacity;

    public NetworkProbeWindow(int capacity = 120)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "探测窗口容量须大于 0");
        }

        _capacity = capacity;
        _samples = new Queue<NetworkProbeSample>(capacity);
    }

    public void Record(NetworkProbeSample sample)
    {
        lock (_gate)
        {
            _samples.Enqueue(sample);
            while (_samples.Count > _capacity)
            {
                _samples.Dequeue();
            }
        }
    }

    public PlcNetworkWindowSummary Summarize()
    {
        NetworkProbeSample[] snapshot;
        lock (_gate)
        {
            if (_samples.Count == 0)
            {
                return PlcNetworkWindowSummary.Empty;
            }

            snapshot = _samples.ToArray();
        }

        var pingSuccess = 0;
        var pingFailure = 0;
        var tcpFailure = 0;
        var pingRtts = new List<double>(snapshot.Length);
        var tcpRtts = new List<double>(snapshot.Length);

        foreach (var s in snapshot)
        {
            if (s.PingOk && s.PingRttMs is { } p)
            {
                pingSuccess++;
                pingRtts.Add(p);
            }
            else
            {
                pingFailure++;
            }

            if (s.TcpOk && s.TcpRttMs is { } t)
            {
                tcpRtts.Add(t);
            }
            else
            {
                tcpFailure++;
            }
        }

        var last = snapshot[^1];
        var total = snapshot.Length;
        var packetLoss = total == 0 ? 0 : (double)pingFailure / total;

        var (recentPingP95, basePingP95) = SplitBaselineAndRecentP95(pingRtts);
        var (recentTcpP95, baseTcpP95) = SplitBaselineAndRecentP95(tcpRtts);

        return new PlcNetworkWindowSummary(
            total,
            pingSuccess,
            pingFailure,
            packetLoss,
            last.PingRttMs,
            pingRtts.Count > 0 ? pingRtts.Average() : null,
            pingRtts.Count > 0 ? Percentile(pingRtts, 0.95) : null,
            basePingP95,
            last.TcpRttMs,
            tcpRtts.Count > 0 ? tcpRtts.Average() : null,
            tcpRtts.Count > 0 ? Percentile(tcpRtts, 0.95) : null,
            baseTcpP95,
            tcpFailure,
            last.At,
            last.Error);
    }

    private static (double? RecentP95, double? BaselineP95) SplitBaselineAndRecentP95(List<double> values)
    {
        if (values.Count < 4)
        {
            return (values.Count > 0 ? Percentile(values, 0.95) : null, null);
        }

        var split = values.Count / 2;
        var baseline = values.Take(split).ToList();
        var recent = values.Skip(split).ToList();
        return (Percentile(recent, 0.95), Percentile(baseline, 0.95));
    }

    internal static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(x => x).ToArray();
        var index = (int)Math.Ceiling(p * sorted.Length) - 1;
        index = Math.Clamp(index, 0, sorted.Length - 1);
        return sorted[index];
    }
}
