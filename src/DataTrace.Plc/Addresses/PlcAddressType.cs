using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 地址的数据类型。描述"这个地址指向什么"，而不是"怎么写"；
/// 由调用方显式指定，解析器不会把一个字地址悄悄当成浮点或字符串。
/// </summary>
public enum PlcAddressType
{
    Bit = 0,
    Word = 1,
    DoubleWord = 2,
    Float = 3,
    String = 4
}

/// <summary>地址类型的显式规则。刻意不提供隐式转换运算符。</summary>
public static class PlcAddressTypeRules
{
    /// <summary>固定字宽；字符串长度由调用方给出，故为 0。</summary>
    public static int FixedWordCount(this PlcAddressType type) => type switch
    {
        PlcAddressType.Word => 1,
        PlcAddressType.DoubleWord => 2,
        PlcAddressType.Float => 2,
        _ => 0
    };

    /// <summary>映射到既有点位数据类型，供采集侧复用编解码；这是显式方法，不是隐式转换。</summary>
    public static PlcDataType ToDataType(this PlcAddressType type) => type switch
    {
        PlcAddressType.Bit => PlcDataType.Bool,
        PlcAddressType.Word => PlcDataType.Int16,
        PlcAddressType.DoubleWord => PlcDataType.Int32,
        PlcAddressType.Float => PlcDataType.Float,
        PlcAddressType.String => PlcDataType.String,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "未知地址类型")
    };

    /// <summary>
    /// 类型重解释是否合法：只能在同一"位/字"家族内扩宽，位地址绝不隐式变成字地址。
    /// </summary>
    public static bool CanReinterpret(this PlcAddressType from, PlcAddressType to)
    {
        if (from == to)
        {
            return true;
        }

        if (from == PlcAddressType.Bit || to == PlcAddressType.Bit)
        {
            return false;
        }

        if (from == PlcAddressType.String || to == PlcAddressType.String)
        {
            return false;
        }

        // 双字与浮点同为两字，可显式互换；字可提升到两者（相邻字），反向会截断所以拒绝。
        if (from is PlcAddressType.DoubleWord or PlcAddressType.Float)
        {
            return to is PlcAddressType.DoubleWord or PlcAddressType.Float;
        }

        return from == PlcAddressType.Word && to is PlcAddressType.DoubleWord or PlcAddressType.Float;
    }
}
