using DataTrace.Plc.Addresses;

namespace DataTrace.Plc.Planning;

/// <summary>读取计划优化选项：窗口限制、大块拆分、超时点位隔离与计划缓存。</summary>
public sealed record ReadPlanOptimizationOptions(
    int MergeGapWords = 0,
    int MaxReadWindowWords = 4096,
    int MaxBlocksPerPlan = 256,
    int MaxItemsPerPlan = 4096,
    bool IsolateTimeoutPoints = true)
{
    public static ReadPlanOptimizationOptions Default { get; } = new();
}

public sealed record ReadPlanOptimizationResult(
    ReadPlan Plan,
    int OriginalPointCount,
    int EffectivePointCount,
    int IsolatedPointCount,
    int BlockCount,
    int MaxWordsInBlock,
    int TotalWordsRead);

/// <summary>单点超时跟踪与隔离：失败的地址临时移出读计划，冷却后再恢复，避免拖慢整批读取。</summary>
public sealed class TimeoutPointIsolator
{
    private readonly Dictionary<string, DateTime> _isolatedUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly TimeSpan _cooldown;

    public TimeoutPointIsolator(TimeSpan? cooldown = null)
    {
        _cooldown = cooldown is { } c && c > TimeSpan.Zero ? c : TimeSpan.FromSeconds(30);
    }

    public void RecordTimeout(string key, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_gate)
        {
            _isolatedUntil[key] = nowUtc + _cooldown;
        }
    }

    public void Release(string key)
    {
        lock (_gate)
        {
            _isolatedUntil.Remove(key);
        }
    }

    public bool IsIsolated(string key, DateTime nowUtc)
    {
        lock (_gate)
        {
            if (!_isolatedUntil.TryGetValue(key, out var until))
            {
                return false;
            }

            if (nowUtc >= until)
            {
                _isolatedUntil.Remove(key);
                return false;
            }

            return true;
        }
    }

    public IReadOnlySet<string> IsolatedKeys(DateTime nowUtc)
    {
        lock (_gate)
        {
            foreach (var key in _isolatedUntil.Where(p => nowUtc >= p.Value).Select(p => p.Key).ToList())
            {
                _isolatedUntil.Remove(key);
            }

            return new HashSet<string>(_isolatedUntil.Keys, StringComparer.OrdinalIgnoreCase);
        }
    }
}

/// <summary>读取计划缓存：同一连接/配置版本/工站复用已编译计划，避免每次触发重复解析地址。</summary>
public sealed class ReadPlanCache
{
    private readonly Dictionary<(int ConnectionId, int ConfigVersion, int StationId), ReadPlan> _plans = [];
    private readonly object _gate = new();
    private int _configVersion = -1;

    public bool TryGet(int connectionId, int configVersion, int stationId, out ReadPlan plan)
    {
        lock (_gate)
        {
            return _plans.TryGetValue((connectionId, configVersion, stationId), out plan!);
        }
    }

    public void Set(int connectionId, int configVersion, int stationId, ReadPlan plan)
    {
        lock (_gate)
        {
            if (_configVersion >= 0 && configVersion != _configVersion)
            {
                _plans.Clear();
            }

            _configVersion = configVersion;
            _plans[(connectionId, configVersion, stationId)] = plan;
        }
    }

    public int InvalidateConfig(int configVersion)
    {
        lock (_gate)
        {
            var removed = _plans.Count(p => p.Key.ConfigVersion != configVersion);
            if (removed > 0)
            {
                _plans.Clear();
            }

            _configVersion = configVersion;
            return removed;
        }
    }

    public int Count
    {
        get { lock (_gate) return _plans.Count; }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _plans.Clear();
            _configVersion = -1;
        }
    }
}

