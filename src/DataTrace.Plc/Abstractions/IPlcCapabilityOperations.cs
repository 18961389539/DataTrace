using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Plc.Abstractions;

/// <summary>一次批量读取里的一个地址条目。</summary>
public sealed record PlcBatchReadItem(string Key, PlcAddress Address, int WordCount);

/// <summary>
/// 统一 PLC 操作门面：在字读写之上提供位、字符串、批量、确认、事件号与事务序列号，
/// 每个操作都先查能力画像，缺失时抛 <see cref="PlcCapabilityNotSupportedException"/>。
/// </summary>
public interface IPlcCapabilityOperations : IAsyncDisposable
{
    PlcBrand Brand { get; }
    PlcCapabilities Capabilities { get; }

    Task<ushort> ReadWordAsync(PlcAddress address, CancellationToken cancellationToken = default);
    Task<bool[]> ReadBitsAsync(PlcAddress start, int bitCount, CancellationToken cancellationToken = default);
    Task<string> ReadStringAsync(PlcAddress start, int charLength, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, ushort[]>> ReadBatchAsync(
        IReadOnlyList<PlcBatchReadItem> items, CancellationToken cancellationToken = default);

    Task WriteWordAsync(PlcAddress address, ushort value, CancellationToken cancellationToken = default);
    Task WriteBitAsync(PlcAddress address, bool value, CancellationToken cancellationToken = default);
    Task<bool> WriteConfirmationAsync(
        Station station, long eventId, short resultCode, CancellationToken cancellationToken = default);

    Task<long> ReadEventIdAsync(Station station, CancellationToken cancellationToken = default);

    /// <summary>
    /// 在串行队列里分配单调序列号并写入负载；给定序列号地址时把低/高 16 位一并写入供 PLC 回显。
    /// </summary>
    Task<long> WriteTransactionAsync(
        PlcAddress start,
        ushort[] words,
        PlcAddress? sequenceAddress = null,
        CancellationToken cancellationToken = default);
}
