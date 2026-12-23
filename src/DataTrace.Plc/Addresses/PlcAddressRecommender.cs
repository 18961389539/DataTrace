using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Codec;

namespace DataTrace.Plc.Addresses;

/// <summary>推荐地址结果：可直接填入地址框的地址、占用范围与推荐依据。</summary>
public sealed record PlcAddressRecommendation(
    string Address,
    PlcAddressOccupancy Occupancy,
    string Reason)
{
    /// <summary>展示给配置人员的说明。</summary>
    public string Hint =>
        $"已推荐 {Address}：占用 {Occupancy.RangeText}，共{Occupancy.WordCount}个寄存器，{Occupancy.ByteCount}字节。{Reason}。";
}

/// <summary>
/// 下一个可用地址推荐：在当前数据类型与字符串长度下，找出不会与已有点位、固定地址、曲线区域、
/// 同 PLC 其他工站或 PLC 心跳重叠的地址。
/// </summary>
/// <remarks>
/// 规则：
/// 1. 地址框已有合法字地址时，从「当前地址占用范围之后」继续向后找，遇到已占用区域整段跳过；
/// 2. 地址框为空或写法不合法时，取该品牌示例地址所在的区域：紧接该区域已用最大地址之后，
///    区域里还没有任何占用时直接给出示例地址（如三菱 D100、西门子 DB1.DBW100、Modbus 40001）；
/// 3. 与冲突检测共用同一份占用清单（<see cref="PlcAddressConflictAnalyzer.CollectUsages"/>），
///    因此推荐结果天然不会触发冲突。
/// </remarks>
public static class PlcAddressRecommender
{
    /// <summary>
    /// 尝试推荐下一个可用地址。数据类型/字符串长度无法确定占用字数、品牌无可用地址区、
    /// 或当前区域剩余空间放不下该类型时返回 false。
    /// </summary>
    public static bool TryRecommend(
        PlcBrand brand,
        PlcDataType dataType,
        int stringLength,
        string? currentAddress,
        int? excludeTagId,
        IReadOnlyList<TagDefinition>? currentStationTags,
        Station? currentStation,
        IReadOnlyList<Station>? peerStations,
        PlcConnection? connection,
        out PlcAddressRecommendation recommendation)
        => TryRecommend(
            brand, dataType, stringLength, currentAddress, excludeTagId,
            currentStationTags, currentStation, peerStations, connection,
            reservedOccupancies: null, out recommendation);

    /// <summary>
    /// 同上，并额外跳过工程师定义的地址保留区（<paramref name="reservedOccupancies"/>）。
    /// </summary>
    public static bool TryRecommend(
        PlcBrand brand,
        PlcDataType dataType,
        int stringLength,
        string? currentAddress,
        int? excludeTagId,
        IReadOnlyList<TagDefinition>? currentStationTags,
        Station? currentStation,
        IReadOnlyList<Station>? peerStations,
        PlcConnection? connection,
        IReadOnlyList<PlcAddressOccupancy>? reservedOccupancies,
        out PlcAddressRecommendation recommendation)
    {
        recommendation = null!;

        // 与占用提示、采集契约同一套字数口径。
        if (dataType == PlcDataType.String && stringLength <= 0)
        {
            return false;
        }

        var wordCount = ValueCodec.WordCountOf(dataType, stringLength);
        if (wordCount <= 0)
        {
            return false;
        }

        var usages = PlcAddressConflictAnalyzer.CollectUsages(
            brand, excludeTagId, currentStationTags, currentStation, peerStations, connection);

        var parser = AddressParsers.For(brand);
        var trimmed = currentAddress?.Trim() ?? "";
        PlcAddress parsedCurrent = null!;
        var hasCurrent = trimmed.Length > 0
                         && parser.TryParse(trimmed, out parsedCurrent)
                         && !parsedCurrent.IsBit
                         && PlcAddressRanges.TryValidate(
                             brand, parsedCurrent.Area, parsedCurrent.Offset, length: 1,
                             parsedCurrent.OffsetUnit, parsedCurrent.BitIndex, isBit: false, out _);

        string area;
        OffsetUnit unit;
        string template;
        int baseline;
        int stride;
        PlcAddressUsage? maxUsage = null;

        if (hasCurrent)
        {
            area = parsedCurrent.Area;
            unit = parsedCurrent.OffsetUnit;
            template = trimmed;
            stride = unit == OffsetUnit.Byte ? 2 : 1;

            // 从当前地址的占用范围之后继续找；当前地址本身越界时退回按起始偏移步进。
            if (PlcAddressOccupancy.TryCompute(brand, trimmed, dataType, stringLength, out var current))
            {
                baseline = current.EndOffset + stride;
            }
            else
            {
                baseline = parsedCurrent.Offset + wordCount * stride;
            }
        }
        else
        {
            // 没有当前地址：以品牌第一条示例地址为起点，接着该区域已用最大地址往后排。
            var example = PlcAddressExamples.For(brand).FirstOrDefault();
            if (example is null || !parser.TryParse(example.Text, out var sample) || sample.IsBit)
            {
                return false;
            }

            area = sample.Area;
            unit = sample.OffsetUnit;
            template = example.Text;
            stride = unit == OffsetUnit.Byte ? 2 : 1;

            foreach (var usage in usages)
            {
                if (!SameSpace(usage.Occupancy, area, unit))
                {
                    continue;
                }

                if (maxUsage is null || usage.Occupancy.EndOffset > maxUsage.Occupancy.EndOffset)
                {
                    maxUsage = usage;
                }
            }

            baseline = maxUsage is not null
                ? maxUsage.Occupancy.EndOffset + stride
                : sample.Offset;
        }

        return TryScan(
            brand, usages, reservedOccupancies, area, unit, template, stride, wordCount, baseline,
            fromCurrent: hasCurrent, maxUsage, out recommendation);
    }

