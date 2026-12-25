namespace DataTrace.Application.Mes;

/// <summary>
/// 线程安全的 MES 接口延迟与结果采样器：记录每个接口（Endpoint + InterfaceVersion）的
/// 请求延迟分布（平均延迟与 P95）供对账面板与健康监控展示。
/// </summary>
public interface IMesInterfaceMetricsTracker
{
    void Record(string? endpoint, string? interfaceVersion, double latencyMs, bool succeeded);
    (double AvgMs, double P95Ms) GetLatency(string? endpoint, string? interfaceVersion);
}

public sealed class MesInterfaceMetricsTracker : IMesInterfaceMetricsTracker
{
    private const int MaxSamplesPerInterface = 200;
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<double>> _latencies = new(StringComparer.OrdinalIgnoreCase);

    public void Record(string? endpoint, string? interfaceVersion, double latencyMs, bool succeeded)
    {
        var key = BuildKey(endpoint, interfaceVersion);
        var clamped = Math.Max(0, latencyMs);
        lock (_gate)
        {
            if (!_latencies.TryGetValue(key, out var queue))
            {
                queue = new Queue<double>();
                _latencies[key] = queue;
            }

            if (queue.Count >= MaxSamplesPerInterface)
            {
                queue.Dequeue();
            }

            queue.Enqueue(clamped);
        }
    }

    public (double AvgMs, double P95Ms) GetLatency(string? endpoint, string? interfaceVersion)
    {
        var key = BuildKey(endpoint, interfaceVersion);
        lock (_gate)
        {
            if (!_latencies.TryGetValue(key, out var queue) || queue.Count == 0)
            {
                return (0, 0);
            }

            var sorted = queue.OrderBy(x => x).ToList();
            var avg = sorted.Average();
            var p95Index = (int)Math.Ceiling(sorted.Count * 0.95) - 1;
            p95Index = Math.Clamp(p95Index, 0, sorted.Count - 1);
            return (Math.Round(avg, 1), Math.Round(sorted[p95Index], 1));
        }
    }

    private static string BuildKey(string? endpoint, string? interfaceVersion)
        => $"{(string.IsNullOrWhiteSpace(endpoint) ? "default" : endpoint.Trim())}|{(string.IsNullOrWhiteSpace(interfaceVersion) ? MesContractVersions.InterfaceVersion : interfaceVersion.Trim())}";
}
