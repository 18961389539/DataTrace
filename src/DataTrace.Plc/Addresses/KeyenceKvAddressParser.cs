using System.Text.RegularExpressions;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 基恩士 KV 系列上位链路地址：DM100、EM100、FM100、W100、SM100、SD100、D100（DM 别名）、R100、B100、MR100、LR100、CR100、X0、Y0、T0、C0。
/// </summary>
/// <remarks>
/// 上位链路命令里的设备类型直接取归一后的区名；D 仅作为现场常见写法兼容为 DM。
/// 继电器/位设备仍可解析成位地址供统一地址模型拒绝或提示，采集只接受字地址。
/// </remarks>
public sealed class KeyenceKvAddressParser : IAddressParser
{
    private static readonly Regex Pattern = new(
        @"^(?<area>DM|EM|FM|SM|SD|MR|LR|CR|ZF|W|Z|R|B|X|Y|T|C|M|L|D)(?<offset>[0-9]+)(?:\.(?<bit>[0-9]+))?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> BitAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        "MR", "LR", "CR", "R", "B", "X", "Y", "T", "C", "M", "L"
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
        if (area == "D")
        {
            area = "DM";
        }

        if (!int.TryParse(match.Groups["offset"].Value, out var offset))
        {
            return false;
        }

        var bitGroup = match.Groups["bit"];
        if (bitGroup.Success)
        {
            if (!int.TryParse(bitGroup.Value, out var bit) || bit < 0 || bit > 15)
            {
                return false;
            }

            var normalized = $"{area}{offset}.{bit}";
            address = new PlcAddress(area, offset, bit, AddressKind.Bit, normalized) { RawInput = text };
            return true;
        }

        var kind = BitAreas.Contains(area) ? AddressKind.Bit : AddressKind.Word;
        var textOut = $"{area}{offset}";
        address = new PlcAddress(area, offset, kind == AddressKind.Bit ? 0 : -1, kind, textOut)
        {
            RawInput = text
        };
        return true;
    }
}
