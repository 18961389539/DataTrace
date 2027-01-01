using System.Globalization;
using DataTrace.Domain.Entities;

namespace DataTrace.Domain;

/// <summary>
/// 识别需要记 PLC 变更履历的限值/工艺参数点位。
/// 软件里改配方限值走配置修订历史，不是这件事。
/// </summary>
public static class PlcParameterWatch
{
    private static readonly string[] NamedParameters =
    [
        "管道温度",
        "点胶量",
        "点胶速度",
        "点胶料号"
    ];

    public static bool ShouldTrack(TagDefinition tag)
    {
        if (!tag.Enabled || tag.Source != Enums.TagDataSource.Plc)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(tag.Address) || PlaceholderAddress.IsPlaceholder(tag.Address))
        {
            return false;
        }

        return ShouldTrack(tag.Name);
    }

    public static bool ShouldTrack(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.Contains("上限", StringComparison.Ordinal) || name.Contains("下限", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var parameter in NamedParameters)
        {
            if (name.Contains(parameter, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string FormatValue(double? numeric, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text.Trim();
        }

        return numeric is { } value
            ? value.ToString("0.######", CultureInfo.InvariantCulture)
            : "";
    }

    public static bool ValuesEqual(string? left, string? right)
        => string.Equals((left ?? "").Trim(), (right ?? "").Trim(), StringComparison.Ordinal);
}