/// <summary>
/// 读取计划优化器：地址排序、连续地址合并、同 PLC 批量读取（由 ReadPlanBuilder 合簇/拆分）、
/// 读取窗口限制与超时点位隔离，减少 PLC 请求次数与采集周期抖动。
/// </summary>
public static class ReadPlanOptimizer
{
    public static ReadPlanOptimizationResult Optimize(
        IEnumerable<AddressReadRequest> requests,
        int maxWordsPerRead,
        ReadPlanOptimizationOptions? options = null,
        TimeoutPointIsolator? isolator = null,
        DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        options ??= ReadPlanOptimizationOptions.Default;
        if (maxWordsPerRead <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWordsPerRead));
        }

        // 地址排序：按区、偏移、单位稳定排序，保证计划可缓存且合并结果确定。
        var ordered = requests
            .Where(r => r is not null && r.Address.Kind == AddressKind.Word && r.WordCount > 0)
            .OrderBy(r => r.Address.Area, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Address.Offset)
            .ThenBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var originalCount = ordered.Count;

        var isolated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.IsolateTimeoutPoints && isolator is not null)
        {
            var now = nowUtc ?? DateTime.UtcNow;
            var isolatedNow = isolator.IsolatedKeys(now);
            ordered = ordered.Where(r =>
            {
                if (isolatedNow.Contains(r.Key))
                {
                    isolated.Add(r.Key);
                    return false;
                }

                return true;
            }).ToList();
        }

        // 读取窗口限制与大块拆分：以窗口上限和驱动单次上限中的较小值作为块拆分阈值。
        var effectiveMaxWords = Math.Max(1, Math.Min(maxWordsPerRead, Math.Max(1, options.MaxReadWindowWords)));
        var plan = ReadPlanBuilder.Build(ordered, effectiveMaxWords, Math.Max(0, options.MergeGapWords));

        // 超长计划保护：超过单轮块数/点位数上限时，只保留预算内的块（其余由下一轮读取），避免单轮占用 PLC 过久。
        if (plan.Blocks.Count > options.MaxBlocksPerPlan || plan.Items.Count > options.MaxItemsPerPlan)
        {
            var allowedBlocks = plan.Blocks.Take(Math.Max(1, options.MaxBlocksPerPlan)).ToList();
            var blockIndexLimit = allowedBlocks.Count;
            var items = plan.Items
                .Where(pair => pair.Value.Count > 0 && pair.Value.All(s => s.BlockIndex < blockIndexLimit))
                .Take(Math.Max(1, options.MaxItemsPerPlan))
                .ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ReadSlice>)pair.Value, StringComparer.OrdinalIgnoreCase);
            plan = new ReadPlan(allowedBlocks, items);
        }

        var maxWordsInBlock = plan.Blocks.Count == 0 ? 0 : plan.Blocks.Max(b => b.WordCount);
        return new ReadPlanOptimizationResult(
            plan,
            originalCount,
            plan.Items.Count,
            isolated.Count,
            plan.Blocks.Count,
            maxWordsInBlock,
            plan.Blocks.Sum(b => b.WordCount));
    }

    /// <summary>获取或编译并缓存读取计划。</summary>
    public static ReadPlanOptimizationResult OptimizeCached(
        ReadPlanCache cache,
        int connectionId,
        int configVersion,
        int stationId,
        Func<IEnumerable<AddressReadRequest>> requestFactory,
        int maxWordsPerRead,
        ReadPlanOptimizationOptions? options = null,
        TimeoutPointIsolator? isolator = null,
        DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(requestFactory);
        var hasIsolation = isolator is not null
                           && (options ?? ReadPlanOptimizationOptions.Default).IsolateTimeoutPoints
                           && isolator.IsolatedKeys(nowUtc ?? DateTime.UtcNow).Count > 0;
        if (!hasIsolation && cache.TryGet(connectionId, configVersion, stationId, out var cached))
        {
            return new ReadPlanOptimizationResult(
                cached,
                cached.Items.Count,
                cached.Items.Count,
                0,
                cached.Blocks.Count,
                cached.Blocks.Count == 0 ? 0 : cached.Blocks.Max(b => b.WordCount),
                cached.Blocks.Sum(b => b.WordCount));
        }

        var result = Optimize(requestFactory(), maxWordsPerRead, options, isolator, nowUtc);
        if (!hasIsolation)
        {
            cache.Set(connectionId, configVersion, stationId, result.Plan);
        }

        return result;
    }
}
