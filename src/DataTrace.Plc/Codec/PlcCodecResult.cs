namespace DataTrace.Plc.Codec;

/// <summary>
/// 每次编解码都完整返回五个字段：原始值、解码值、显示值、解码状态、错误原因。
/// 另附原始寄存器字与原始字节，便于对 PLC 报文做逐字节复核。
/// </summary>
/// <remarks>
/// RawValue 是未经缩放的工程侧原值；DecodedValue 已应用缩放与偏移；DisplayValue 是按配置格式化后的文本。
/// 失败时 DecodedValue/DisplayValue 为 null，但 RawValue/RawWords/RawBytes 仍然保留，不能丢证据。
/// </remarks>
public sealed record PlcCodecResult(
    object? RawValue,
    object? DecodedValue,
    string? DisplayValue,
    PlcDecodeStatus Status,
    string ErrorReason,
    PlcQualityCode Quality,
    ushort[] RawWords,
    byte[] RawBytes)
{
    public bool IsSuccess => Status == PlcDecodeStatus.Success;

    public static PlcCodecResult Failure(
        PlcDecodeStatus status,
        string reason,
        ushort[] words,
        byte[] rawBytes)
        => new(null, null, null, status, reason, status.QualityOf(), words, rawBytes);
}
