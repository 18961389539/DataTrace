using System.Globalization;
using System.Text.RegularExpressions;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 汇川 H5U 系列 Modbus TCP 地址：
/// D（十进制字，D0~D7999，支持 D100.0 字内位）、R（十进制字，R0~R32767，支持 R100.0 字内位）、
/// M（十进制位，M0~M7999）、X/Y（八进制位，X0~X377 / Y0~Y377）。
/// </summary>
public sealed class InovanceH5UAddressParser : IAddressParser
{
    private static readonly Regex Pattern = new(
        @"^(?<area>[DMXYR])(?<offset>[0-9]+)(?:\.(?<bit>[0-9]+))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> OctalAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "X", "Y"
    };

    private static readonly HashSet<string> BitAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "M", "X", "Y"
    };

    public bool TryParse(string text, out PlcAddress address)
    {
        address = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var raw = text.Trim().ToUpperInvariant();
        var match = Pattern.Match(raw);
        if (!match.Success)
        {
            return false;
        }

        var area = match.Groups["area"].Value.ToUpperInvariant();
        var offsetText = match.Groups["offset"].Value;
        var isOctal = OctalAreas.Contains(area);
        if (!TryParseNumber(offsetText, isOctal, out var offset) || offset < 0)
        {
            return false;
        }

        var normalizedOffset = isOctal
            ? Convert.ToString(offset, 8).ToUpperInvariant()
            : offset.ToString(CultureInfo.InvariantCulture);

        var bitGroup = match.Groups["bit"];
        if (bitGroup.Success)
        {
            // 纯位区 M/X/Y 不允许再带 .bit 后缀；只有字区 D/R 支持字内位。
            if (BitAreas.Contains(area))
            {
                return false;
            }

            if (!int.TryParse(bitGroup.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bit)
                || bit < 0 || bit > 15)
            {
                return false;
            }

            address = new PlcAddress(area, offset, bit, AddressKind.Bit, $"{area}{normalizedOffset}.{bit}")
            {
                RawInput = text
            };
            return true;
        }

        var kind = BitAreas.Contains(area) ? AddressKind.Bit : AddressKind.Word;
        address = new PlcAddress(
            area,
            offset,
            kind == AddressKind.Bit ? 0 : -1,
            kind,
            $"{area}{normalizedOffset}")
        {
            RawInput = text
        };
        return true;
    }

    private static bool TryParseNumber(string text, bool octal, out int value)
    {
        value = 0;
        if (!octal)
        {
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        foreach (var ch in text)
        {
            if (ch is < '0' or > '7')
            {
                return false;
            }
        }

        try
        {
            value = Convert.ToInt32(text, 8);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
