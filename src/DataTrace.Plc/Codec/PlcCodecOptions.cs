using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Codec;

/// <summary>
/// 编解码配置。字序解决"两个字谁在前"，字节序解决"一个字里两字节谁在前"，两者互不替代。
/// </summary>
/// <param name="InvalidValue">
/// PLC 侧的无效值标记。数值可用十进制或 0x 十六进制（如 0x7FFF），字符串按文本精确比较。
/// </param>
public sealed record PlcCodecOptions(
    PlcCodecType Type,
    FloatWordOrder WordOrder = FloatWordOrder.CDAB,
    PlcByteOrder ByteOrder = PlcByteOrder.BigEndian,
    double Scale = 1,
    double Offset = 0,
    string? InvalidValue = null,
    string? Format = null,
    int StringLength = 0)
{
    public int RequiredWordCount => Type.WordCount(StringLength);

    public static PlcCodecOptions Numeric(PlcCodecType type, FloatWordOrder wordOrder, double scale = 1, double offset = 0)
        => new(type, wordOrder, PlcByteOrder.BigEndian, scale, offset);

    public static PlcCodecOptions Text(PlcCodecType type, int stringLength, PlcByteOrder byteOrder)
        => new(type, FloatWordOrder.ABCD, byteOrder, StringLength: stringLength);
}
