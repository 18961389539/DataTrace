using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 某品牌的一条地址示例。
/// </summary>
/// <param name="Text">可直接填进配置的地址文本（如 D100、DB1.DBW100）。</param>
/// <param name="Area">该示例实际落入的地址区（按解析器归一后的名字，如欧姆龙 D100 归到 DM）。</param>
/// <param name="Note">可选的寄存器类型说明（如 Modbus 的「保持寄存器」）。</param>
public sealed record PlcAddressExample(string Text, string Area, string? Note = null)
{
    /// <summary>展示给用户的文本：需要说明寄存器类型时拼成「40001（保持寄存器）」。</summary>
    public string Display => string.IsNullOrWhiteSpace(Note) ? Text : $"{Text}（{Note}）";
}

/// <summary>
/// 按 PLC 品牌动态生成地址示例。
/// </summary>
/// <remarks>
/// 示例不是手写的固定文案：每个候选项都必须先被该品牌对应的解析器
/// （<see cref="AddressParsers.For"/>）解析成字地址，并且通过
/// <see cref="PlcAddressRanges.TryValidate"/> 的范围校验，才会出现在提示里。
/// 这样品牌支持或驱动语法一旦收窄，界面与校验报错都不会再提示驱动读不了的地址。
/// </remarks>
public static class PlcAddressExamples
{
    /// <summary>示例统一使用 100 号偏移，贴近现场常用地址。</summary>
    private const int SampleOffset = 100;

    /// <summary>
    /// 该品牌可用的字地址示例（驱动解析不出、是位地址或超出范围的候选会被自动剔除）。
    /// </summary>
    public static IReadOnlyList<PlcAddressExample> For(PlcBrand brand)
    {
        (string Area, string Text, string? Note)[] candidates = brand switch
        {
            PlcBrand.MitsubishiMc3E =>
            [
                ("D", $"D{SampleOffset}", null),
                ("W", $"W{SampleOffset}", null),
                ("R", $"R{SampleOffset}", null),
                ("ZR", $"ZR{SampleOffset}", null)
            ],
            PlcBrand.Simulator =>
            [
                ("D", $"D{SampleOffset}", null),
                ("W", $"W{SampleOffset}", null),
                ("R", $"R{SampleOffset}", null),
                ("ZR", $"ZR{SampleOffset}", null),
                ("MD", $"MD{SampleOffset}", null),
                ("MW", $"MW{SampleOffset}", null)
            ],
            PlcBrand.SiemensS7 =>
            [
                ("DB1", $"DB1.DBW{SampleOffset}", null),
                ("DB1", $"DB1.DBD{SampleOffset}", null),
                ("M", $"MW{SampleOffset}", null)
            ],
            PlcBrand.ModbusTcp =>
            [
                ("HOLDING", "40001", "保持寄存器"),
                ("INPUT", "30001", "输入寄存器"),
                ("MW", "MW5000", "汇川中型 PLC 保持寄存器"),
                ("D", "D3000", "汇川 Easy 系列保持寄存器")
            ],
            PlcBrand.OmronFins =>
            [
                ("DM", $"D{SampleOffset}", null),
                ("CIO", $"CIO{SampleOffset}", null),
                ("WR", $"W{SampleOffset}", null),
                ("HR", $"H{SampleOffset}", null)
            ],
            PlcBrand.KeyenceKv =>
            [
                ("DM", $"DM{SampleOffset}", null),
                ("EM", $"EM{SampleOffset}", null),
                ("W", $"W{SampleOffset}", null),
                ("FM", $"FM{SampleOffset}", null)
            ],
            PlcBrand.InovanceH5U =>
            [
                ("D", $"D{SampleOffset}", null),
                ("R", $"R{SampleOffset}", null)
            ],
            PlcBrand.XinjeModbusTcp =>
            [
                ("D", $"D{SampleOffset}", null),
                ("HD", $"HD{SampleOffset}", null)
            ],
            _ => []
        };

        var parser = AddressParsers.For(brand);
        var examples = new List<PlcAddressExample>(candidates.Length);
        foreach (var (area, text, note) in candidates)
        {
            if (IsReadableWordAddress(brand, parser, area, text))
            {
                examples.Add(new PlcAddressExample(text, area, note));
            }
        }

        return examples;
    }

    /// <summary>把该品牌的示例拼成一行展示文本：D100、W100、R100、ZR100。</summary>
    public static string Describe(PlcBrand brand)
        => string.Join("、", For(brand).Select(example => example.Display));

