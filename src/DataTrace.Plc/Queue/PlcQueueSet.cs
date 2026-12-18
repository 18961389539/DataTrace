using System.Collections.Concurrent;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Queue;

/// <summary>
/// 按 PLC 连接 ID 管理队列：每个连接一个独立实例，容量、配额、超时与遥测互不共享。
/// </summary>
/// <remarks>
/// 共享一个队列会让慢 PLC 堵住好 PLC 的全部请求；这里把"一连接一队列"做成显式结构，
/// 调用方只按 connectionId 取，不必自己维护字典。
/// </remarks>
public sealed class PlcQueueSet : IAsyncDisposable
{
    private readonly ConcurrentDictionary<int, PlcRequestQueue> _queues = new();

    public IReadOnlyCollection<int> ConnectionIds => _queues.Keys.ToArray();

    public int Count => _queues.Count;

    public PlcRequestQueue GetOrCreate(
        int connectionId,
        IPlcDriver driver,
        bool ownsDriver = false,
        PlcQueueOptions? options = null,
        Func<long>? monotonicMs = null)
        => _queues.GetOrAdd(connectionId, _ => new PlcRequestQueue(
            driver,
            (options ?? new PlcQueueOptions()) with { ConnectionId = connectionId },
            ownsDriver,
            monotonicMs));

    public bool TryGet(int connectionId, out PlcRequestQueue queue) => _queues.TryGetValue(connectionId, out queue!);

    public async ValueTask DisposeAsync()
    {
        foreach (var queue in _queues.Values)
        {
            await queue.DisposeAsync().ConfigureAwait(false);
        }

        _queues.Clear();
    }
}