    private static bool TryScan(
        PlcBrand brand,
        IReadOnlyList<PlcAddressUsage> usages,
        IReadOnlyList<PlcAddressOccupancy>? reservedOccupancies,
        string area,
        OffsetUnit unit,
        string template,
        int stride,
        int wordCount,
        int baseline,
        bool fromCurrent,
        PlcAddressUsage? maxUsage,
        out PlcAddressRecommendation recommendation)
    {
        recommendation = null!;

        var candidateOffset = baseline;
        var skipped = 0;
        var skippedReserved = 0;
        while (true)
        {
            // 超出驱动地址空间或写法不被解析器接受：当前区域已经没有足够空间。
            if (!PlcAddressOccupancy.TryComputeAt(
                    brand, area, candidateOffset, wordCount, unit, template, out var occupancy))
            {
                return false;
            }

            // 遇到重叠就整段跳到该占用之后；可能有多个占用叠在一起，循环直到落点空闲。
            // 工程师定义的保留区同样视为不可占用。
            PlcAddressOccupancy? blocker = null;
            var blockerIsReserved = false;
            foreach (var usage in usages)
            {
                if (!occupancy.Overlaps(usage.Occupancy))
                {
                    continue;
                }

                if (blocker is null || usage.Occupancy.EndOffset > blocker.EndOffset)
                {
                    blocker = usage.Occupancy;
                    blockerIsReserved = false;
                }
            }

            if (reservedOccupancies is not null)
            {
                foreach (var reserved in reservedOccupancies)
                {
                    if (!occupancy.Overlaps(reserved))
                    {
                        continue;
                    }

                    if (blocker is null || reserved.EndOffset > blocker.EndOffset)
                    {
                        blocker = reserved;
                        blockerIsReserved = true;
                    }
                }
            }

            if (blocker is null)
            {
                recommendation = new PlcAddressRecommendation(
                    occupancy.StartText, occupancy, BuildReason(fromCurrent, skipped, maxUsage, skippedReserved));
                return true;
            }

            skipped++;
            if (blockerIsReserved)
            {
                skippedReserved++;
            }

            candidateOffset = blocker.EndOffset + stride;
        }
    }

    private static bool SameSpace(PlcAddressOccupancy occupancy, string area, OffsetUnit unit)
        => string.Equals(occupancy.Area, area, StringComparison.OrdinalIgnoreCase)
           && occupancy.OffsetUnit == unit;

    private static string BuildReason(bool fromCurrent, int skipped, PlcAddressUsage? maxUsage, int skippedReserved)
    {
        if (fromCurrent)
        {
            return skipped == 0
                ? "紧接当前地址之后"
                : skippedReserved > 0
                    ? $"紧接当前地址之后，已跳过 {skipped} 处已占用/保留区域"
                    : $"紧接当前地址之后，已跳过 {skipped} 处已占用区域";
        }

        if (maxUsage is not null)
        {
            return $"紧接已用最大地址 {maxUsage.Occupancy.EndText} 之后";
        }

        return "按品牌示例地址推荐";
    }
}
