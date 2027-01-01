using System.Globalization;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Codec;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 单点地址占用范围：起始地址 + 数据类型（+ 字符串长度）换算出占用字数、字节数、
/// 结束地址与下一个可用地址。
/// </summary>
/// <param name="StartText">起始地址（按品牌习惯格式化，如 D100、DB1.DBW100、40001）。</param>
/// <param name="EndText">最后一个寄存器地址（单寄存器时与起始相同）。</param>
/// <param name="NextText">紧接占用范围之后的下一个地址。</param>
/// <param name="WordCount">占用寄存器字数（与 <see cref="ValueCodec.WordCountOf"/> 一致）。</param>
/// <param name="ByteCount">占用字节数（每字 2 字节）。</param>
/// <param name="Area">解析器归一后的地址区（用于冲突比较）。</param>
/// <param name="StartOffset">占用起始偏移（西门子为字节，其余为字）。</param>
/// <param name="EndOffset">占用结束偏移（闭区间）。</param>
/// <param name="OffsetUnit">偏移单位。</param>
public sealed record PlcAddressOccupancy(
    string StartText,
    string EndText,
    string NextText,
    int WordCount,
    int ByteCount,
    string Area = "",
    int StartOffset = 0,
    int EndOffset = 0,
    OffsetUnit OffsetUnit = OffsetUnit.Word)
{
    /// <summary>占用范围文本：单寄存器只显示一个地址，多寄存器显示「起始～结束」。</summary>
    public string RangeText => WordCount <= 1 ? StartText : $"{StartText}～{EndText}";

    /// <summary>给配置人员看的占用说明，格式固定，便于与 PLC 监控表逐项核对。</summary>
    public string Hint => $"当前点位占用 {RangeText}，共{WordCount}个寄存器，{ByteCount}字节。建议下一个地址为 {NextText}。";

    /// <summary>两个占用范围是否落在同一地址区且存在交集（含完全包含/完全相同）。</summary>
    public bool Overlaps(PlcAddressOccupancy other)
        => string.Equals(Area, other.Area, StringComparison.OrdinalIgnoreCase)
           && OffsetUnit == other.OffsetUnit
           && StartOffset <= other.EndOffset
           && other.StartOffset <= EndOffset;

    /// <summary>两个占用范围的起止位置是否完全一致。</summary>
    public bool SameRange(PlcAddressOccupancy other)
        => string.Equals(Area, other.Area, StringComparison.OrdinalIgnoreCase)
           && OffsetUnit == other.OffsetUnit
           && StartOffset == other.StartOffset
           && EndOffset == other.EndOffset;

    /// <summary>
    /// 按品牌、起始地址、数据类型与字符串长度计算占用范围。
    /// </summary>
    /// <remarks>
    /// 复用采集契约使用的同一套口径：<see cref="AddressParsers.For"/> 解析地址、
    /// <see cref="ValueCodec.WordCountOf(PlcDataType, int)"/> 计算字数、
    /// <see cref="PlcAddressRanges.TryValidate"/> 校验范围。
    /// 位地址、非法写法、字符串长度非正或超出地址范围时返回 false，由界面决定是否展示提示。
    /// </remarks>
    public static bool TryCompute(
        PlcBrand brand,
        string? addressText,
        PlcDataType dataType,
        int stringLength,
        out PlcAddressOccupancy occupancy)
    {
        occupancy = null!;

        var trimmed = addressText?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (!AddressParsers.For(brand).TryParse(trimmed, out var address) || address.IsBit)
        {
            return false;
        }

        if (dataType == PlcDataType.String && stringLength <= 0)
        {
            return false;
        }

        var wordCount = ValueCodec.WordCountOf(dataType, stringLength);
        return TryBuild(brand, address, wordCount, out occupancy);
    }

    /// <summary>
    /// 已知字数时直接计算占用范围（例如曲线区域、握手块这类不按 <see cref="PlcDataType"/> 取字数的地址）。
    /// </summary>
    public static bool TryComputeWords(
        PlcBrand brand,
        string? addressText,
        int wordCount,
        out PlcAddressOccupancy occupancy)
    {
        occupancy = null!;

        var trimmed = addressText?.Trim() ?? "";
        if (trimmed.Length == 0 || wordCount <= 0)
        {
            return false;
        }

        if (!AddressParsers.For(brand).TryParse(trimmed, out var address) || address.IsBit)
        {
            return false;
        }

        return TryBuild(brand, address, wordCount, out occupancy);
    }

    /// <summary>
    /// 计算设备报警地址（支持 M10 等纯位、D100.3 等字内位，以及 D500 等字地址）的占用范围，供写入区冲突检测。
    /// </summary>
    public static bool TryComputeBitOrWord(
        PlcBrand brand,
        string? addressText,
        out PlcAddressOccupancy occupancy,
        out bool isBit)
    {
        occupancy = null!;
        isBit = false;
        if (!PlcAddressValidator.TryValidateBitOrWord(brand, addressText, out var address, out _))
        {
            return false;
        }

        isBit = address.IsBit;
        if (!address.IsBit)
        {
            return TryBuild(brand, address, 1, out occupancy);
        }

        var range = PlcAddressRanges.For(brand, address.Area);
        if (range is { IsBitArea: false } && brand != PlcBrand.SiemensS7)
        {
            var wordAddr = new PlcAddress(address.Area, address.Offset, -1, AddressKind.Word, $"{address.Area}{address.Offset}", address.OffsetUnit);
            return TryBuild(brand, wordAddr, 1, out occupancy);
        }

        var text = string.IsNullOrWhiteSpace(address.Original) ? $"{address.Area}{address.Offset}" : address.Original;
        occupancy = new PlcAddressOccupancy(
            text,
            text,
            text,
            WordCount: 1,
            ByteCount: 1,
            Area: address.Area,
            StartOffset: address.Offset,
            EndOffset: address.Offset,
            OffsetUnit: address.OffsetUnit);
        return true;
    }

    /// <summary>
    /// 按指定区域与起始偏移构造占用范围（推荐地址时把偏移换算成该品牌的地址写法）。
    /// </summary>
    /// <param name="brand">PLC 品牌。</param>
    /// <param name="area">解析器归一后的地址区（如 D、DB1、HOLDING、DM）。</param>
    /// <param name="startOffset">起始偏移（西门子为字节，其余为字）。</param>
    /// <param name="offsetUnit">偏移单位，需与区域一致。</param>
    /// <param name="wordCount">占用寄存器字数。</param>
    /// <param name="template">保留前缀写法的原始地址文本（如 DB1.DBW100、MW100）；非西门子品牌忽略。</param>
    public static bool TryComputeAt(
        PlcBrand brand,
        string area,
        int startOffset,
        int wordCount,
        OffsetUnit offsetUnit,
        string? template,
        out PlcAddressOccupancy occupancy)
    {
        occupancy = null!;
        if (string.IsNullOrWhiteSpace(area) || wordCount <= 0)
        {
            return false;
        }

        var address = new PlcAddress(area, startOffset, -1, AddressKind.Word, template ?? "", offsetUnit);
        return TryBuild(brand, address, wordCount, out occupancy);
    }

    /// <summary>
    /// 按起始/结束偏移构造占用范围（闭区间，结束偏移必须与起始偏移落在同一字边界）。
    /// 供内存地图合并空闲区、保留区解析与分块读取边界展示使用。
    /// </summary>
    public static bool TryCreateSpan(
        PlcBrand brand,
        string area,
        int startOffset,
        int endOffset,
        OffsetUnit offsetUnit,
        string? template,
        out PlcAddressOccupancy occupancy)
    {
        occupancy = null!;
        if (string.IsNullOrWhiteSpace(area) || endOffset < startOffset)
        {
            return false;
        }

        var stride = offsetUnit == OffsetUnit.Byte ? 2 : 1;
        var span = endOffset - startOffset;
        if (span % stride != 0)
        {
            return false;
        }

        var wordCount = span / stride + 1;
        if (!PlcAddressRanges.TryValidate(brand, area, startOffset, wordCount, offsetUnit, -1, isBit: false, out _))
        {
            return false;
        }

        var address = new PlcAddress(area, startOffset, -1, AddressKind.Word, template ?? "", offsetUnit);
        return TryBuild(brand, address, wordCount, out occupancy);
    }

    /// <summary>
    /// 把区域内的某个偏移按品牌/区域习惯格式化为地址文本（如 D105、DB1.DBW100、40001），
    /// 供内存地图的空闲区间与分块读取边界显示。
    /// </summary>
    public static string FormatOffset(
        PlcBrand brand,
        string area,
        int offset,
        OffsetUnit offsetUnit,
        string? template = null)
    {
        if (string.IsNullOrWhiteSpace(area))
        {
            return "";
        }

        var address = new PlcAddress(area, offset, -1, AddressKind.Word, template ?? "", offsetUnit);
        return Format(brand, address, offset);
    }

    private static bool TryBuild(
        PlcBrand brand,
        PlcAddress address,
        int wordCount,
        out PlcAddressOccupancy occupancy)
    {
        occupancy = null!;
        if (wordCount <= 0)
        {
            return false;
        }

        // 与 StationAcquisitionContract / PlcAddressRanges 一致：西门子偏移按字节、其余按字。
        if (!PlcAddressRanges.TryValidate(
                brand, address.Area, address.Offset, wordCount,
                address.OffsetUnit, address.BitIndex, isBit: false, out _))
        {
            return false;
        }

        var stride = address.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        var lastOffset = address.Offset + (wordCount - 1) * stride;
        var nextOffset = address.Offset + wordCount * stride;
        occupancy = new PlcAddressOccupancy(
            Format(brand, address, address.Offset),
            Format(brand, address, lastOffset),
            Format(brand, address, nextOffset),
            wordCount,
            wordCount * 2,
            address.Area,
            address.Offset,
            lastOffset,
            address.OffsetUnit);
        return true;
    }

    private static string Format(PlcBrand brand, PlcAddress address, int offset) => brand switch
    {
        PlcBrand.ModbusTcp => FormatModbus(address.Area, offset),
        PlcBrand.SiemensS7 => FormatSiemens(address, offset),
        PlcBrand.OmronFins => FormatOmron(address.Area, offset),
        // 基恩士 KV 上位链路把 D 归一成 DM 才交给驱动；现场习惯仍写 D100，内存地图同样按 D 展示。
        PlcBrand.KeyenceKv => FormatKeyence(address.Area, offset),
        PlcBrand.InovanceH5U or PlcBrand.XinjeModbusTcp => FormatInovance(address.Area, offset),
        _ => FormatMitsubishiLike(address.Area, offset)
    };

    private static string FormatInovance(string area, int offset)
    {
        var key = area.ToUpperInvariant();
        var number = key is "X" or "Y"
            ? Convert.ToString(offset, 8).ToUpperInvariant()
            : offset.ToString(CultureInfo.InvariantCulture);
        return $"{key}{number}";
    }

    private static string FormatKeyence(string area, int offset)
    {
        var prefix = area.Equals("DM", StringComparison.OrdinalIgnoreCase) ? "D" : area.ToUpperInvariant();
        return $"{prefix}{offset.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>三菱（及模拟器的 D/W 等区）：W/X/Y/B/SB/SW 的偏移是十六进制，其余十进制。</summary>
    private static string FormatMitsubishiLike(string area, int offset)
    {
        if (area.Equals("MD", StringComparison.OrdinalIgnoreCase))
        {
            // 模拟器的 MD 索引在解析时已乘 2；偶数偏移还原成 MD 号，奇数偏移用 MW 表示。
            return offset % 2 == 0
                ? $"MD{(offset / 2).ToString(CultureInfo.InvariantCulture)}"
                : $"MW{offset.ToString(CultureInfo.InvariantCulture)}";
        }

        if (area.Equals("MW", StringComparison.OrdinalIgnoreCase))
        {
            return $"MW{offset.ToString(CultureInfo.InvariantCulture)}";
        }

        return IsMitsubishiHexArea(area)
            ? $"{area}{offset.ToString("X", CultureInfo.InvariantCulture)}"
            : $"{area}{offset.ToString(CultureInfo.InvariantCulture)}";
    }

    private static bool IsMitsubishiHexArea(string area)
        => area.Equals("X", StringComparison.OrdinalIgnoreCase)
           || area.Equals("Y", StringComparison.OrdinalIgnoreCase)
           || area.Equals("B", StringComparison.OrdinalIgnoreCase)
           || area.Equals("W", StringComparison.OrdinalIgnoreCase)
           || area.Equals("SB", StringComparison.OrdinalIgnoreCase)
           || area.Equals("SW", StringComparison.OrdinalIgnoreCase);

    /// <summary>欧姆龙：解析器会把 D/W/H/A 归一为 DM/WR/HR/AR，展示时还原成现场习惯写法。</summary>
    private static string FormatOmron(string area, int offset)
    {
        var number = offset.ToString(CultureInfo.InvariantCulture);
        return area.ToUpperInvariant() switch
        {
            "DM" => $"D{number}",
            "WR" => $"W{number}",
            "HR" => $"H{number}",
            "AR" => $"A{number}",
            _ => $"{area}{number}"
        };
    }

    /// <summary>Modbus：保持寄存器 40001+偏移、输入寄存器 30001+偏移。</summary>
    private static string FormatModbus(string area, int offset) => area.ToUpperInvariant() switch
    {
        "HOLDING" => (40001 + offset).ToString(CultureInfo.InvariantCulture),
        "INPUT" => (30001 + offset).ToString(CultureInfo.InvariantCulture),
        "DISCRETE" => (10001 + offset).ToString(CultureInfo.InvariantCulture),
        "COIL" => (1 + offset).ToString(CultureInfo.InvariantCulture),
        "MW" => $"MW{offset.ToString(CultureInfo.InvariantCulture)}",
        "D" => $"D{offset.ToString(CultureInfo.InvariantCulture)}",
        _ => offset.ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>
    /// 西门子：地址偏移按字节计。沿用用户输入的前缀写法（DB1.DBW / DB1.DBD / MW 等），
    /// 只替换末尾偏移数字，使「建议下一个地址」与起始地址保持同一种写法。
    /// </summary>
    private static string FormatSiemens(PlcAddress address, int offset)
    {
        var number = offset.ToString(CultureInfo.InvariantCulture);
        var original = address.Original?.Trim().ToUpperInvariant() ?? "";
        var digitStart = original.Length;
        while (digitStart > 0 && char.IsDigit(original[digitStart - 1]))
        {
            digitStart--;
        }

        if (digitStart < original.Length)
        {
            var prefix = original[..digitStart];
            // 占用是按「字寄存器」算的，DBD/MD 这类双字前缀按字展示成 DBW/MW，避免把 2 个字说成 2 个双字。
            if (prefix.EndsWith('D'))
            {
                prefix = prefix[..^1] + "W";
            }

            return prefix + number;
        }

        return address.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
            ? $"{address.Area}.DBW{number}"
            : $"{address.Area}{number}";
    }
}
