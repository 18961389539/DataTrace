using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Addresses;

/// <summary>区域边界：<see cref="Offset"/> 的闭区间、位索引上限与偏移单位。</summary>
public sealed record PlcAddressRange(
    int MinOffset,
    int MaxOffset,
    OffsetUnit Unit,
    int MaxBitIndex,
    bool IsBitArea);

/// <summary>
/// 各品牌各区域的合法地址范围。范围只按协议地址空间判定，不替代设备实际组态：
/// 组态里不存在的 DB 块仍要由 PLC 自己在通讯时拒绝。
/// </summary>
public static class PlcAddressRanges
{
    private const int WordMax = 65535;
    private const int ByteMax = 65535;
    private const int ModbusMax = 65535;

    private static readonly PlcAddressRange MitsubishiWord = new(0, WordMax, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange MitsubishiBit = new(0, WordMax, OffsetUnit.Word, 15, true);
    private static readonly PlcAddressRange SiemensByte = new(0, ByteMax, OffsetUnit.Byte, 7, false);
    private static readonly PlcAddressRange SiemensBit = new(0, ByteMax, OffsetUnit.Byte, 7, true);
    private static readonly PlcAddressRange ModbusWord = new(0, ModbusMax, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange ModbusBit = new(0, ModbusMax, OffsetUnit.Word, 0, true);
    private static readonly PlcAddressRange OmronWord = new(0, WordMax, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange OmronBit = new(0, WordMax, OffsetUnit.Word, 15, true);
    private static readonly PlcAddressRange KeyenceWord = new(0, WordMax, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange KeyenceBit = new(0, WordMax, OffsetUnit.Word, 15, true);

    private static readonly HashSet<string> MitsubishiBitAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "M", "X", "Y", "B", "SM", "SB", "F", "L", "CC", "CS", "TC", "TS"
    };

    private static readonly HashSet<string> OmronBitAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "CIO"
    };

    private static readonly HashSet<string> KeyenceBitAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "MR", "LR", "CR", "R", "B", "X", "Y", "T", "C", "M", "L"
    };

    /// <summary>品牌支持的字/位地址区清单，供连接能力表与配置页展示。</summary>
    public static IReadOnlyList<string> AreasFor(PlcBrand brand) => brand switch
    {
        PlcBrand.MitsubishiMc3E => ["D", "W", "R", "ZR", "SD", "SW", "CN", "TN"],
        PlcBrand.Simulator => ["D", "W", "R", "ZR", "SD", "SW", "CN", "TN", "MD", "MW"],
        PlcBrand.SiemensS7 => ["DB", "M", "I", "Q", "V"],
        PlcBrand.ModbusTcp => ["HOLDING", "INPUT", "COIL", "DISCRETE"],
        PlcBrand.OmronFins => ["DM", "WR", "HR", "AR", "CIO"],
        PlcBrand.KeyenceKv => ["DM", "EM", "FM", "SM", "SD", "W", "Z"],
        _ => []
    };

    public static PlcAddressRange? For(PlcBrand brand, string area)
    {
        if (string.IsNullOrWhiteSpace(area))
        {
            return null;
        }

        switch (brand)
        {
            case PlcBrand.MitsubishiMc3E:
            case PlcBrand.Simulator:
                if (area.Equals("MD", StringComparison.OrdinalIgnoreCase))
                {
                    // 模拟器的 MD 索引在解析器里已乘 2，双字不能越过字空间末端。
                    return new PlcAddressRange(0, WordMax - 1, OffsetUnit.Word, -1, false);
                }

                return MitsubishiBitAreas.Contains(area) ? MitsubishiBit : MitsubishiWord;

            case PlcBrand.SiemensS7:
                // 基础解析器把 DBX/DBW/DBD 都归一到 "DBn"，位与字由 Kind 而不是区名区分。
                return SiemensByte;

            case PlcBrand.ModbusTcp:
                return area is "COIL" or "DISCRETE" ? ModbusBit : ModbusWord;

            case PlcBrand.OmronFins:
                return OmronBitAreas.Contains(area) ? OmronBit : OmronWord;

            case PlcBrand.KeyenceKv:
                return KeyenceBitAreas.Contains(area) ? KeyenceBit : KeyenceWord;

            default:
                return null;
        }
    }

    private static PlcAddressRange? BitRangeFor(PlcBrand brand) => brand switch
    {
        PlcBrand.MitsubishiMc3E or PlcBrand.Simulator => MitsubishiBit,
        PlcBrand.SiemensS7 => SiemensBit,
        PlcBrand.OmronFins => OmronBit,
        PlcBrand.KeyenceKv => KeyenceBit,
        _ => null
    };

    /// <summary>校验偏移、长度与位索引是否落在区域边界内。</summary>
    public static bool TryValidate(
        PlcBrand brand,
        string area,
        int offset,
        int length,
        OffsetUnit unit,
        int bitIndex,
        bool isBit,
        out string? error)
    {
        error = null;
        var range = For(brand, area);
        if (range is null)
        {
            error = $"品牌 {brand} 没有名为 {area} 的已知区域";
            return false;
        }

        // "D100.3"、"W5.3"、DB 块内位都不是独立区名；按 isBit 切到位边界，
        // Modbus 例外：保持/输入寄存器不允许位寻址。
        if (isBit && !range.IsBitArea)
        {
            range = BitRangeFor(brand) ?? range;
        }

        if (offset < range.MinOffset || offset > range.MaxOffset)
        {
            error = $"区域 {area} 的偏移 {offset} 超出合法范围 {range.MinOffset}..{range.MaxOffset}";
            return false;
        }

        if (isBit)
        {
            if (!range.IsBitArea)
            {
                error = $"区域 {area} 不是位区域，不能按位读取";
                return false;
            }

            if (bitIndex < 0 || bitIndex > range.MaxBitIndex)
            {
                error = $"位索引 {bitIndex} 超出区域 {area} 的合法范围 0..{range.MaxBitIndex}";
                return false;
            }

            return true;
        }

        if (bitIndex >= 0)
        {
            error = $"字地址不能携带位索引 {bitIndex}，请写成明确的位地址";
            return false;
        }

        var stride = unit == OffsetUnit.Byte ? 2 : 1;
        if (length > 0 && offset + (long)(length - 1) * stride > range.MaxOffset)
        {
            error = $"区域 {area} 从偏移 {offset} 起长度 {length} 越过上界 {range.MaxOffset}";
            return false;
        }

        return true;
    }
}
