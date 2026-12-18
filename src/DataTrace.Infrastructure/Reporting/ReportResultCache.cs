using DataTrace.Application.Reporting;

namespace DataTrace.Infrastructure.Reporting;

/// <summary>
/// 报表查询结果的内存缓存。键由调用方带上查询条件与配置版本；
/// 命中只接受未过期项，过期项会在读取时被清理并由上层重新计算 ——
/// 计算失败时不会回退到旧缓存。
/// </summary>
public sealed class ReportResultCache : IReportResultCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly int _maxEntries;
    private long _sequence;

    public ReportResultCache(ReportCacheOptions? options = null)
    {
        _maxEntries = (options ?? new ReportCacheOptions()).Normalize().MaxEntries;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public bool TryGet<T>(string key, DateTime now, out ReportCacheEntry<T>? entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.IsExpired(now) || existing.Value is not T)
                {
                    _entries.Remove(key);
                    entry = null;
                    return false;
                }

                existing.LastAccessSequence = ++_sequence;
                entry = ToEntry<T>(existing);
                return true;
            }
        }

        entry = null;
        return false;
    }

    public bool TryPeek<T>(string key, out ReportCacheEntry<T>? entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing) && existing.Value is T)
            {
                entry = ToEntry<T>(existing);
                return true;
            }
        }

        entry = null;
        return false;
    }

    public void Set<T>(string key, T value, DateTime cachedAt, TimeSpan ttl, int configVersion)
    {
        var expiresAt = cachedAt + (ttl > TimeSpan.Zero ? ttl : TimeSpan.Zero);
        lock (_gate)
        {
            _entries[key] = new Entry
            {
                Key = key,
                Value = value!,
                CachedAt = cachedAt,
                ExpiresAt = expiresAt,
                ConfigVersion = configVersion,
                LastAccessSequence = ++_sequence
            };

            if (_entries.Count <= _maxEntries)
            {
                return;
            }

            var now = cachedAt;
            foreach (var expired in _entries.Where(pair => pair.Value.IsExpired(now)).Select(pair => pair.Key).ToList())
            {
                _entries.Remove(expired);
            }

            while (_entries.Count > _maxEntries)
            {
                var oldest = _entries
                    .OrderBy(pair => pair.Value.LastAccessSequence)
                    .ThenBy(pair => pair.Value.CachedAt)
                    .First();
                _entries.Remove(oldest.Key);
            }
        }
    }

    public void Invalidate(string? keyPrefix = null)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(keyPrefix))
            {
                _entries.Clear();
                return;
            }

            foreach (var key in _entries.Keys.Where(k => k.StartsWith(keyPrefix, StringComparison.Ordinal)).ToList())
            {
                _entries.Remove(key);
            }
        }
    }

    public int RemoveExpired(DateTime now)
    {
        lock (_gate)
        {
            var expired = _entries
                .Where(pair => pair.Value.IsExpired(now))
                .Select(pair => pair.Key)
                .ToList();
            foreach (var key in expired)
            {
                _entries.Remove(key);
            }

            return expired.Count;
        }
    }

    private static ReportCacheEntry<T> ToEntry<T>(Entry entry) => new()
    {
        Key = entry.Key,
        Value = (T)entry.Value,
        CachedAt = entry.CachedAt,
        ExpiresAt = entry.ExpiresAt,
        ConfigVersion = entry.ConfigVersion
    };

    private sealed class Entry
    {
        public string Key { get; init; } = "";
        public required object Value { get; init; }
        public DateTime CachedAt { get; init; }
        public DateTime ExpiresAt { get; init; }
        public int ConfigVersion { get; init; }
        public long LastAccessSequence { get; set; }

        public bool IsExpired(DateTime now) => now < CachedAt || now >= ExpiresAt;
    }
}
