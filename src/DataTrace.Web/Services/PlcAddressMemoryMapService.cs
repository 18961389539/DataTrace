using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

public enum PlcAddressMapRowStatus
{
    Used = 0,
    Overlap = 1,
    Free = 2,
    Reserved = 3
}

/// <summary>地址内存地图的一行：占用条目（点位/曲线/握手/心跳/保留区）或自动补出的连续空闲区间。</summary>
public sealed record PlcAddressMemoryMapRow(
    string Area,
    string AreaDisplayName,
    int StartOffset,
    int EndOffset,
    OffsetUnit OffsetUnit,
    string StartText,
    string EndText,
    string RangeText,
    string OwnerLabel,
    string Category,
    string TypeText,
    PlcAddressMapRowStatus Status,
    bool IsWrite,
    int? StationId,
    string? StationCode,
    int? TagId,
    string? TargetUrl,
    string OwnerKey)
{
    public bool IsFree => Status == PlcAddressMapRowStatus.Free;
    public bool IsOverlap => Status == PlcAddressMapRowStatus.Overlap;
    public bool IsReserved => Status == PlcAddressMapRowStatus.Reserved;
    public bool CanOpenConfig => !string.IsNullOrWhiteSpace(TargetUrl);

    public string StatusText => Status switch
    {
        PlcAddressMapRowStatus.Overlap => "🔴 地址重叠",
        PlcAddressMapRowStatus.Free => "⚪ 空闲",
        PlcAddressMapRowStatus.Reserved => "🟡 保留",
        _ => "🟢 已使用"
    };

    public string AccessText => IsFree || IsReserved ? "—" : IsWrite ? "写入" : "只读";
}

public sealed record PlcAddressMemoryMap(
    int PlcConnectionId,
    string PlcName,
    PlcBrand Brand,
    IReadOnlyList<PlcAddressMemoryMapRow> Rows,
    PlcReadBlockAnalysis ReadBlockAnalysis,
    IReadOnlyList<string> Warnings,
    DateTime GeneratedAt)
{
    public int UsedCount => Rows.Count(row => row.Status == PlcAddressMapRowStatus.Used);
    public int OverlapCount => Rows.Count(row => row.Status == PlcAddressMapRowStatus.Overlap);
    public int FreeCount => Rows.Count(row => row.Status == PlcAddressMapRowStatus.Free);
    public int ReservedCount => Rows.Count(row => row.Status == PlcAddressMapRowStatus.Reserved);

    public IReadOnlyList<string> Areas => Rows
        .Select(row => row.Area)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}

public sealed record PlcAddressFreeBlock(
    string Area,
    string AreaDisplayName,
    int StartOffset,
    int EndOffset,
    OffsetUnit OffsetUnit,
    string StartText,
    string EndText,
    string RangeText,
    int WordCount);

public sealed record PlcAddressFreeSearchResult(
    IReadOnlyList<PlcAddressFreeBlock> Blocks,
    string? Error = null);

/// <summary>
/// PLC 地址可视化内存地图：汇总一条 PLC 连接下点位、曲线、握手/固定地址、心跳与工程师保留区占用，
/// 自动补出连续空闲区间并标注重叠；同时叠加分块读取边界。所有判断只基于软件配置，不探测 PLC 实际内存。
/// </summary>
public static class PlcAddressMemoryMapBuilder
{
    public const string UnconfiguredFreeCaveat = "软件未配置的地址无法直接认定为 PLC 实际空闲地址，请与 PLC 程序及 PLC 工程师核对后再使用。";

    private sealed record Entry(PlcAddressUsage Usage, bool IsReserved);

    public static PlcAddressMemoryMap Build(
        PlcConnection connection,
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcAddressReservation>? reservations = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);

        var brand = connection.Brand;
        var warnings = new List<string> { UnconfiguredFreeCaveat };
        var entries = StationAddressConflictScanner.CollectPlcUsages(connection, stations)
            .Select(usage => new Entry(usage, false))
            .ToList();

