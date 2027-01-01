using System.Globalization;
using System.Text.RegularExpressions;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain;

/// <summary>
/// 从采集结果汇总夹爪/压装 NG。只使用已采集到的点位值，不编造 PLC 地址。
/// </summary>
public static partial class StationNgStatistics
{
    public const string PhotoNgTimeCategory = "拍照NG时间";

    [GeneratedRegex(@"夹爪\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex GripperRegex();

    [GeneratedRegex(@"压装\s*(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex PressRegex();

    public sealed record NgHit(string Category, string Detail);

    public static IReadOnlyList<NgHit> Detect(IEnumerable<TagValue> tagValues)
    {
        var hits = new List<NgHit>();
        foreach (var tag in tagValues)
        {
            var name = tag.TagName ?? "";
            if (TryGripperNg(name, tag, out var gripper))
            {
                hits.Add(gripper);
                continue;
            }

            if (TryPressNg(name, tag, out var press))
            {
                hits.Add(press);
            }
        }

        return hits;
    }

    public static bool IsPhotoNgName(string? name)
        => !string.IsNullOrWhiteSpace(name)
           && (name.Contains("拍照NG", StringComparison.Ordinal)
               || name.Contains("夹爪", StringComparison.Ordinal) && name.Contains("NG", StringComparison.Ordinal));

    private static bool TryGripperNg(string name, TagValue tag, out NgHit hit)
    {
        hit = null!;
        var match = GripperRegex().Match(name);
        if (!match.Success)
        {
            return false;
        }

        if (!name.Contains("NG", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("拍照", StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsNgSignal(tag, photoExplain: name.Contains("说明", StringComparison.Ordinal)))
        {
            return false;
        }

        hit = new NgHit($"夹爪{match.Groups[1].Value}NG统计", FormatDetail(tag));
        return true;
    }

    private static bool TryPressNg(string name, TagValue tag, out NgHit hit)
    {
        hit = null!;
        var match = PressRegex().Match(name);
        if (!match.Success)
        {
            return false;
        }

        var resultLike = name.Contains("结果", StringComparison.Ordinal)
                         || name.Contains("NG", StringComparison.OrdinalIgnoreCase)
                         || name.Contains("拍照", StringComparison.Ordinal);
        if (!resultLike)
        {
            return false;
        }

        var photoExplain = name.Contains("说明", StringComparison.Ordinal);
        if (!IsNgSignal(tag, photoExplain))
        {
            return false;
        }

        hit = new NgHit($"压装{match.Groups[1].Value}NG统计", FormatDetail(tag));
        return true;
    }

    /// <summary>
    /// 点位表：结果 1=OK 2=NG；拍照 NG 说明「值&gt;1 有 NG，=0 无 NG」。
    /// </summary>
    public static bool IsNgSignal(TagValue tag, bool photoExplain)
    {
        if (string.Equals(tag.VerdictSnapshot, "NG", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag.VerdictSnapshot, nameof(Judgement.Ng), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (tag.NumericValue is not { } numeric)
        {
            return false;
        }

        if (photoExplain)
        {
            return numeric > 1;
        }

        return Math.Abs(numeric - 2) < 0.0001;
    }

    private static string FormatDetail(TagValue tag)
    {
        if (tag.NumericValue is { } numeric)
        {
            return numeric.ToString("0.###", CultureInfo.InvariantCulture);
        }

        return tag.TextValue ?? tag.VerdictSnapshot ?? "";
    }
}
