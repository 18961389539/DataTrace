namespace DataTrace.Plc.Codec;

/// <summary>统一编解码支持的数据类型。字符串编码是类型的一部分，不靠隐式约定。</summary>
public enum PlcCodecType
{
    Int16 = 0,
    UInt16 = 1,
    Int32 = 2,
    UInt32 = 3,
    Float = 4,
    Double = 5,
    Ascii = 6,
    Utf8 = 7,
    Utf16 = 8
}

/// <summary>解码状态。失败原因必须写入结果的 <c>ErrorReason</c>，不能靠猜。</summary>
public enum PlcDecodeStatus
{
    Success = 0,
    InvalidValue = 1,
    InsufficientData = 2,
    UnsupportedType = 3,
    InvalidEncoding = 4,
    InvalidConfiguration = 5
}

/// <summary>质量码：成功为 Good，无效值与解码失败为 Bad，保留 Uncertain 供上层降级使用。</summary>
public enum PlcQualityCode
{
    Good = 0,
    Uncertain = 1,
    Bad = 2
}

public static class PlcCodecTypeRules
{
    public static bool IsString(this PlcCodecType type) => type is PlcCodecType.Ascii or PlcCodecType.Utf8 or PlcCodecType.Utf16;

    /// <summary>
    /// 需要的寄存器字数。字符串按字符数估算：ASCII 一字节、UTF-16 两字节、UTF-8 按最坏四字节。
    /// </summary>
    public static int WordCount(this PlcCodecType type, int stringLength = 0) => type switch
    {
        PlcCodecType.Int16 or PlcCodecType.UInt16 => 1,
        PlcCodecType.Int32 or PlcCodecType.UInt32 or PlcCodecType.Float => 2,
        PlcCodecType.Double => 4,
        PlcCodecType.Ascii => Math.Max(1, (stringLength + 1) / 2),
        PlcCodecType.Utf8 => Math.Max(1, (stringLength * 4 + 1) / 2),
        PlcCodecType.Utf16 => Math.Max(1, stringLength),
        _ => 0
    };

    public static PlcQualityCode QualityOf(this PlcDecodeStatus status)
        => status == PlcDecodeStatus.Success ? PlcQualityCode.Good : PlcQualityCode.Bad;
}
