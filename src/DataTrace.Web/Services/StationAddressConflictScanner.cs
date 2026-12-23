using DataTrace.Domain.Entities;
using DataTrace.Plc.Addresses;

namespace DataTrace.Web.Services;

/// <summary>
/// 生成或检查候选工站前，按 PLC 品牌地址占用范围做整站冲突扫描。
/// 复用 <see cref="PlcAddressConflictAnalyzer.CollectUsages"/> 的口径（点位、固定地址、曲线、心跳），
/// 额外把同一批次生成的候选之间也互相比较。
/// </summary>
public static class StationAddressConflictScanner
{
    private sealed record OwnedUsage(string OwnerCode, bool IsCandidate, PlcAddressUsage Usage);

    public static IReadOnlyList<StationAddressConflict> Scan(
        PlcConnection connection,
        Station candidate,
        IReadOnlyList<Station> existingStations)
    {
        var existing = existingStations
            .Where(station => station.PlcConnectionId == connection.Id)
            .ToList();
        return ScanCore(connection, [candidate], existing, candidateToCandidate: false);
    }

    public static IReadOnlyList<StationAddressConflict> ScanBatch(
        PlcConnection connection,
        IReadOnlyList<Station> candidates,
        IReadOnlyList<Station> existingStations)
    {
        var existing = existingStations
            .Where(station => station.PlcConnectionId == connection.Id)
            .ToList();
        return ScanCore(connection, candidates, existing, candidateToCandidate: true);
    }

    private static IReadOnlyList<StationAddressConflict> ScanCore(
        PlcConnection connection,
        IReadOnlyList<Station> candidates,
        IReadOnlyList<Station> existingStations,
        bool candidateToCandidate)
    {
        var brand = connection.Brand;
        var existingUsages = new List<OwnedUsage>();

        foreach (var station in existingStations)
        {
            foreach (var usage in PlcAddressConflictAnalyzer.CollectUsages(brand, null, null, station, [], null))
            {
                existingUsages.Add(new OwnedUsage(station.Code, false, usage));
            }
        }

        // 连接级心跳属于采集端写入区，同样要防止候选工站覆盖它。
        foreach (var usage in PlcAddressConflictAnalyzer.CollectUsages(brand, null, [], null, [], connection))
        {
            existingUsages.Add(new OwnedUsage("PLC 心跳", false, usage));
        }

        var candidateUsages = candidates
            .Select(station => PlcAddressConflictAnalyzer.CollectUsages(brand, null, null, station, [], null))
            .ToList();

        var conflicts = new List<StationAddressConflict>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddConflict(Station candidate, OwnedUsage left, OwnedUsage right, bool sameStation)
        {
            var otherLabel = sameStation
                ? $"本工站其他{right.Usage.Category}「{right.Usage.Name}」"
                : right.OwnerCode == "PLC 心跳"
                    ? $"PLC 心跳地址「{right.Usage.Name}」"
                    : $"工站 {right.OwnerCode} 的{right.Usage.Category}「{right.Usage.Name}」";
            var writeHint = left.Usage.IsWrite || right.Usage.IsWrite ? "（涉及采集写入区域）" : "";
            var message =
                $"工站 {candidate.Code} 的{left.Usage.Category}「{left.Usage.Name}」{left.Usage.RangeText} " +
                $"与 {otherLabel} {right.Usage.RangeText} 地址冲突{writeHint}";
            var key = $"{candidate.Code}|{left.Usage.Category}|{left.Usage.Name}|{right.OwnerCode}|{right.Usage.Category}|{right.Usage.Name}|{right.Usage.RangeText}";
            if (!seen.Add(key))
            {
                return;
            }

            conflicts.Add(new StationAddressConflict(
                candidate.Code,
                sameStation ? candidate.Code : right.OwnerCode,
                left.Usage.Category,
                message));
        }

        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var candidate = candidates[candidateIndex];
            var usages = candidateUsages[candidateIndex];

            for (var leftIndex = 0; leftIndex < usages.Count; leftIndex++)
            {
                var leftUsage = usages[leftIndex];
                var left = new OwnedUsage(candidate.Code, true, leftUsage);

                // 与已有工站 / 心跳比较。
                foreach (var right in existingUsages)
                {
                    if (leftUsage.Occupancy.Overlaps(right.Usage.Occupancy))
                    {
                        AddConflict(candidate, left, right, sameStation: false);
                    }
                }

                // 同一候选内部的其他占用（只向序号更大的条目比较，避免同一对报两遍）。
                for (var otherIndex = leftIndex + 1; otherIndex < usages.Count; otherIndex++)
                {

                    var rightUsage = usages[otherIndex];
                    if (leftUsage.Occupancy.Overlaps(rightUsage.Occupancy))
                    {
                        AddConflict(candidate, left, new OwnedUsage(candidate.Code, true, rightUsage), sameStation: true);
                    }
                }

                // 同批其他候选（只向序号更大的候选比较，避免重复）。
                if (candidateToCandidate)
                {
                    for (var nextIndex = candidateIndex + 1; nextIndex < candidates.Count; nextIndex++)
                    {
                        var nextCandidate = candidates[nextIndex];
                        foreach (var rightUsage in candidateUsages[nextIndex])
                        {
                            if (leftUsage.Occupancy.Overlaps(rightUsage.Occupancy))
                            {
                                AddConflict(
                                    candidate,
                                    left,
                                    new OwnedUsage(nextCandidate.Code, true, rightUsage),
                                    sameStation: false);
                            }
                        }
                    }
                }
            }
        }

