using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Collector;

/// <summary>
/// 多穴位在位判定：首站固定满穴；后站结果为 0、缺失或测量全空视为已剔除。
/// </summary>
public static class CavityPresence
{
    public static void Apply(Station station, DecodedStationSample decoded)
    {
        if (station.PositionCount <= 1)
        {
            return;
        }

        decoded.Occupied[0] = true;
        if (station.IsFirstStation)
        {
            for (var pos = 1; pos <= station.PositionCount; pos++)
            {
                decoded.Occupied[pos] = true;
            }

            return;
        }

        for (var pos = 1; pos <= station.PositionCount; pos++)
        {
            decoded.Occupied[pos] = decoded.Occupied[pos] && !IsRemoved(station, decoded, pos);
        }
    }

    public static bool IsRemoved(Station station, DecodedStationSample decoded, int positionIndex)
    {
        var tags = station.Tags.Where(tag => tag.Enabled && tag.PositionIndex == positionIndex).ToList();
        if (tags.Count == 0)
        {
            return true;
        }

        var resultTags = tags.Where(CavityLayout.IsResultTag).ToList();
        if (resultTags.Count > 0)
        {
            var anyPresent = resultTags.Any(tag => IsPresentResult(decoded, tag));
            if (!anyPresent)
            {
                return true;
            }
        }

        var measurements = tags.Where(tag => !CavityLayout.IsResultTag(tag)).ToList();
        if (measurements.Count > 0 && measurements.All(tag => IsEmpty(decoded, tag)))
        {
            return resultTags.Count == 0 || resultTags.All(tag => !IsPresentResult(decoded, tag));
        }

        return false;
    }

    private static bool IsPresentResult(DecodedStationSample decoded, TagDefinition tag)
    {
        if (!decoded.Tags.TryGetValue(tag.Id, out var sample))
        {
            return false;
        }

        if (sample.Numeric is { } numeric && double.IsFinite(numeric))
        {
            // 1=OK，2=NG；0 或其他空码视为该件已不在托盘上。
            return numeric is 1 or 2;
        }

        var text = sample.Text?.Trim();
        return text is "1" or "2" or "OK" or "NG";
    }

    private static bool IsEmpty(DecodedStationSample decoded, TagDefinition tag)
    {
        if (!decoded.Tags.TryGetValue(tag.Id, out var sample))
        {
            return true;
        }

        if (sample.Numeric is { } numeric && double.IsFinite(numeric))
        {
            return false;
        }

        return string.IsNullOrWhiteSpace(sample.Text);
    }
}