        foreach (var reservation in reservations ?? [])
        {
            if (reservation is null || string.IsNullOrWhiteSpace(reservation.RangeText))
            {
                continue;
            }

            if (!PlcAddressRanges.TryParseSpan(brand, reservation.RangeText, out var span, out var error))
            {
                var label = string.IsNullOrWhiteSpace(reservation.Label) ? reservation.RangeText : reservation.Label;
                warnings.Add($"保留区「{label}」（{reservation.RangeText}）无效：{error}");
                continue;
            }

            entries.Add(new Entry(
                new PlcAddressUsage(
                    "保留区",
                    string.IsNullOrWhiteSpace(reservation.Label) ? "保留区" : reservation.Label.Trim(),
                    StationCode: null,
                    IsWrite: false,
                    span.Occupancy,
                    StationId: null,
                    TagId: null,
                    TypeText: "—"),
                true));
        }

        // 同一地址范围内按起始偏移排序，先分配者视为「已使用」，后与之重叠的条目标为「地址重叠」
        // （与示例一致：产品条码 D110～D119 已使用，落在其内的产品型号 D118～D119 标红）。
        entries = entries
            .OrderBy(entry => entry.Usage.Occupancy.Area, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Usage.Occupancy.StartOffset)
            .ThenBy(entry => entry.Usage.Occupancy.EndOffset)
            .ThenBy(entry => entry.IsReserved ? 1 : 0)
            .ToList();
        var overlapFlags = new bool[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            for (var j = i + 1; j < entries.Count; j++)
            {
                if (entries[i].Usage.Occupancy.Overlaps(entries[j].Usage.Occupancy))
                {
                    if (entries[i].Usage.Category == "设备报警" && entries[j].Usage.Category == "设备报警"
                        && AreDistinctBitsInSameWord(brand, stations, entries[i].Usage, entries[j].Usage))
                    {
                        continue;
                    }

                    overlapFlags[j] = true;
                }
            }
        }

        var overlapEntries = overlapFlags.Count(flag => flag);
        if (overlapEntries > 0)
        {
            warnings.Add($"发现 {overlapEntries} 条地址占用与其他占用（含保留区）重叠，请按「🔴 地址重叠」行核对。");
        }

        var readBlocks = PlcReadPlanAnalyzer.AnalyzeBlocks(connection, stations);
        if (readBlocks.Errors.Count > 0)
        {
            warnings.Add($"部分工站读取计划无法分析：{string.Join("；", readBlocks.Errors.Take(3))}");
        }

        var rows = new List<PlcAddressMemoryMapRow>();
        var areaOrder = PlcAddressRanges.AreasFor(brand)
            .Select((area, index) => (area, index))
            .ToDictionary(item => item.area, item => item.index, StringComparer.OrdinalIgnoreCase);

        var groups = entries
            .Select((entry, index) => (entry, index, overlap: overlapFlags[index]))
            .GroupBy(item => item.entry.Usage.Occupancy.Area, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => areaOrder.TryGetValue(group.Key, out var index) ? index : int.MaxValue)
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var area = group.First().entry.Usage.Occupancy.Area;
            var unit = group.First().entry.Usage.Occupancy.OffsetUnit;
            var areaDisplay = PlcAddressRanges.AreaDisplayName(brand, area);
            var areaRows = new List<PlcAddressMemoryMapRow>();

            foreach (var item in group)
            {
                var usage = item.entry.Usage;
                var occupancy = usage.Occupancy;
                var status = item.overlap
                    ? PlcAddressMapRowStatus.Overlap
                    : item.entry.IsReserved
                        ? PlcAddressMapRowStatus.Reserved
                        : PlcAddressMapRowStatus.Used;
                areaRows.Add(new PlcAddressMemoryMapRow(
                    area,
                    areaDisplay,
                    occupancy.StartOffset,
                    occupancy.EndOffset,
                    occupancy.OffsetUnit,
                    occupancy.StartText,
                    occupancy.EndText,
                    occupancy.RangeText,
                    OwnerLabelOf(usage, stations),
                    usage.Category,
                    string.IsNullOrWhiteSpace(usage.TypeText) ? "—" : usage.TypeText!,
                    status,
                    usage.IsWrite,
                    usage.StationId,
                    usage.StationCode,
                    usage.TagId,
                    TargetUrlOf(connection, usage),
                    OwnerKeyOf(usage)));
            }

