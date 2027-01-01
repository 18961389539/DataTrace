using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain;

/// <summary>
/// 托盘穴位约定。产品位数可配置：1 表示单件线，8 表示本线 L1–L4 / R1–R4。
/// </summary>
public static class CavityLayout
{
    public const int MinCount = 1;
    public const int MaxCount = 16;
    public const int EightCavityCount = 8;

    private static readonly string[] EightCavityLabels = ["L1", "L2", "L3", "L4", "R1", "R2", "R3", "R4"];

    public static int NormalizeCount(int positionCount)
        => Math.Clamp(positionCount <= 0 ? MinCount : positionCount, MinCount, MaxCount);

    public static int NormalizeIndex(int positionIndex, int positionCount)
    {
        var count = NormalizeCount(positionCount);
        return positionIndex >= MinCount && positionIndex <= count ? positionIndex : MinCount;
    }

    public static string Label(int positionIndex, int positionCount)
    {
        if (positionIndex <= 0)
        {
            return "工站级";
        }

        if (NormalizeCount(positionCount) == EightCavityCount && positionIndex is >= 1 and <= EightCavityCount)
        {
            return EightCavityLabels[positionIndex - 1];
        }

        return positionCount <= 1 ? "产品" : $"穴位{positionIndex}";
    }

    public static string DefaultName(int positionIndex, int positionCount)
        => Label(positionIndex, positionCount);

    /// <summary>
    /// 单件流水号：年月日时分 + 托盘号 + 穴位标签。示例 <c>2026122115251006L1</c>。
    /// 单件线没有穴位后缀，仍带时间与托盘号，便于和多穴位线共用查询。
    /// </summary>
    public static string PieceSerial(DateTime businessTime, string? palletCode, int positionIndex, int positionCount)
    {
        var stamp = businessTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
        var pallet = (palletCode ?? "").Trim();
        if (NormalizeCount(positionCount) <= 1)
        {
            return stamp + pallet;
        }

        return stamp + pallet + Label(positionIndex, positionCount);
    }

    public static bool IsResultTag(TagDefinition tag)
        => tag.Purpose == TagPurpose.DiscreteResult
           || tag.EvaluationMode == TagEvaluationMode.StatusCodeMap
           || tag.Name.Contains("结果", StringComparison.Ordinal);
}

/// <summary>缺地址时的可识别占位，不编造真实 PLC 地址。</summary>
public static class PlaceholderAddress
{
    public const string Token = "占位待确认";
    public const string Remark = "占位，待客户补齐";

    public static bool IsPlaceholder(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var text = address.Trim();
        return text.Contains("占位", StringComparison.Ordinal)
               || string.Equals(text, Token, StringComparison.OrdinalIgnoreCase);
    }
}
