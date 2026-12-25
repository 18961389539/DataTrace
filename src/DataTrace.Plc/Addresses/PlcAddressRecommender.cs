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

    /// <summary>
    /// 推荐下一个可用的 PLC 设备报警位/字地址（支持纯位 M10/MR100/0x00010、字内位 D500.0/CIO0.0、西门子字节位 DB1.DBX0.0）。
    /// 当站内已有报警且地址合法时，从当前/最后一条报警位紧接着向后找（含自动位进位，如 D500.15 → D501.0、DB1.DBX0.7 → DB1.DBX1.0）；
    /// 当站内还没有位报警时，从该品牌首选位地址示例（如三菱 M10、西门子 DB1.DBX0.0）开始查找首个无冲突地址。
    /// </summary>
    public static bool TryRecommendAlarmAddress(
        PlcBrand brand,
        string? anchorAddress,
        int? excludeAlarmId,
        string? excludeAlarmName,
        Station? currentStation,
        IReadOnlyList<Station>? peerStations,
        PlcConnection? connection,
        IReadOnlyList<PlcAddressOccupancy>? reservedOccupancies,
        out string recommendedAddress,
        out string reason)
    {
        recommendedAddress = "";
        reason = "";

        var anchor = anchorAddress?.Trim() ?? "";
        var hasAnchor = anchor.Length > 0
                        && PlcAddressValidator.TryValidateBitOrWord(brand, anchor, out _, out _);

        string candidate;
        bool fromAnchor;
        if (hasAnchor)
        {
            fromAnchor = true;
            if (!TryAdvanceAlarmAddress(brand, anchor, out candidate))
            {
                return false;
            }
        }
        else
        {
            fromAnchor = false;
            var bitSample = PlcAddressExamples.ForBits(brand).FirstOrDefault()?.Text;
            if (string.IsNullOrWhiteSpace(bitSample))
            {
                return false;
            }

            candidate = bitSample;
        }

        var skipped = 0;
        for (var attempts = 0; attempts < 512; attempts++)
        {
            if (!PlcAddressValidator.TryValidateBitOrWord(brand, candidate, out _, out _)
                || !PlcAddressOccupancy.TryComputeBitOrWord(brand, candidate, out var occupancy, out _))
            {
                return false;
            }

            var hasReserved = reservedOccupancies is not null
                              && reservedOccupancies.Any(r => r.Overlaps(occupancy));
            var conflicts = PlcAddressConflictAnalyzer.AnalyzeAlarm(
                brand, candidate, excludeAlarmId, excludeAlarmName, currentStation, peerStations, connection);
            if (!hasReserved && conflicts.Count == 0)
            {
                recommendedAddress = candidate;
                reason = fromAnchor
                    ? skipped == 0
                        ? $"紧接上一报警地址 {anchor} 之后"
                        : $"紧接 {anchor} 之后（已跳过 {skipped} 处已用/冲突地址）"
                    : skipped == 0
                        ? "品牌默认位报警起始地址"
                        : $"已跳过 {skipped} 处已用/冲突地址";
                return true;
            }

            skipped++;
            if (!TryAdvanceAlarmAddress(brand, candidate, out candidate))
            {
                return false;
            }
        }

        return false;
    }

    /// <summary>按品牌地址规则将当前报警位/字地址递增 1 位（或按字加 1），用于连贯批量生成连续位地址。</summary>
    public static bool TryAdvanceAlarmAddress(PlcBrand brand, string? currentAddress, out string nextAddress)
    {
        nextAddress = "";
        var trimmed = currentAddress?.Trim() ?? "";
        if (!PlcAddressValidator.TryValidateBitOrWord(brand, trimmed, out var parsed, out _))
        {
            return false;
        }

        var range = PlcAddressRanges.For(brand, parsed.Area);
        if (!parsed.IsBit)
        {
            var stride = parsed.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
            var nextOffset = parsed.Offset + stride;
            if (!PlcAddressOccupancy.TryComputeAt(brand, parsed.Area, nextOffset, 1, parsed.OffsetUnit, trimmed, out var occ))
            {
                return false;
            }

            nextAddress = occ.StartText;
            return PlcAddressValidator.TryValidateBitOrWord(brand, nextAddress, out _, out _);
        }

        if (brand == PlcBrand.ModbusTcp)
        {
            var upper = trimmed.ToUpperInvariant();
            if (upper.StartsWith("0X", StringComparison.Ordinal) || upper.StartsWith("1X", StringComparison.Ordinal))
            {
                var digits = upper[2..];
                var nextOffset = parsed.Offset + 1;
                nextAddress = trimmed[..2].ToLowerInvariant() + nextOffset.ToString($"D{digits.Length}");
            }
            else
            {
                var nextNum = parsed.Area == "DISCRETE" ? 10001 + parsed.Offset + 1 : 1 + parsed.Offset + 1;
                nextAddress = nextNum.ToString($"D{trimmed.Length}");
            }

            return PlcAddressValidator.TryValidateBitOrWord(brand, nextAddress, out _, out _);
        }

        if (range is { IsBitArea: true } && !trimmed.Contains('.'))
        {
            var nextOffset = parsed.Offset + 1;
            var hex = brand == PlcBrand.MitsubishiMc3E && parsed.Area is "X" or "Y" or "B" or "W" or "SB" or "SW";
            var offsetText = hex ? nextOffset.ToString("X") : nextOffset.ToString();
            nextAddress = $"{parsed.Area}{offsetText}";
            return PlcAddressValidator.TryValidateBitOrWord(brand, nextAddress, out _, out _);
        }

        var maxBit = parsed.OffsetUnit == OffsetUnit.Byte ? 7 : 15;
        var nextBit = parsed.BitIndex + 1;
        var nextWordOrByteOffset = parsed.Offset;
        if (nextBit > maxBit)
        {
            nextBit = 0;
            nextWordOrByteOffset++;
        }

        if (brand == PlcBrand.SiemensS7)
        {
            nextAddress = parsed.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
                ? $"{parsed.Area}.DBX{nextWordOrByteOffset}.{nextBit}"
                : $"{parsed.Area}{nextWordOrByteOffset}.{nextBit}";
            return PlcAddressValidator.TryValidateBitOrWord(brand, nextAddress, out _, out _);
        }

        var dotIndex = trimmed.IndexOf('.');
        var head = dotIndex > 0 ? trimmed[..dotIndex] : trimmed;
        var prefixLen = 0;
        while (prefixLen < head.Length && char.IsLetter(head[prefixLen]))
        {
            prefixLen++;
        }

        var prefix = prefixLen > 0 ? head[..prefixLen].ToUpperInvariant() : parsed.Area;
        var isHexWord = brand == PlcBrand.MitsubishiMc3E && parsed.Area is "W" or "SW";
        var offStr = isHexWord ? nextWordOrByteOffset.ToString("X") : nextWordOrByteOffset.ToString();
        var bitStr = isHexWord ? nextBit.ToString("X") : nextBit.ToString();
        nextAddress = $"{prefix}{offStr}.{bitStr}";
        return PlcAddressValidator.TryValidateBitOrWord(brand, nextAddress, out _, out _);
    }
}
