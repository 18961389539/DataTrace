namespace DataTrace.Domain.Operations;

/// <summary>日志队列里的一条：短小、只留现场决策需要的字段，避免队列本身吃内存。</summary>
public sealed record LogQueueEntry(
    DateTime At,
    string Level,
    string Message,
    string? Source = null)
{
    public string DisplayInfo => string.IsNullOrEmpty(Source) ? Message : $"{Source}: {Message}";
}

/// <summary>
/// 有界日志队列（改进项 5 / 审计 Q12 的「日志队列」落点）。
/// </summary>
/// <remarks>
/// 行为与其它五类队列同一条口径：容量固定，满则拒收新条并累计拒收数，
/// 保留最老条的时刻与摘要（即使它已被挤出），积压原因可写可查，内存不随时间增长。
/// 刻意不做「无限缓冲再落盘」—— 日志队列的价值是「刚发生的事还在眼前」，
/// 不是把过去三天都堆在内存里等一个更慢的写入方。
/// 环形缓冲：满了挤掉最旧的，但挤出前把「最老任务信息」留在守卫上。
/// </remarks>
public sealed class BoundedLogQueue
{
    private readonly object _gate = new();
    private readonly LogQueueEntry?[] _ring;
    private readonly QueueCapacityGuard _guard;
    private int _head;
    private int _count;

    public BoundedLogQueue(string key, string displayName, int capacity, int? warnThreshold = null)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "日志队列容量须大于 0");
        _ring = new LogQueueEntry[capacity];
        _guard = new QueueCapacityGuard(key, displayName, capacity, warnThreshold);
    }

    public QueueCapacityGuard Guard => _guard;

    public int Capacity => _ring.Length;

    /// <summary>当前条数。</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _count;
        }
    }

    /// <summary>
    /// 写入一条。满时挤出最旧的一条（并把它的信息留在守卫上）再写入新的 ——
    /// 日志队列保新弃旧，但「最老任务信息」不丢，诊断页仍能回答「最老那笔是什么时候」。
    /// 饱和后仍允许写入（否则故障现场最重要的一条恰恰进不来）；「暂停新任务」由
    /// 调用方通过 <see cref="QueueCapacityGuard.TryAdmit"/> 决定要不要继续产生新工作。
    /// </summary>
    public void Enqueue(DateTime at, string level, string message, string? source = null)
    {
        var entry = new LogQueueEntry(at, level, message, source);
        lock (_gate)
        {
            if (_count == _ring.Length)
            {
                // 挤出最旧：把它的身份留到守卫上，诊断页仍能看到「最老那笔」。
                var oldest = _ring[_head];
                _guard.ReportRejected(oldest?.At, oldest?.DisplayInfo);
                _head = (_head + 1) % _ring.Length;
                _count--;
            }

            _ring[(_head + _count) % _ring.Length] = entry;
            _count++;
            _guard.OnEnqueued(entry.At, entry.DisplayInfo);
            _guard.ReportDepth(_count);
            // 日志队列自己的积压原因：写入方持续快于保留窗口。
            if (_guard.Pressure == QueuePressureLevel.Saturated)
            {
                _guard.SetBacklogReason("日志产生速率超过保留窗口，最旧条目被挤出");
            }
        }
    }

    /// <summary>从最旧到最新的一份快照（拷贝，调用方改不影响队列）。</summary>
    public IReadOnlyList<LogQueueEntry> Snapshot()
    {
        lock (_gate)
        {
            var result = new List<LogQueueEntry>(_count);
            for (var i = 0; i < _count; i++)
            {
                var entry = _ring[(_head + i) % _ring.Length];
                if (entry is not null) result.Add(entry);
            }

            return result;
        }
    }

    /// <summary>清空并重置守卫上的最老任务信息（压力回落后才允许清）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_ring);
            _head = 0;
            _count = 0;
            _guard.ReportDepth(0);
            _guard.ResetOldestIfIdle();
        }
    }
}
