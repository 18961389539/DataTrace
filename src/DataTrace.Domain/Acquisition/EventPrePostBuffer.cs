namespace DataTrace.Domain.Acquisition;

/// <summary>事件触发时的上下文快照：报警、曲线、设备状态、产品信息。</summary>
public sealed record EventTriggerContext(
    string Reason,
    string? ProductCode = null,
    string? RecipeModel = null,
    IReadOnlyList<AcquisitionAlarmSnapshot>? Alarms = null,
    IReadOnlyList<AcquisitionCurveSnapshot>? Curves = null,
    IReadOnlyDictionary<string, string>? DeviceState = null,
    IReadOnlyDictionary<string, string>? Metadata = null,
    DateTime? OccurredAt = null);

/// <summary>
/// 事件前后数据记录环形缓存：持续保留最近 PreSeconds 的采样，事件触发后继续收集 PostSeconds，
/// 到期后生成一条包含事件前后样本、曲线、报警、设备状态与产品/型号信息的采集记录。
/// 不依赖后台线程，全部时间由调用方传入，便于确定性测试。
/// </summary>
public sealed class EventPrePostBuffer
{
    private sealed class ActiveEvent
    {
        public required DateTime TriggeredAt { get; init; }
        public required DateTime Deadline { get; init; }
        public required EventTriggerContext Context { get; init; }
        public required List<AcquisitionSample> PreSamples { get; init; }
        public List<AcquisitionSample> PostSamples { get; } = [];
    }

    private readonly object _gate = new();
    private readonly List<AcquisitionSample> _ring = [];
    private readonly List<AcquisitionCaptureRecord> _completed = [];
    private readonly int _preSeconds;
    private readonly int _postSeconds;
    private readonly TimeSpan _retainWindow;
    private readonly int _maxPoints;
    private ActiveEvent? _active;

    public EventPrePostBuffer(int preSeconds, int postSeconds, int sampleIntervalMs = 200, int? maxPoints = null)
    {
        _preSeconds = Math.Clamp(preSeconds, 0, 300);
        _postSeconds = Math.Clamp(postSeconds, 0, 300);
        var interval = Math.Max(1, sampleIntervalMs);
        var grace = TimeSpan.FromMilliseconds(Math.Max(1000, interval * 2));
        _retainWindow = TimeSpan.FromSeconds(_preSeconds) + grace;
        var estimated = (int)Math.Ceiling(_preSeconds * 1000d / interval) + 2;
        _maxPoints = Math.Max(4, maxPoints ?? Math.Max(10, estimated * 2));
    }

    public int PreSeconds => _preSeconds;
    public int PostSeconds => _postSeconds;

    public bool HasActiveEvent
    {
        get
        {
            lock (_gate)
            {
                return _active is not null;
            }
        }
    }

    public DateTime? ActiveTriggeredAt
    {
        get
        {
            lock (_gate)
            {
                return _active?.TriggeredAt;
            }
        }
    }

    public int BufferedCount
    {
        get
        {
            lock (_gate)
            {
                return _ring.Count;
            }
        }
    }

    public IReadOnlyList<AcquisitionSample> BufferedSamples
    {
        get
        {
            lock (_gate)
            {
                return _ring.Select(s => s.Clone()).ToList();
            }
        }
    }

