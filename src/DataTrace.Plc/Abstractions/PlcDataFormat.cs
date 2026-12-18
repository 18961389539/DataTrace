namespace DataTrace.Plc.Abstractions;

/// <summary>寄存器内两字节的排列顺序。多字浮点还要叠加字序，见 <c>FloatWordOrder</c>。</summary>
public enum PlcByteOrder
{
    /// <summary>高字节在前。</summary>
    BigEndian = 0,

    /// <summary>低字节在前。</summary>
    LittleEndian = 1
}

/// <summary>字符串在寄存器中的编码。编解码实现仍以 <c>ValueCodec</c> 为唯一来源。</summary>
public enum PlcStringEncoding
{
    /// <summary>每字节一个字符，按 <see cref="PlcByteOrder"/> 装入寄存器。</summary>
    Ascii = 0,

    /// <summary>UTF-16 高字节在前。</summary>
    Utf16BigEndian = 1,

    /// <summary>UTF-16 低字节在前。</summary>
    Utf16LittleEndian = 2
}
