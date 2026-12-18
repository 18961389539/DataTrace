using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace DataTrace.Mcp;

/// <summary>单令牌并发限制：同一 token_id 同时在途的请求数不超过配置上限。</summary>
public sealed class McpTokenConcurrencyLimiter
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly int _maxPerToken;

    public McpTokenConcurrencyLimiter(IOptions<McpOptions> options)
    {
        _maxPerToken = Math.Max(1, options.Value.MaxConcurrentRequestsPerToken);
    }

    public async Task<IDisposable?> TryAcquireAsync(string tokenKey, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(tokenKey, _ => new SemaphoreSlim(_maxPerToken, _maxPerToken));
        if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        return new Lease(gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}
