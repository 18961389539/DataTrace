using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 品牌无关的统一解析入口：把各品牌文本解析成同一个强类型结构。
/// 类型必须显式声明才能从字提升为双字/浮点/字符串；位地址不会被悄悄当成字地址。
/// </summary>
public static class CanonicalAddressParser
{
    public static bool TryParse(PlcBrand brand, string? text, out CanonicalPlcAddress address, out string? error)
        => TryParseCore(brand, text, null, null, out address, out error);

    public static bool TryParse(
        PlcBrand brand, string? text, PlcAddressType expected,
        out CanonicalPlcAddress address, out string? error)
        => TryParseCore(brand, text, expected, null, out address, out error);

    /// <summary>字符串地址必须给出字符长度，因为寄存器字数由长度决定。</summary>
    public static bool TryParse(
        PlcBrand brand, string? text, PlcAddressType expected, int stringLength,
        out CanonicalPlcAddress address, out string? error)
        => TryParseCore(brand, text, expected, stringLength, out address, out error);

    private static bool TryParseCore(
        PlcBrand brand,
        string? text,
        PlcAddressType? expected,
        int? stringLength,
        out CanonicalPlcAddress address,
        out string? error)
    {
        address = null!;
        error = null;
        var raw = text ?? "";
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            error = "地址不能为空";
            return false;
        }

        if (!AddressParsers.For(brand).TryParse(trimmed, out var parsed))
        {
            error = $"品牌 {brand} 无法解析地址 {trimmed}，{Examples(brand)}";
            return false;
        }

        var inferred = parsed.IsBit ? PlcAddressType.Bit : InferNonBitType(brand, parsed, trimmed);
        PlcAddressType dataType;
        if (expected is null)
        {
            dataType = inferred;
        }
        else
        {
            dataType = expected.Value;
            if (dataType == PlcAddressType.Bit && !parsed.IsBit)
            {
                error = $"{trimmed} 是字地址，不能按位读取；请写成 D100.3、DB1.DBX0.0 这类明确的位地址";
                return false;
            }

            if (dataType != PlcAddressType.Bit && parsed.IsBit)
            {
                error = $"{trimmed} 是位地址，不能按字、双字、浮点或字符串读取；请改用字地址";
                return false;
            }

            if (dataType == PlcAddressType.String && (stringLength ?? 0) <= 0)
            {
                error = "字符串地址必须给出大于 0 的字符长度";
                return false;
            }

            // 字符串起点本来就是字地址，长度由调用方显式给出，不受位/字的隐式提升规则约束；
            // 但位地址绝不能按字符串读，上面的分支已经拦掉。
            var compatible = dataType == PlcAddressType.String
                ? inferred is PlcAddressType.Word or PlcAddressType.DoubleWord or PlcAddressType.Float
                : inferred.CanReinterpret(dataType);
            if (!compatible)
            {
                error = $"地址 {trimmed} 的类型是 {inferred}，不能隐式当作 {dataType}；请显式改写地址或修正点位类型";
                return false;
            }
        }

        var length = dataType == PlcAddressType.String
            ? Math.Max(1, (stringLength!.Value + 1) / 2)
            : dataType == PlcAddressType.Bit ? 1 : dataType.FixedWordCount();

        if (!PlcAddressRanges.TryValidate(
                brand, parsed.Area, parsed.Offset, length,
                parsed.OffsetUnit, parsed.BitIndex, parsed.IsBit, out error))
        {
            return false;
        }

        address = new CanonicalPlcAddress(
            brand,
            parsed.Area,
            parsed.Offset,
            length,
            dataType,
            PlcCapabilities.For(brand).ByteOrder,
            parsed.Original,
            raw,
            parsed.OffsetUnit,
            parsed.BitIndex);
        return true;
    }

    /// <summary>
    /// 未显式声明类型时只按地址文本里已有的宽度标记推断，绝不把普通字地址猜成浮点。
    /// </summary>
    private static PlcAddressType InferNonBitType(PlcBrand brand, PlcAddress parsed, string text)
    {
        if (brand is PlcBrand.SiemensS7 or PlcBrand.Simulator)
        {
            var upper = text.ToUpperInvariant().Replace(" ", "");
            if (upper.Contains("DBD") || upper.Contains("MD"))
            {
                return PlcAddressType.DoubleWord;
            }
        }

        return PlcAddressType.Word;
    }

    private static string Examples(PlcBrand brand)
    {
        // 字地址示例与统一校验共用同一份动态生成结果；位地址示例也按品牌校验后再给出。
        var description = PlcAddressExamples.Describe(brand);
        var bitExample = PlcAddressExamples.BitExample(brand);
        var parts = new List<string>();
        if (description.Length > 0)
        {
            parts.Add(description);
        }

        if (bitExample is not null)
        {
            parts.Add(bitExample);
        }

        return parts.Count == 0 ? "请写该品牌驱动支持的地址" : $"请写 {string.Join("、", parts)} 这类地址";
    }
}
