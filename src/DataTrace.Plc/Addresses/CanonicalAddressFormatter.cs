using System.Globalization;
using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Addresses;

/// <summary>按品牌规则从结构化字段重建标准化地址文本，不依赖解析器传下来的写法。</summary>
public static class CanonicalAddressFormatter
{
    private static readonly HashSet<string> MitsubishiHexAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "X", "Y", "B", "W", "SB", "SW"
    };

    public static string Format(CanonicalPlcAddress address) => address.Brand switch
    {
        PlcBrand.SiemensS7 => Siemens(address),
        PlcBrand.ModbusTcp => Modbus(address),
        PlcBrand.OmronFins => Omron(address),
        PlcBrand.KeyenceKv => Keyence(address),
        PlcBrand.InovanceH5U => Inovance(address),
        PlcBrand.XinjeModbusTcp => Xinje(address),
        PlcBrand.Simulator => Simulator(address),
        _ => Mitsubishi(address)
    };

    private static string Siemens(CanonicalPlcAddress a)
    {
        var kind = a.DataType switch
        {
            PlcAddressType.Bit => "X",
            PlcAddressType.DoubleWord or PlcAddressType.Float => "D",
            _ => "W"
        };

        if (a.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase))
        {
            var text = $"{a.Area}.DB{kind}{a.Offset}";
            return a.IsBit && a.BitIndex >= 0 ? $"{text}.{a.BitIndex}" : text;
        }

        var prefix = a.DataType switch
        {
            PlcAddressType.DoubleWord or PlcAddressType.Float => "D",
            _ => "W"
        };
        var absolute = $"{a.Area}{prefix}{a.Offset}";
        return a.IsBit && a.BitIndex >= 0 ? $"{a.Area}{a.Offset}.{a.BitIndex}" : absolute;
    }

    private static string Modbus(CanonicalPlcAddress a)
    {
        var baseAddress = a.Area switch
        {
            "HOLDING" => 40001,
            "INPUT" => 30001,
            "DISCRETE" => 10001,
            "COIL" => 1,
            "MW" or "D" => -1,
            _ => 0
        };
        if (baseAddress < 0)
        {
            return $"{a.Area}{a.Offset.ToString(CultureInfo.InvariantCulture)}";
        }

        return (baseAddress + a.Offset).ToString("D5", CultureInfo.InvariantCulture);
    }

    private static string Omron(CanonicalPlcAddress a)
    {
        var text = $"{a.Area}{a.Offset}";
        return a.IsBit && a.BitIndex >= 0 ? $"{text}.{a.BitIndex}" : text;
    }

    private static string Keyence(CanonicalPlcAddress a)
    {
        var text = $"{a.Area.ToUpperInvariant()}{a.Offset.ToString(CultureInfo.InvariantCulture)}";
        return a.IsBit && a.BitIndex >= 0 ? $"{text}.{a.BitIndex}" : text;
    }

    private static string Inovance(CanonicalPlcAddress a)
    {
        var area = a.Area.ToUpperInvariant();
        var number = area is "X" or "Y"
            ? Convert.ToString(a.Offset, 8).ToUpperInvariant()
            : a.Offset.ToString(CultureInfo.InvariantCulture);
        var text = $"{area}{number}";
        return a.IsBit && a.BitIndex >= 0 && area is "D" or "R"
            ? $"{text}.{a.BitIndex}"
            : text;
    }

    private static string Xinje(CanonicalPlcAddress a)
    {
        var area = a.Area.ToUpperInvariant();
        var number = area is "X" or "Y"
            ? Convert.ToString(a.Offset, 8).ToUpperInvariant()
            : a.Offset.ToString(CultureInfo.InvariantCulture);
        var text = $"{area}{number}";
        return a.IsBit && a.BitIndex >= 0 && area is "D" or "HD"
            ? $"{text}.{a.BitIndex}"
            : text;
    }

    private static string Simulator(CanonicalPlcAddress a)
    {
        if (a.Area.Equals("MD", StringComparison.OrdinalIgnoreCase))
        {
            return $"MD{a.Offset / 2}";
        }

        return Mitsubishi(a);
    }

    private static string Mitsubishi(CanonicalPlcAddress a)
    {
        var number = MitsubishiHexAreas.Contains(a.Area)
            ? a.Offset.ToString("X", CultureInfo.InvariantCulture)
            : a.Offset.ToString(CultureInfo.InvariantCulture);
        var text = $"{a.Area}{number}";
        return a.IsBit && a.BitIndex >= 0 ? $"{text}.{a.BitIndex}" : text;
    }
}
