using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>一次写入的可重放结果：数据与告警，用于相同幂等键的重试。</summary>
public sealed record McpWriteReplay<T>(T Data, IReadOnlyList<string> Warnings);

/// <summary>
/// 写入幂等键的进程内缓存：相同 requestId 与相同参数在时间窗口内返回首次结果，
/// 相同 requestId 但参数不同直接拒绝，避免把不同操作误当成重试。
/// </summary>
public sealed class McpWriteIdempotencyStore
{
    private sealed record Entry(string Fingerprint, object Value, DateTimeOffset ExpiresAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;

    public McpWriteIdempotencyStore(IOptions<McpOptions> options)
    {
        _ttl = TimeSpan.FromMinutes(Math.Max(1, options.Value.WriteIdempotencyMinutes));
    }

    public bool TryReplay<T>(string tool, Guid requestId, string fingerprint, out McpWriteReplay<T>? replay)
    {
        replay = null;
        var key = Key(tool, requestId);
        if (!_entries.TryGetValue(key, out var entry))
        {
            return false;
        }
        if (entry.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _entries.TryRemove(key, out _);
            return false;
        }
        if (!string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            throw new McpException("requestId 已用于不同的写入请求，请为本次请求生成新的 requestId。");
        }
        if (entry.Value is McpWriteReplay<T> typed)
        {
            replay = typed;
            return true;
        }
        return false;
    }

    public void Save<T>(string tool, Guid requestId, string fingerprint, T data, IReadOnlyList<string> warnings)
    {
        PruneExpired();
        _entries[Key(tool, requestId)] = new Entry(
            fingerprint,
            new McpWriteReplay<T>(data, warnings),
            DateTimeOffset.UtcNow.Add(_ttl));
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _entries)
        {
            if (pair.Value.ExpiresAt <= now)
            {
                _entries.TryRemove(pair.Key, out _);
            }
        }
    }

    private static string Key(string tool, Guid requestId) => $"{tool}:{requestId:N}";
}
