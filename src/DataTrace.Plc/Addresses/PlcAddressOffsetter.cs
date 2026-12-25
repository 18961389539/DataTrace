using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Codec;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 按品牌地址规则平移一个已有地址：保留区域、位号与写法风格，只改变偏移量。
/// 偏移单位跟随品牌（三菱/欧姆龙/Modbus/基恩士为字，西门子为字节）。
/// </summary>
public static class PlcAddressOffsetter
{
    public static bool TryOffset(
        PlcBrand brand,
        string? address,
        PlcDataType dataType,
        int stringLength,
        int delta,
        out string shifted,
        out string? error,
        int wordCountOverride = 0)
    {
        shifted = address?.Trim() ?? "";
        error = null;
        if (shifted.Length == 0)
        {
            return true;
        }

        var parser = AddressParsers.For(brand);
        if (!parser.TryParse(shifted, out var parsed))
        {
            error = $"地址「{shifted}」不是 {BrandName(brand)} 支持的格式";
            return false;
        }

        if (parsed.IsBit)
        {
            error = $"地址「{shifted}」是位地址，不支持按字批量偏移";
            return false;
        }

        var newOffset = (long)parsed.Offset + delta;
        if (newOffset is < int.MinValue or > int.MaxValue)
        {
            error = $"地址「{shifted}」偏移 {delta} 后超出可表示范围";
            return false;
        }

        if (brand == PlcBrand.Simulator
            && parsed.Area.Equals("MD", StringComparison.OrdinalIgnoreCase)
            && newOffset % 2 != 0)
        {
            error = $"模拟器 MD 地址「{shifted}」偏移 {delta} 后不是偶数字偏移，无法表示双字地址";
            return false;
        }

        var wordCount = wordCountOverride > 0
            ? wordCountOverride
            : Math.Max(1, ValueCodec.WordCountOf(dataType, stringLength));
        if (!PlcAddressRanges.TryValidate(
                brand, parsed.Area, (int)newOffset, wordCount, parsed.OffsetUnit, -1, false, out var rangeError))
        {
            error = $"地址「{shifted}」偏移 {delta:+#;-#;0} 后越界：{rangeError}";
            return false;
        }

        var canonical = new CanonicalPlcAddress(
            brand,
            parsed.Area,
            (int)newOffset,
            wordCount,
            AddressTypeFor(dataType),
            PlcByteOrder.BigEndian,
            parsed.Original,
            shifted,
            parsed.OffsetUnit);
        shifted = CanonicalAddressFormatter.Format(canonical);
        return true;
    }

    private static PlcAddressType AddressTypeFor(PlcDataType dataType) => dataType switch
    {
        PlcDataType.Bool => PlcAddressType.Bit,
        PlcDataType.Int32 => PlcAddressType.DoubleWord,
        PlcDataType.Float or PlcDataType.Double => PlcAddressType.Float,
        PlcDataType.String => PlcAddressType.String,
        _ => PlcAddressType.Word
    };

    private static string BrandName(PlcBrand brand) => brand switch
    {
        PlcBrand.MitsubishiMc3E => "三菱 MC 3E",
        PlcBrand.SiemensS7 => "西门子 S7",
        PlcBrand.ModbusTcp => "Modbus TCP",
        PlcBrand.OmronFins => "欧姆龙 FINS",
        PlcBrand.KeyenceKv => "基恩士 KV",
        PlcBrand.InovanceH5U => "汇川 H5U",
        PlcBrand.XinjeModbusTcp => "信捷网口 Modbus TCP",
        PlcBrand.Simulator => "模拟器",
        _ => brand.ToString()
    };
}
