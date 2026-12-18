using System.Collections.Concurrent;

namespace DataTrace.Domain.Operations;

/// <summary>队列压力档位：达到阈值后的行为由 <see cref="QueueCapacityGuard"/> 统一判定。</summary>
public enum QueuePressureLevel
{
    /// <summary>低于预警线，正常接收。</summary>
    Normal = 0,

    /// <summary>达到预警线：继续接收但开始提示积压原因。</summary>
    Warn = 1,

    /// <summary>达到饱和线：暂停接收新任务，保留最老任务信息，等待消费跟上。</summary>
    Saturated = 2
}

/// <summary>六类受容量保护的队列的稳定键与显示名。页面与报警按 Key 去重。</summary>
public static class QueueCapacityKeys
{
    public const string PlcRead = "plc-read";
    public const string CollectTask = "collect-task";
    public const string Spool = "spool";
    public const string MesOutbox = "mes-outbox";
    public const string RealtimeEvent = "realtime-event";
    public const string Log = "log";

    public static IReadOnlyList<string> All { get; } =
        [PlcRead, CollectTask, Spool, MesOutbox, RealtimeEvent, Log];
}

/// <summary>
/// 一个队列的容量快照：诊断页与报警共用同一份口径。
/// </summary>
/// <param name="Key">稳定键，见 <see cref="QueueCapacityKeys"/>。</param>
/// <param name="DisplayName">页面显示名。</param>
/// <param name="Depth">当前深度（条数或字节数，与 <paramref name="Capacity"/> 同口径）。</param>
/// <param name="Capacity">容量上限。</param>
/// <param name="WarnThreshold">预警阈值（>= 它进入 Warn）。</param>
/// <param name="Pressure">压力档位。</param>
/// <param name="IntakePaused">是否已暂停接收新任务。</param>
/// <param name="OldestAt">最老任务的进入时刻（保留信息，即使任务已被挤出）。</param>
/// <param name="OldestInfo">最老任务的可读信息（序列号 / 文件名 / 请求类型等）。</param>
/// <param name="BacklogReason">积压原因（谁堵住了消费、为什么涨）。</param>
/// <param name="RejectedCount">因容量被拒收或被挤出的累计条数。</param>
/// <param name="SaturatedSince">进入饱和的时刻；离开饱和后清空。</param>
public sealed record QueueCapacitySnapshot(
    string Key,
    string DisplayName,
    long Depth,
    long Capacity,
    long WarnThreshold,
    QueuePressureLevel Pressure,
    bool IntakePaused,
    DateTime? OldestAt,
    string? OldestInfo,
    string? BacklogReason,
    long RejectedCount,
    DateTime? SaturatedSince)
{
    public double FillRatio => Capacity <= 0 ? 0 : Math.Min(1.0, (double)Depth / Capacity);
}

/// <summary>
/// 单个队列的容量保护与背压判定。线程安全。
/// </summary>
/// <remarks>
/// 统一语义（审计 Q12 / 改进项 5）：
/// 达到阈值后「暂停新任务 + 触发报警 + 保留最老任务信息 + 显示积压原因 + 内存有界」。
/// 队列本体只负责如实上报深度/最老任务/拒收，是否放行由 <see cref="TryAdmit"/> 判定；
/// 「保留最老任务信息」刻意与任务本体的存留解耦 —— 任务可以被挤出或拒绝，
/// 但它的时刻与标识留到压力回落，事后能回答「最老那笔是什么时候进来的」。
/// </remarks>
public sealed class QueueCapacityGuard
{
    private readonly object _gate = new();
    private long _depth;
    private long _rejected;
    private DateTime? _oldestAt;
    private string? _oldestInfo;
    private string? _backlogReason;
    private DateTime? _saturatedSince;
    private readonly long _capacity;
    private readonly long _warnThreshold;

