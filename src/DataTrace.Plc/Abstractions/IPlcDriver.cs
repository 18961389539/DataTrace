using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Plc.Abstractions;

public interface IPlcDriver : IAsyncDisposable
{
    PlcBrand Brand { get; }
    PlcCapabilities Capabilities { get; }
    bool IsConnected { get; }

    bool TryParseAddress(string text, out PlcAddress address);
    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default);
    Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取单个位/布尔报警状态（支持 M10 等纯位区、D100.3 等字内位，以及非 0 即 true 的字地址）。
    /// </summary>
    async Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsBit)
        {
            var words = await ReadWordsAsync(address, 1, cancellationToken).ConfigureAwait(false);
            return words.Length > 0 && words[0] != 0;
        }

        var range = PlcAddressRanges.For(Brand, address.Area);
        if (range is { IsBitArea: false } && address.BitIndex >= 0)
        {
            var wordAddr = new PlcAddress(
                address.Area,
                address.Offset,
                -1,
                AddressKind.Word,
                $"{address.Area}{address.Offset}",
                address.OffsetUnit);
            var words = await ReadWordsAsync(wordAddr, 1, cancellationToken).ConfigureAwait(false);
            return words.Length > 0 && (words[0] & (1 << address.BitIndex)) != 0;
        }

        var bitWords = await ReadWordsAsync(address, 1, cancellationToken).ConfigureAwait(false);
        return bitWords.Length > 0
               && (address.BitIndex > 0
                   ? (bitWords[0] & (1 << address.BitIndex)) != 0
                   : bitWords[0] != 0);
    }
}

public interface IPlcDriverFactory
{
    IPlcDriver Create(Domain.Entities.PlcConnection connection);
}
