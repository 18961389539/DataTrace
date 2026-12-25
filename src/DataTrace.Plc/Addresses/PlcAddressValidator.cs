using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Addresses;

/// <summary>
/// 配置期地址校验：把"只有采集时才暴露"的坏地址挡在保存之前。
/// </summary>
/// <remarks>
/// 最典型的是位地址：三菱的 M100、欧姆龙的 CIO0.0、Modbus 的线圈/离散量、西门子的 DB1.DBX0.0
/// 都能被解析器认出来，但读计划只收字地址，位地址会被<b>静默丢弃</b> ——
/// 采集时该点位读回 0、Bool 永远为 false，现场看到的是"值不对"而不是"配错了"。
/// 这里明确拒绝，并直接告诉用户该改成什么写法。
/// </remarks>
public static class PlcAddressValidator
{
    /// <summary>校验地址文本，失败时 <paramref name="error"/> 是可直接展示给用户的中文原因。</summary>
    public static bool TryValidate(PlcBrand brand, string? text, out string? error)
        => TryValidate(brand, text, out _, out error);

    /// <summary>校验地址文本并返回解析结果。</summary>
    public static bool TryValidate(PlcBrand brand, string? text, out PlcAddress address, out string? error)
        => TryValidateCore(brand, text, allowBitAddress: false, out address, out error);

    /// <summary>校验位或字地址（设备报警地址允许位地址如 M10、D100.3、DB1.DBX0.0、0x00010 或单字地址）。</summary>
    public static bool TryValidateBitOrWord(PlcBrand brand, string? text, out PlcAddress address, out string? error)
        => TryValidateCore(brand, text, allowBitAddress: true, out address, out error);

    private static bool TryValidateCore(
        PlcBrand brand,
        string? text,
        bool allowBitAddress,
        out PlcAddress address,
        out string? error)
    {
        address = null!;
        error = null;

        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "地址不能为空";
            return false;
        }

        if (!AddressParsers.For(brand).TryParse(trimmed, out address))
        {
            // 示例由 PlcAddressExamples 按该品牌驱动实际支持的语法动态生成，避免提示读不了的地址。
            error = $"地址写法不对，{PlcAddressExamples.HintText(brand)}";
            return false;
        }

        if (address.IsBit && !allowBitAddress)
        {
            error = $"位地址暂不支持，{PlcAddressExamples.BitHint(brand)}";
            return false;
        }

        // 超出品牌地址空间的写法（如 D70000）同样禁止保存：采集侧按范围校验会直接拒读。
        if (!PlcAddressRanges.TryValidate(
                brand, address.Area, address.Offset, length: 1, address.OffsetUnit,
                address.BitIndex, isBit: address.IsBit, out var rangeError))
        {
            error = $"地址超出驱动支持范围：{rangeError}";
            return false;
        }

        return true;
    }
}