    public QueueCapacityGuard(string key, string displayName, long capacity, long? warnThreshold = null)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("队列键不能为空", nameof(key));
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "容量须大于 0");
        Key = key;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? key : displayName;
        _capacity = capacity;
        // 默认 80% 预警：留出从「提示」到「暂停」的反应窗口。
        _warnThreshold = warnThreshold ?? Math.Max(1, capacity - capacity / 5);
        if (_warnThreshold <= 0 || _warnThreshold > capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(warnThreshold), warnThreshold, "预警阈值须在 (0, 容量] 内");
        }
    }

    public string Key { get; }

    public string DisplayName { get; }

    public long Capacity => _capacity;

    public long WarnThreshold => _warnThreshold;

    /// <summary>当前压力档位。</summary>
    public QueuePressureLevel Pressure
    {
        get
        {
            lock (_gate)
            {
                return PressureOf(_depth);
            }
        }
    }

    /// <summary>是否已暂停接收新任务（饱和即暂停）。</summary>
    public bool IntakePaused => Pressure == QueuePressureLevel.Saturated;

    /// <summary>当前深度（条数或字节，与容量同口径）。</summary>
    public long CurrentDepth
    {
        get
        {
            lock (_gate)
            {
                return _depth;
            }
        }
    }

    /// <summary>
    /// 尝试放行一项新任务。饱和时返回 false —— 调用方应停止调度新任务，而不是硬塞。
    /// </summary>
    public bool TryAdmit() => !IntakePaused;

    /// <summary>上报当前深度（条数或字节数，与容量同口径）。消费方负责采样后写入。</summary>
    public void ReportDepth(long depth)
    {
        if (depth < 0) depth = 0;
        lock (_gate)
        {
            _depth = depth;
            if (PressureOf(depth) != QueuePressureLevel.Saturated)
            {
                _saturatedSince = null;
            }
            else if (_saturatedSince is null)
            {
                _saturatedSince = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// 记一笔新进入的任务（时刻 + 可读标识），用于「保留最老任务信息」。
    /// 已有更老记录时不会覆盖。
    /// </summary>
    public void OnEnqueued(DateTime at, string? info)
    {
        lock (_gate)
        {
            if (_oldestAt is null || at < _oldestAt.Value)
            {
                _oldestAt = at;
                _oldestInfo = info;
            }
        }
    }

    /// <summary>
    /// 记一次拒收 / 挤出。最老任务信息刻意不清除 —— 即使队列清空也要能回答「最老那笔是什么」。
    /// </summary>
    public void ReportRejected(DateTime? eventAt = null, string? info = null)
    {
        lock (_gate)
        {
            _rejected++;
            if (eventAt is { } at && (_oldestAt is null || at < _oldestAt.Value))
            {
                _oldestAt = at;
                _oldestInfo = info ?? _oldestInfo;
            }
        }
    }

    /// <summary>写入积压原因（谁堵住了消费）。null 表示原因已消失。</summary>
    public void SetBacklogReason(string? reason)
    {
        lock (_gate)
        {
            _backlogReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        }
    }

    /// <summary>
    /// 压力完全回落后调用：清空最老任务信息，开始记录新一轮。
    /// 饱和期间不清，保证「暂停新任务」的全过程都还能看到最老那笔。
    /// </summary>
    public void ResetOldestIfIdle()
    {
        lock (_gate)
        {
            if (_depth == 0)
            {
                _oldestAt = null;
                _oldestInfo = null;
                _backlogReason = null;
                _saturatedSince = null;
            }
        }
    }

    public QueueCapacitySnapshot Snapshot()
    {
        lock (_gate)
        {
            return new QueueCapacitySnapshot(
                Key,
                DisplayName,
                _depth,
                _capacity,
                _warnThreshold,
                PressureOf(_depth),
                PressureOf(_depth) == QueuePressureLevel.Saturated,
                _oldestAt,
                _oldestInfo,
                _backlogReason,
                _rejected,
                _saturatedSince);
        }
    }

    private QueuePressureLevel PressureOf(long depth)
    {
        if (depth >= _capacity) return QueuePressureLevel.Saturated;
        if (depth >= _warnThreshold) return QueuePressureLevel.Warn;
        return QueuePressureLevel.Normal;
    }
}

/// <summary>
/// 六类队列的容量登记表。单例挂在 DI 上，队列侧写入、诊断页与报警侧读取。
/// </summary>
public sealed class QueueCapacityRegistry
{
    private readonly ConcurrentDictionary<string, QueueCapacityGuard> _guards = new(StringComparer.Ordinal);

    /// <summary>取或建一个队列的守卫。同键重复登记返回已有实例（幂等）。</summary>
    public QueueCapacityGuard GetOrAdd(string key, string displayName, long capacity, long? warnThreshold = null)
        => _guards.GetOrAdd(key, _ => new QueueCapacityGuard(key, displayName, capacity, warnThreshold));

    /// <summary>登记一个已创建的守卫。同键后写覆盖（调用方保证一个键只有一个生产者）。</summary>
    public void Register(QueueCapacityGuard guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        _guards[guard.Key] = guard;
    }

    public bool TryGet(string key, out QueueCapacityGuard guard)
        => _guards.TryGetValue(key, out guard!);

    /// <summary>全部队列的容量快照，按稳定键排序，供诊断页与报警共用。</summary>
    public IReadOnlyList<QueueCapacitySnapshot> Snapshot()
        => _guards.Values.Select(g => g.Snapshot()).OrderBy(s => s.Key, StringComparer.Ordinal).ToList();

    /// <summary>已达饱和（暂停接收）的队列快照。</summary>
    public IReadOnlyList<QueueCapacitySnapshot> Saturated()
        => Snapshot().Where(s => s.Pressure == QueuePressureLevel.Saturated).ToList();
}