            var union = MergeIntervals(group
                .Select(item => (item.entry.Usage.Occupancy.StartOffset, item.entry.Usage.Occupancy.EndOffset))
                .ToList());
            if (union.Count > 0)
            {
                var stride = unit == OffsetUnit.Byte ? 2 : 1;
                var displayStart = union[0].Start;
                var lastEnd = union[^1].End;
                var displayLast = (lastEnd / 100 + 1) * 100 - stride;
                var cursor = displayStart;
                foreach (var (start, end) in union)
                {
                    if (start > cursor)
                    {
                        AddFreeRow(areaRows, brand, area, areaDisplay, unit, cursor, start - stride);
                    }

                    cursor = Math.Max(cursor, end + stride);
                }

                if (cursor <= displayLast)
                {
                    AddFreeRow(areaRows, brand, area, areaDisplay, unit, cursor, displayLast);
                }
            }

            rows.AddRange(areaRows
                .OrderBy(row => row.StartOffset)
                .ThenBy(row => row.EndOffset)
                .ThenBy(row => row.IsFree ? 1 : 0));
        }

        return new PlcAddressMemoryMap(
            connection.Id,
            connection.Name,
            brand,
            rows,
            readBlocks,
            warnings,
            DateTime.Now);
    }

    /// <summary>
    /// 查找连续空闲地址：以点位/曲线/握手/心跳与工程师保留区共同作为占用，
    /// 起始地址留空时从该区域已用（含保留）最大地址之后开始；显式指定起始地址时从该地址开始找空洞。
    /// </summary>
    public static PlcAddressFreeSearchResult FindContiguousFree(
        PlcConnection connection,
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcAddressReservation>? reservations,
        string? area,
        int requiredWords,
        string? startAddressText = null,
        int maxResults = 10)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);
        if (requiredWords <= 0)
        {
            return new PlcAddressFreeSearchResult([], "需要连续字数必须大于 0");
        }

        var brand = connection.Brand;
        var resolvedArea = (area ?? "").Trim();
        if (resolvedArea.Length == 0)
        {
            var example = PlcAddressExamples.For(brand).FirstOrDefault();
            if (example is null || !AddressParsers.For(brand).TryParse(example.Text, out var sample) || sample.IsBit)
            {
                return new PlcAddressFreeSearchResult([], "请选择存储区域");
            }

            resolvedArea = sample.Area;
        }

        var range = PlcAddressRanges.For(brand, resolvedArea);
        if (range is null)
        {
            return new PlcAddressFreeSearchResult([], $"品牌 {brand} 没有名为 {resolvedArea} 的已知区域");
        }

        var parser = AddressParsers.For(brand);
        var unit = range.Unit;
        var stride = unit == OffsetUnit.Byte ? 2 : 1;
        string template;
        int baseline;

        if (!string.IsNullOrWhiteSpace(startAddressText))
        {
            if (!parser.TryParse(startAddressText.Trim(), out var parsed) || parsed.IsBit
                || !string.Equals(parsed.Area, resolvedArea, StringComparison.OrdinalIgnoreCase))
            {
                return new PlcAddressFreeSearchResult([], $"起始地址与存储区域 {resolvedArea} 不匹配或写法非法：{startAddressText}");
            }

            unit = parsed.OffsetUnit;
            stride = unit == OffsetUnit.Byte ? 2 : 1;
            template = startAddressText.Trim();
            baseline = parsed.Offset;
        }
        else
        {
            var sample = PlcAddressExamples.For(brand)
                .FirstOrDefault(item => string.Equals(item.Area, resolvedArea, StringComparison.OrdinalIgnoreCase));
            template = sample?.Text ?? "";
            baseline = range.MinOffset;
        }

        var entries = StationAddressConflictScanner.CollectPlcUsages(connection, stations)
            .Select(usage => (usage.Occupancy, usage.Category))
            .ToList();
        foreach (var reservation in reservations ?? [])
        {
            if (reservation is null || string.IsNullOrWhiteSpace(reservation.RangeText))
            {
                continue;
            }

            if (PlcAddressRanges.TryParseSpan(brand, reservation.RangeText, out var span, out _))
            {
                entries.Add((span.Occupancy, "保留区"));
            }
        }

        var blockers = entries
            .Where(item => string.Equals(item.Occupancy.Area, resolvedArea, StringComparison.OrdinalIgnoreCase)
                           && item.Occupancy.OffsetUnit == unit)
            .Select(item => item.Occupancy)
            .OrderBy(occupancy => occupancy.StartOffset)
            .ToList();

        if (string.IsNullOrWhiteSpace(startAddressText) && blockers.Count > 0)
        {
            baseline = blockers.Max(occupancy => occupancy.EndOffset) + stride;
        }

        var blocks = new List<PlcAddressFreeBlock>();
        var candidate = baseline;
        var limit = Math.Max(1, maxResults);
        while (blocks.Count < limit)
        {
            if (!PlcAddressOccupancy.TryComputeAt(brand, resolvedArea, candidate, requiredWords, unit, template, out var occupancy))
            {
                break;
            }

            var blocker = blockers
                .Where(blocker => occupancy.Overlaps(blocker))
                .OrderByDescending(blocker => blocker.EndOffset)
                .FirstOrDefault();
            if (blocker is null)
            {
                blocks.Add(new PlcAddressFreeBlock(
                    resolvedArea,
                    PlcAddressRanges.AreaDisplayName(brand, resolvedArea),
                    occupancy.StartOffset,
                    occupancy.EndOffset,
                    occupancy.OffsetUnit,
                    occupancy.StartText,
                    occupancy.EndText,
                    occupancy.RangeText,
                    requiredWords));
                candidate = occupancy.EndOffset + stride;
                continue;
            }

            candidate = blocker.EndOffset + stride;
        }

        return new PlcAddressFreeSearchResult(blocks);
    }

    private static void AddFreeRow(
        List<PlcAddressMemoryMapRow> rows,
        PlcBrand brand,
        string area,
        string areaDisplay,
        OffsetUnit unit,
        int startOffset,
        int endOffset)
    {
        if (endOffset < startOffset
            || !PlcAddressOccupancy.TryCreateSpan(brand, area, startOffset, endOffset, unit, template: null, out var occupancy))
        {
            return;
        }

        rows.Add(new PlcAddressMemoryMapRow(
            area,
            areaDisplay,
            occupancy.StartOffset,
            occupancy.EndOffset,
            occupancy.OffsetUnit,
            occupancy.StartText,
            occupancy.EndText,
            occupancy.RangeText,
            "—",
            "空闲",
            "—",
            PlcAddressMapRowStatus.Free,
            false,
            null,
            null,
            null,
            null,
            $"free|{area}|{startOffset}-{endOffset}"));
    }

    private static List<(int Start, int End)> MergeIntervals(List<(int Start, int End)> intervals)
    {
        var merged = new List<(int Start, int End)>();
        foreach (var interval in intervals.OrderBy(item => item.Start).ThenBy(item => item.End))
        {
            if (merged.Count == 0 || interval.Start > merged[^1].End)
            {
                merged.Add(interval);
            }
            else
            {
                var last = merged[^1];
                merged[^1] = (last.Start, Math.Max(last.End, interval.End));
            }
        }

        return merged;
    }

    private static string OwnerLabelOf(PlcAddressUsage usage, IReadOnlyList<Station> stations)
    {
        if (usage.Category == "设备报警")
        {
            var rawAddr = FindAlarmAddress(stations, usage);
            if (!string.IsNullOrWhiteSpace(rawAddr)
                && !string.Equals(rawAddr.Trim(), usage.Occupancy.RangeText, StringComparison.OrdinalIgnoreCase))
            {
                return $"设备报警（{usage.Name} · {rawAddr.Trim()}）";
            }
        }

        return usage.Category switch
        {
            "点位" => usage.Name,
            "曲线数据区域" => usage.Name,
            "有料地址" => $"{usage.Category} {usage.Name}".Trim(),
            "PLC 心跳地址" => "PLC 心跳",
            "触发 / 响应地址" => "触发 / 响应",
            "保留区" => string.IsNullOrWhiteSpace(usage.Name) ? "保留区" : usage.Name,
            _ => string.IsNullOrWhiteSpace(usage.Name) ? usage.Category : $"{usage.Category}（{usage.Name}）"
        };
    }

    private static string? FindAlarmAddress(IReadOnlyList<Station> stations, PlcAddressUsage usage)
    {
        var station = usage.StationId is > 0
            ? stations.FirstOrDefault(s => s.Id == usage.StationId.Value)
            : stations.FirstOrDefault(s => string.Equals(s.Code, usage.StationCode, StringComparison.OrdinalIgnoreCase));
        return station?.Alarms
            .FirstOrDefault(a => string.Equals(a.Name, usage.Name, StringComparison.OrdinalIgnoreCase))
            ?.PlcAddress;
    }

    private static bool AreDistinctBitsInSameWord(
        PlcBrand brand,
        IReadOnlyList<Station> stations,
        PlcAddressUsage leftUsage,
        PlcAddressUsage rightUsage)
    {
        var leftAddr = FindAlarmAddress(stations, leftUsage);
        var rightAddr = FindAlarmAddress(stations, rightUsage);
        if (string.IsNullOrWhiteSpace(leftAddr) || string.IsNullOrWhiteSpace(rightAddr))
        {
            return false;
        }

        if (!PlcAddressValidator.TryValidateBitOrWord(brand, leftAddr, out var leftParsed, out _)
            || !PlcAddressValidator.TryValidateBitOrWord(brand, rightAddr, out var rightParsed, out _))
        {
            return false;
        }

        if (!leftParsed.IsBit || !rightParsed.IsBit)
        {
            return false;
        }

        var range = PlcAddressRanges.For(brand, leftParsed.Area);
        return range is { IsBitArea: false } && leftParsed.BitIndex != rightParsed.BitIndex;
    }

    private static string? TargetUrlOf(PlcConnection connection, PlcAddressUsage usage)
    {
        if (usage.Category == "保留区")
        {
            return null;
        }

        if (usage.Category == "PLC 心跳地址")
        {
            return "/config/plc";
        }

        if (usage.StationId is not > 0)
        {
            return null;
        }

        if (usage.Category == "点位")
        {
            return usage.TagId is > 0
                ? $"/config/stations?station={usage.StationId}&tag={usage.TagId}"
                : $"/config/stations?station={usage.StationId}&tab=1";
        }

        if (usage.Category == "曲线数据区域")
        {
            return $"/config/stations?station={usage.StationId}&tab=2";
        }

        if (usage.Category == "设备报警")
        {
            return $"/config/stations?station={usage.StationId}&tab=3";
        }

        return $"/config/stations?station={usage.StationId}&tab=0";
    }

    private static string OwnerKeyOf(PlcAddressUsage usage) => usage.Category switch
    {
        "点位" => $"点位|{usage.StationCode}|{usage.TagId}|{usage.Name}",
        "保留区" => $"保留区|{usage.Name}",
        _ => $"{usage.Category}|{usage.StationCode}|{usage.Name}"
    };
}
