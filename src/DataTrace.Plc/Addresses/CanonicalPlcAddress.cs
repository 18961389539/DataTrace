using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 统一地址结构：品牌、区域、偏移、长度、数据类型、字节序。
/// <see cref="RawInput"/> 保留配置里的原始文本供审计，<see cref="Original"/> 是解析器规范化后的写法。
/// </summary>
/// <remarks>
/// <see cref="Length"/> 的单位随类型变化：位按位、字按字、双字与浮点按字（恒 2）、字符串按字。
/// 这个结构是只读值对象；改变类型必须走显式的 <see cref="AsType"/>，不存在隐式转换。
/// </remarks>
public sealed record CanonicalPlcAddress(
    PlcBrand Brand,
    string Area,
    int Offset,
    int Length,
    PlcAddressType DataType,
    PlcByteOrder ByteOrder,
    string Original,
    string RawInput,
    OffsetUnit OffsetUnit = OffsetUnit.Word,
    int BitIndex = -1)
{
    public bool IsBit => DataType == PlcAddressType.Bit;

    /// <summary>按品牌规则输出的标准化地址，用于下发、日志与一致性比对。</summary>
    public string Standard => CanonicalAddressFormatter.Format(this);

    /// <summary>降级给仍以字读写为传输原语的驱动使用。</summary>
    public PlcAddress ToPlcAddress() => new(
        Area, Offset, BitIndex, IsBit ? AddressKind.Bit : AddressKind.Word, Original, OffsetUnit);

    /// <summary>
    /// 显式重解释类型。位与字互不兼容，字符串不参与隐式推导，扩宽后仍要落在区域边界内。
    /// </summary>
    public CanonicalPlcAddress AsType(PlcAddressType target, int? stringLength = null)
    {
        if (!DataType.CanReinterpret(target))
        {
            throw new PlcAddressException(
                $"不能把 {DataType} 地址 {Standard} 隐式转换为 {target}；请显式改写地址或确认点位类型");
        }

        var length = target == PlcAddressType.String
            ? Math.Max(1, (stringLength ?? 0) + 1) / 2
            : target.FixedWordCount();
        if (length <= 0)
        {
            throw new PlcAddressException($"类型 {target} 缺少有效长度");
        }

        if (!PlcAddressRanges.TryValidate(
                Brand, Area, Offset, length, OffsetUnit, BitIndex, false, out var error))
        {
            throw new PlcAddressException($"类型转换为 {target} 后越界：{error}");
        }

        return this with { DataType = target, Length = length };
    }
}