    /// <summary>
    /// 该品牌适用于 PLC 设备报警（支持位地址或字内位）的示例集合，均经过真实解析器与范围校验。
    /// </summary>
    public static IReadOnlyList<PlcAddressExample> ForBits(PlcBrand brand)
    {
        (string Area, string Text, string? Note)[] candidates = brand switch
        {
            PlcBrand.MitsubishiMc3E =>
            [
                ("M", "M10", null),
                ("D", "D100.3", "字内位"),
                ("X", "X0", null)
            ],
            PlcBrand.Simulator =>
            [
                ("M", "M10", null),
                ("D", "D100.3", "字内位")
            ],
            PlcBrand.SiemensS7 =>
            [
                ("DB1", "DB1.DBX0.0", null),
                ("M", "M0.0", null),
                ("I", "I0.0", null)
            ],
            PlcBrand.ModbusTcp =>
            [
                ("COIL", "0x00010", "线圈"),
                ("DISCRETE", "1x00010", "离散输入")
            ],
            PlcBrand.OmronFins =>
            [
                ("CIO", "CIO0.0", null),
                ("DM", "D100.0", "字内位"),
                ("WR", "W0.0", null)
            ],
            PlcBrand.KeyenceKv =>
            [
                ("MR", "MR100", null),
                ("DM", "DM100.0", "字内位"),
                ("R", "R0", null)
            ],
            PlcBrand.InovanceH5U =>
            [
                ("M", "M10", null),
                ("D", "D100.3", "字内位"),
                ("X", "X0", null),
                ("Y", "Y0", null)
            ],
            PlcBrand.XinjeModbusTcp =>
            [
                ("M", "M10", null),
                ("D", "D100.3", "字内位"),
                ("HD", "HD100.0", "字内位"),
                ("X", "X0", null),
                ("Y", "Y0", null)
            ],
            _ => []
        };

        var parser = AddressParsers.For(brand);
        var examples = new List<PlcAddressExample>(candidates.Length);
        foreach (var (area, text, note) in candidates)
        {
            if (PlcAddressValidator.TryValidateBitOrWord(brand, text, out var parsed, out _)
                && string.Equals(parsed.Area, area, StringComparison.OrdinalIgnoreCase))
            {
                examples.Add(new PlcAddressExample(text, area, note));
            }
        }

        return examples;
    }

    /// <summary>把该品牌的报警位地址示例拼成一行展示文本：M10、D100.3（字内位）、X0。</summary>
    public static string DescribeBits(PlcBrand brand)
        => string.Join("、", ForBits(brand).Select(example => example.Display));

    /// <summary>校验报错里使用的品牌简称（西门子请写……）。</summary>
    public static string BrandName(PlcBrand brand) => brand switch
    {
        PlcBrand.Simulator => "模拟器",
        PlcBrand.MitsubishiMc3E => "三菱",
        PlcBrand.SiemensS7 => "西门子",
        PlcBrand.ModbusTcp => "Modbus",
        PlcBrand.OmronFins => "欧姆龙",
        PlcBrand.KeyenceKv => "基恩士 KV",
        PlcBrand.InovanceH5U => "汇川 H5U",
        PlcBrand.XinjeModbusTcp => "信捷",
        _ => brand.ToString()
    };

    /// <summary>地址解析失败时的提示句：品牌 + 驱动认可的示例。</summary>
    public static string HintText(PlcBrand brand)
    {
        var description = Describe(brand);
        return description.Length == 0
            ? "请写该品牌驱动支持的字地址"
            : $"{BrandName(brand)}请写 {description} 这类字地址";
    }

    /// <summary>
    /// 位地址被拒绝时的提示：给出该品牌的一个可用字地址，并说明 Bool 的判定约定。
    /// </summary>
    public static string BitHint(PlcBrand brand)
    {
        var examples = For(brand);
        var sample = brand switch
        {
            PlcBrand.ModbusTcp => examples.FirstOrDefault(example => example.Area == "HOLDING")?.Text,
            PlcBrand.OmronFins => examples.FirstOrDefault(example => example.Area == "DM")?.Text,
            PlcBrand.KeyenceKv => examples.FirstOrDefault(example => example.Area == "DM")?.Text,
            _ => examples.FirstOrDefault()?.Text
        };
        var guided = sample is null ? "（非 0 即 true）" : $"（如 {sample}，非 0 即 true）";
        return brand switch
        {
            PlcBrand.ModbusTcp => $"Bool 请改用保持寄存器字地址{guided}",
            PlcBrand.OmronFins => $"Bool 请改用 DM 字地址{guided}",
            PlcBrand.KeyenceKv => $"Bool 请改用 DM 字地址{guided}",
            _ => $"Bool 请改用字地址{guided}"
        };
    }

    /// <summary>
    /// 该品牌的一条位地址示例（供统一地址解析器在报错时提示位写法）。
    /// 同样经过解析器与范围校验；品牌没有位区域时返回 null。
    /// </summary>
    public static string? BitExample(PlcBrand brand)
    {
        var candidates = brand switch
        {
            PlcBrand.SiemensS7 => new[] { "DB1.DBX0.0", "M0.0" },
            PlcBrand.ModbusTcp => new[] { "0x1", "10001" },
            PlcBrand.OmronFins => new[] { "CIO0.0", "D100.3" },
            PlcBrand.Simulator => new[] { "D100.3" },
            PlcBrand.MitsubishiMc3E => new[] { "D100.3", "M100" },
            PlcBrand.KeyenceKv => new[] { "R100", "MR100" },
            _ => Array.Empty<string>()
        };

        var parser = AddressParsers.For(brand);
        foreach (var text in candidates)
        {
            if (!parser.TryParse(text, out var address) || !address.IsBit)
            {
                continue;
            }

            if (PlcAddressRanges.TryValidate(
                    brand, address.Area, address.Offset, length: 1,
                    address.OffsetUnit, address.BitIndex, isBit: true, out _))
            {
                return text;
            }
        }

        return null;
    }

    private static bool IsReadableWordAddress(PlcBrand brand, IAddressParser parser, string expectedArea, string text)
    {
        // 1. 必须是该品牌解析器认得、且解析为字地址（非位地址）的写法。
        if (!parser.TryParse(text, out var address) || address.IsBit)
        {
            return false;
        }

        // 2. 解析后的区域必须是候选项声明的那个区（防止归一后落到别的区）。
        if (!string.Equals(address.Area, expectedArea, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // 3. 读计划只收落在品牌协议地址范围内的字地址，按 1 字长度校验。
        return PlcAddressRanges.TryValidate(
            brand, address.Area, address.Offset, length: 1,
            address.OffsetUnit, address.BitIndex, isBit: false, out _);
    }
}
