using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace DataTrace.Mcp;

/// <summary>
/// MCP 只读查询短缓存：缓存键包含用户、角色、Scope、数据版本、时间范围与筛选条件，
/// 避免不同权限或不同数据版本之间串用结果；写入与数据变更通过版本变化自然失效。
/// </summary>
public sealed class McpQueryCache
{
    private sealed record Entry(object Value, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly TimeSpan _defaultTtl;
    private readonly int _maxEntries;
    private long _hits;
    private long _misses;

    public McpQueryCache(IOptions<McpOptions> options, TimeProvider? clock = null)
    {
        var value = options.Value;
        _clock = clock ?? TimeProvider.System;
        _defaultTtl = TimeSpan.FromSeconds(Math.Max(0, value.CacheSeconds));
        _maxEntries = Math.Max(16, value.CacheMaxEntries);
    }

    public bool Enabled => _defaultTtl > TimeSpan.Zero;
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public int Count => _entries.Count;

    public TimeSpan DefaultTtl => _defaultTtl;

    public static string BuildKey(
        string? userName,
        IEnumerable<string>? roles,
        IEnumerable<string>? scopes,
        string? dataVersion,
        string tool,
        string? timeRange,
        IReadOnlyDictionary<string, string?>? filters = null)
    {
        var builder = new StringBuilder();
        builder.Append("u=").Append(userName ?? "").Append('|');
        builder.Append("r=").Append(string.Join(",", (roles ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))).Append('|');
        builder.Append("s=").Append(string.Join(",", (scopes ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))).Append('|');
        builder.Append("v=").Append(dataVersion ?? "").Append('|');
        builder.Append("t=").Append(tool ?? "").Append('|');
        builder.Append("tr=").Append(timeRange ?? "").Append('|');
        if (filters is not null)
        {
            foreach (var pair in filters.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                builder.Append(pair.Key).Append('=').Append(pair.Value ?? "").Append(';');
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public static string BuildKey(
        McpCallContext call,
        string tool,
        string? dataVersion,
        string? timeRange = null,
        IReadOnlyDictionary<string, string?>? filters = null)
        => BuildKey(call.UserName, call.Roles, call.Scopes, dataVersion, tool, timeRange, filters);

    public bool TryGet<T>(string key, out T? value)
    {
        value = default;
        if (!_entries.TryGetValue(key, out var entry))
        {
            Interlocked.Increment(ref _misses);
            return false;
        }

        if (entry.ExpiresAt <= _clock.GetUtcNow())
        {
            _entries.TryRemove(key, out _);
            Interlocked.Increment(ref _misses);
            return false;
        }

        if (entry.Value is T typed)
        {
            Interlocked.Increment(ref _hits);
            value = typed;
            return true;
        }

        Interlocked.Increment(ref _misses);
        return false;
    }

    public void Set<T>(string key, T value, TimeSpan? ttl = null)
    {
        if (!Enabled || value is null)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        var effective = ttl is { } custom && custom > TimeSpan.Zero ? custom : _defaultTtl;
        if (effective > TimeSpan.FromMinutes(5))
        {
            effective = TimeSpan.FromMinutes(5);
        }

        _entries[key] = new Entry(value, now.Add(effective), now);
        Trim();
    }

    public async Task<T> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            return await factory(cancellationToken).ConfigureAwait(false);
        }

        if (TryGet<T>(key, out var cached) && cached is not null)
        {
            return cached;
        }

        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGet<T>(key, out cached) && cached is not null)
            {
                return cached;
            }

            var value = await factory(cancellationToken).ConfigureAwait(false);
            Set(key, value, ttl);
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Clear()
    {
        _entries.Clear();
    }

    private void Trim()
    {
        if (_entries.Count <= _maxEntries)
        {
            return;
        }

        var now = _clock.GetUtcNow();
        foreach (var pair in _entries.Where(p => p.Value.ExpiresAt <= now).ToList())
        {
            _entries.TryRemove(pair.Key, out _);
        }

        var overflow = _entries.Count - _maxEntries;
        if (overflow <= 0)
        {
            return;
        }

        foreach (var pair in _entries.OrderBy(p => p.Value.CreatedAt).Take(overflow).ToList())
        {
            _entries.TryRemove(pair.Key, out _);
        }
    }
}