    /// <summary>追加一个采样；若事件后阶段已到期会先收尾，再追加到环形缓存并在事件进行中收集异常后数据。</summary>
    public void Add(AcquisitionSample sample, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_gate)
        {
            _ring.Add(sample);
            if (_active is not null && sample.At <= _active.Deadline)
            {
                _active.PostSamples.Add(sample);
            }

            if (_active is not null && now > _active.Deadline)
            {
                FinalizeActive(_active.Deadline);
            }

            TrimRing(now, sample.At);
        }
    }

    /// <summary>触发事件：截取当前最近 PreSeconds 的缓存作为异常前数据，并进入异常后收集阶段。</summary>
    public bool Trigger(DateTime now, EventTriggerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            if (_active is not null)
            {
                return false;
            }

            var occurredAt = context.OccurredAt ?? now;
            var cutoff = occurredAt.AddSeconds(-_preSeconds);
            var pre = _ring
                .Where(s => s.At >= cutoff && s.At <= occurredAt)
                .Select(s => SampleWithPhase(s, "异常前"))
                .ToList();

            var active = new ActiveEvent
            {
                TriggeredAt = occurredAt,
                Deadline = occurredAt.AddSeconds(_postSeconds),
                Context = context,
                PreSamples = pre
            };

            if (_postSeconds <= 0)
            {
                FinalizeActive(active, occurredAt);
                return true;
            }

            _active = active;
            return true;
        }
    }

    /// <summary>事件后阶段到期时收尾（即使没有新的采样到来也能完成）。</summary>
    public bool CompleteIfDue(DateTime now)
    {
        lock (_gate)
        {
            if (_active is null || now < _active.Deadline)
            {
                return false;
            }

            FinalizeActive(_active.Deadline);
            return true;
        }
    }

    /// <summary>取出已完成的事件记录（取后清空）。</summary>
    public IReadOnlyList<AcquisitionCaptureRecord> DrainCompleted()
    {
        lock (_gate)
        {
            if (_completed.Count == 0)
            {
                return [];
            }

            var result = _completed.ToList();
            _completed.Clear();
            return result;
        }
    }

    private void FinalizeActive(DateTime completedAt)
    {
        if (_active is null)
        {
            return;
        }

        var active = _active;
        _active = null;
        FinalizeActive(active, completedAt);
    }

    private void FinalizeActive(ActiveEvent active, DateTime completedAt)
    {
        var post = active.PostSamples
            .Select(s => SampleWithPhase(s, "异常后"))
            .ToList();
        var samples = active.PreSamples
            .Concat(post)
            .OrderBy(s => s.At)
            .ToList();
        var earliest = samples.Count > 0 ? samples[0].At : active.TriggeredAt.AddSeconds(-_preSeconds);
        var context = active.Context;
        var record = new AcquisitionCaptureRecord
        {
            StrategyKind = AcquisitionStrategyKind.EventPrePost,
            TriggerReason = context.Reason,
            StartedAt = earliest,
            TriggeredAt = active.TriggeredAt,
            CompletedAt = completedAt,
            ProductCode = context.ProductCode,
            RecipeModel = context.RecipeModel,
            PreSeconds = _preSeconds,
            PostSeconds = _postSeconds,
            Samples = samples,
            Curves = (context.Curves ?? []).Select(AcquisitionSample.CloneCurve).ToList(),
            Alarms = (context.Alarms ?? []).Select(a => new AcquisitionAlarmSnapshot
            {
                Name = a.Name,
                Source = a.Source,
                Description = a.Description,
                Value = a.Value,
                Limit = a.Limit
            }).ToList(),
            DeviceState = context.DeviceState?.ToDictionary(k => k.Key, v => v.Value) ?? [],
            Metadata = context.Metadata?.ToDictionary(k => k.Key, v => v.Value) ?? []
        };
        record.Metadata["事件前样本数"] = active.PreSamples.Count.ToString();
        record.Metadata["事件后样本数"] = post.Count.ToString();
        record.Metadata["说明"] = $"自动保留异常发生前 {_preSeconds} 秒与异常发生后 {_postSeconds} 秒数据";
        _completed.Add(record);
    }

    private void TrimRing(DateTime now, DateTime latestSampleAt)
    {
        var anchor = latestSampleAt > now ? latestSampleAt : now;
        var cutoff = anchor - _retainWindow;
        while (_ring.Count > 0 && _ring[0].At < cutoff)
        {
            _ring.RemoveAt(0);
        }

        while (_ring.Count > _maxPoints)
        {
            _ring.RemoveAt(0);
        }
    }

    private static AcquisitionSample SampleWithPhase(AcquisitionSample sample, string phase)
    {
        var clone = sample.Clone();
        clone.Phase = phase;
        return clone;
    }
}