        return conflicts
            .OrderBy(x => x.StationCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Message, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 收集一条 PLC 连接下全部工站（点位、曲线、握手/固定地址）与连接级心跳的地址占用，
    /// 口径与冲突检测完全一致，供地址内存地图与连续空闲区查找使用。
    /// </summary>
    public static IReadOnlyList<PlcAddressUsage> CollectPlcUsages(
        PlcConnection connection,
        IReadOnlyList<Station> stations)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);
        var usages = new List<PlcAddressUsage>();
        foreach (var station in stations.Where(station => station.PlcConnectionId == connection.Id))
        {
            // 作为 peer 传入才会带上工站编码（StationCode），内存地图按工站筛选与展示都依赖它。
            usages.AddRange(PlcAddressConflictAnalyzer.CollectUsages(
                connection.Brand, excludeTagId: null, currentStationTags: null,
                currentStation: null, peerStations: [station], connection: null));
        }

        usages.AddRange(PlcAddressConflictAnalyzer.CollectUsages(
            connection.Brand, excludeTagId: null, currentStationTags: [],
            currentStation: null, peerStations: [], connection: connection));

        return usages
            .OrderBy(usage => usage.Occupancy.Area, StringComparer.OrdinalIgnoreCase)
            .ThenBy(usage => usage.Occupancy.StartOffset)
            .ThenBy(usage => usage.Occupancy.EndOffset)
            .ThenBy(usage => usage.Category, StringComparer.Ordinal)
            .ThenBy(usage => usage.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>构建 PLC 地址可视化内存地图（含空闲区间、保留区、重叠标记与分块读取边界）。</summary>
    public static PlcAddressMemoryMap BuildMemoryMap(
        PlcConnection connection,
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcAddressReservation>? reservations = null)
        => PlcAddressMemoryMapBuilder.Build(connection, stations, reservations);

    /// <summary>在排除点位、曲线、握手、心跳与工程师保留区后，查找连续空闲地址。</summary>
    public static PlcAddressFreeSearchResult FindContiguousFree(
        PlcConnection connection,
        IReadOnlyList<Station> stations,
        IReadOnlyList<PlcAddressReservation>? reservations,
        string? area,
        int requiredWords,
        string? startAddressText = null,
        int maxResults = 10)
        => PlcAddressMemoryMapBuilder.FindContiguousFree(
            connection, stations, reservations, area, requiredWords, startAddressText, maxResults);
}
