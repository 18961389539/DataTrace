namespace DataTrace.Plc.Queue;

/// <summary>单个请求从入队到完成的完整时间线，用追踪 ID 贯穿日志与遥测。</summary>
public sealed record PlcRequestTelemetry(
    string RequestId,
    string TraceId,
    string Op,
    PlcQueuePriority Priority,
    long QueueMs,
    long IoMs,
    bool Ok,
    string? Error,
    DateTime At);

/// <summary>队列聚合统计：排队与 IO 分开，才能判断瓶颈在队列还是在 PLC。</summary>
public sealed record PlcQueueStats(
    int Total,
    int Failures,
    double AvgQueueMs,
    double AvgIoMs,
    long MaxIoMs,
    IReadOnlyDictionary<PlcQueuePriority, int> ByPriority);

/// <summary>环形请求级遥测，容量固定且线程安全。</summary>
public sealed class PlcQueueTelemetryLog
{
    private readonly object _gate = new();
    private readonly Queue<PlcRequestTelemetry> _entries;
    private readonly int[] _byPriority = new int[3];
    private int _total;
    private int _failures;
    private long _sumQueueMs;
    private long _sumIoMs;
    private long _maxIoMs;

    public PlcQueueTelemetryLog(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "遥测容量须大于 0");
        }

        _entries = new Queue<PlcRequestTelemetry>(capacity);
        Capacity = capacity;
    }

    public int Capacity { get; }

    public void Record(PlcRequestTelemetry entry)
    {
        lock (_gate)
        {
            _total++;
            if (!entry.Ok)
            {
                _failures++;
            }

            _sumQueueMs += entry.QueueMs;
            _sumIoMs += entry.IoMs;
            _maxIoMs = Math.Max(_maxIoMs, entry.IoMs);
            _byPriority[(int)entry.Priority]++;

            _entries.Enqueue(entry);
            while (_entries.Count > Capacity)
            {
                _entries.Dequeue();
            }
        }
    }

    public IReadOnlyList<PlcRequestTelemetry> Recent()
    {
        lock (_gate)
        {
            return _entries.Reverse().ToArray();
        }
    }

    public PlcQueueStats Stats()
    {
        lock (_gate)
        {
            return new PlcQueueStats(
                _total,
                _failures,
                _total == 0 ? 0 : (double)_sumQueueMs / _total,
                _total == 0 ? 0 : (double)_sumIoMs / _total,
                _maxIoMs,
                new Dictionary<PlcQueuePriority, int>
                {
                    [PlcQueuePriority.Low] = _byPriority[(int)PlcQueuePriority.Low],
                    [PlcQueuePriority.Normal] = _byPriority[(int)PlcQueuePriority.Normal],
                    [PlcQueuePriority.High] = _byPriority[(int)PlcQueuePriority.High]
                });
        }
    }
}
