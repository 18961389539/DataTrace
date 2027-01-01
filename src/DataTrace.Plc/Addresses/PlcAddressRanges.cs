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
    private static readonly PlcAddressRange InovanceDWord = new(0, 7999, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange InovanceRWord = new(0, 32767, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange InovanceMBit = new(0, 7999, OffsetUnit.Word, 0, true);
    private static readonly PlcAddressRange InovanceXYBit = new(0, 255, OffsetUnit.Word, 0, true);
    private static readonly PlcAddressRange InovanceWordBit = new(0, 32767, OffsetUnit.Word, 15, true);
    private static readonly PlcAddressRange XinjeDWord = new(0, 7999, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange XinjeHDWord = new(0, 6143, OffsetUnit.Word, -1, false);
    private static readonly PlcAddressRange XinjeMBit = new(0, 7999, OffsetUnit.Word, 0, true);
    private static readonly PlcAddressRange XinjeHMBit = new(0, 6143, OffsetUnit.Word, 0, true);
    private static readonly PlcAddressRange XinjeXYBit = new(0, 575, OffsetUnit.Word, 0, true);
    private static readonly PlcAddressRange XinjeWordBit = new(0, 7999, OffsetUnit.Word, 15, true);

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
        PlcBrand.ModbusTcp => ["HOLDING", "INPUT", "COIL", "DISCRETE", "MW", "D"],
        PlcBrand.OmronFins => ["DM", "WR", "HR", "AR", "CIO"],
        PlcBrand.KeyenceKv => ["DM", "EM", "FM", "SM", "SD", "W", "Z"],
        PlcBrand.InovanceH5U => ["D", "R"],
        PlcBrand.XinjeModbusTcp => ["D", "HD"],
        _ => []
    };

    /// <summary>存储区域的可读名称（供地址内存地图筛选与表格展示）。</summary>
    public static string AreaDisplayName(PlcBrand brand, string area)
    {
        if (string.IsNullOrWhiteSpace(area))
        {
            return "未知区域";
        }

        var key = area.Trim().ToUpperInvariant();
        return brand switch
        {
            PlcBrand.ModbusTcp => key switch
            {
                "HOLDING" => "保持寄存器",
                "INPUT" => "输入寄存器",
                "COIL" => "线圈",
                "DISCRETE" => "离散输入",
                "MW" => "汇川 MW 保持寄存器",
                "D" => "汇川 D 保持寄存器",
                _ => key
            },
            PlcBrand.SiemensS7 => key switch
            {
                "M" => "M 标志位",
                "I" => "I 输入",
                "Q" => "Q 输出",
                "V" => "V 数据块",
                _ when key.StartsWith("DB", StringComparison.Ordinal) => $"{key} 数据块",
                _ => key
            },
            _ => key switch
            {
                "D" or "DM" => "D 数据寄存器",
                "W" => "W 链接寄存器",
                "R" => "R 文件寄存器",
                "ZR" => "ZR 文件寄存器",
                "SD" => "SD 特殊寄存器",
                "SW" => "SW 特殊链接寄存器",
                "EM" => "EM 扩展寄存器",
                "FM" => "FM 文件寄存器",
                "WR" => "WR 链接寄存器",
                "HR" => "HR 保持继电器",
                "AR" => "AR 辅助继电器",
                "CIO" => "CIO 输入输出",
                _ => $"{key} 区"
            }
        };
    }

    /// <summary>工程师定义的地址保留区范围（闭区间，单位由 <see cref="OffsetUnit"/> 决定）。</summary>
    public sealed record PlcAddressSpan(
        PlcBrand Brand,
        string Area,
        int StartOffset,
        int EndOffset,
        OffsetUnit OffsetUnit,
        string StartText,
        string EndText,
        string RangeText,
        int WordCount,
        PlcAddressOccupancy Occupancy);

    /// <summary>
    /// 解析「D200～D219」「D200-D219」「D200」等地址范围写法为占用区间。
    /// 仅支持字地址；两端必须位于同一存储区域。
    /// </summary>
    public static bool TryParseSpan(PlcBrand brand, string? rangeText, out PlcAddressSpan span, out string? error)
    {
        span = null!;
        error = null;
        var text = (rangeText ?? "").Trim().TrimStart('\uFEFF');
        if (text.Length == 0)
        {
            error = "地址范围不能为空";
            return false;
        }

        string? endToken = null;
        var startToken = text;
        var separatorIndex = -1;
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] == '.' && text[i + 1] == '.')
            {
                separatorIndex = i;
                endToken = text[(i + 2)..].Trim();
                break;
            }
        }

        if (separatorIndex < 0)
        {
            separatorIndex = text.IndexOfAny(['~', '～', '-', '–', '—', '至']);
            if (separatorIndex >= 0)
            {
                endToken = text[(separatorIndex + 1)..].Trim();
            }
        }

        if (separatorIndex >= 0)
        {
            startToken = text[..separatorIndex].Trim();
        }

        var parser = AddressParsers.For(brand);
        if (startToken.Length == 0 || !parser.TryParse(startToken, out var start) || start.IsBit)
        {
            error = $"无法解析起始字地址：{startToken}";
            return false;
        }

        if (!TryValidate(brand, start.Area, start.Offset, 1, start.OffsetUnit, -1, isBit: false, out var startError))
        {
            error = startError;
            return false;
        }

        var endOffset = start.Offset;
        if (!string.IsNullOrWhiteSpace(endToken))
        {
            PlcAddress? end = null;
            if (parser.TryParse(endToken, out var parsedEnd) && !parsedEnd.IsBit)
            {
                end = parsedEnd;
            }
            else if (int.TryParse(endToken, out var numericEnd))
            {
                end = new PlcAddress(start.Area, numericEnd, -1, AddressKind.Word, $"{start.Area}{numericEnd}", start.OffsetUnit);
            }

            if (end is null)
            {
                error = $"无法解析结束字地址：{endToken}";
                return false;
            }

            if (!string.Equals(end.Area, start.Area, StringComparison.OrdinalIgnoreCase)
                || end.OffsetUnit != start.OffsetUnit)
            {
                error = "起始地址与结束地址必须位于同一存储区域";
                return false;
            }

            endOffset = end.Offset;
        }

        if (endOffset < start.Offset)
        {
            error = "结束地址不能小于起始地址";
            return false;
        }

        var stride = start.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        var delta = endOffset - start.Offset;
        if (delta % stride != 0)
        {
            error = "地址范围未按字边界对齐";
            return false;
        }

        var wordCount = delta / stride + 1;
        if (!TryValidate(brand, start.Area, start.Offset, wordCount, start.OffsetUnit, -1, isBit: false, out var spanError))
        {
            error = spanError;
            return false;
        }

        if (!PlcAddressOccupancy.TryCreateSpan(
                brand, start.Area, start.Offset, endOffset, start.OffsetUnit, template: null, out var occupancy))
        {
            error = "地址范围无法构造占用区间";
            return false;
        }

        var range = wordCount <= 1 ? occupancy.StartText : $"{occupancy.StartText}～{occupancy.EndText}";
        span = new PlcAddressSpan(
            brand, start.Area, start.Offset, endOffset, start.OffsetUnit,
            occupancy.StartText, occupancy.EndText, range, wordCount, occupancy);
        return true;
    }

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
                if (area.Equals("D", StringComparison.OrdinalIgnoreCase))
                {
                    return InovanceDWord;
                }

                if (area.Equals("MW", StringComparison.OrdinalIgnoreCase))
                {
                    return ModbusWord;
                }

                return area is "COIL" or "DISCRETE" ? ModbusBit : ModbusWord;

            case PlcBrand.OmronFins:
                return OmronBitAreas.Contains(area) ? OmronBit : OmronWord;

            case PlcBrand.KeyenceKv:
                return KeyenceBitAreas.Contains(area) ? KeyenceBit : KeyenceWord;

            case PlcBrand.InovanceH5U:
                return area.ToUpperInvariant() switch
                {
                    "D" => InovanceDWord,
                    "R" => InovanceRWord,
                    "M" => InovanceMBit,
                    "X" or "Y" => InovanceXYBit,
                    _ => null
                };

            case PlcBrand.XinjeModbusTcp:
                return area.ToUpperInvariant() switch
                {
                    "D" => XinjeDWord,
                    "HD" => XinjeHDWord,
                    "M" => XinjeMBit,
                    "HM" => XinjeHMBit,
                    "X" or "Y" => XinjeXYBit,
                    _ => null
                };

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
        PlcBrand.InovanceH5U => InovanceWordBit,
        PlcBrand.XinjeModbusTcp => XinjeWordBit,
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
