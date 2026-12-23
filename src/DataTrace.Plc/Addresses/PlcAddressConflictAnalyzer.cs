using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Codec;

namespace DataTrace.Plc.Addresses;

/// <summary>地址冲突分级：分级越靠后越严重。</summary>
public enum PlcAddressConflictSeverity
{
    /// <summary>与只读点位占用范围完全相同：警告，允许确认复用。</summary>
    Warning = 1,

    /// <summary>与只读点位占用范围部分重叠：强警告，要求确认。</summary>
    StrongWarning = 2,

    /// <summary>与采集端会写入的 PLC 区域重叠：高风险，按管理员权限限制。</summary>
    HighRisk = 3
}

/// <summary>地址冲突类型。</summary>
public enum PlcAddressConflictKind
{
    /// <summary>与只读点位/区域完全相同（允许确认复用）。</summary>
    ExactDuplicate = 1,

    /// <summary>部分重叠（要求确认）。</summary>
    PartialOverlap = 2,

    /// <summary>与 PLC 写入区域重叠（高风险，需权限确认）。</summary>
    WriteRegionOverlap = 3
}

/// <summary>一条地址冲突检测结果，消息可直接展示给配置人员。</summary>
public sealed record PlcAddressConflict(
    PlcAddressConflictSeverity Severity,
    PlcAddressConflictKind Kind,
    string Category,
    string Name,
    string TargetRange,
    string Message,
    string? StationCode = null)
{
    /// <summary>高风险写入区域冲突需要管理员权限才能确认保存。</summary>
    public bool RequiresAdministrator => Severity == PlcAddressConflictSeverity.HighRisk;

    /// <summary>只要存在冲突就需要用户显式确认（无冲突时不需要）。</summary>
    public bool RequiresConfirmation => true;
}

/// <summary>一条已占用的 PLC 地址记录（点位、固定地址、曲线区域或心跳），供冲突检测与占用清单共用。</summary>
public sealed record PlcAddressUsage(
    string Category,
    string Name,
    string? StationCode,
    bool IsWrite,
    PlcAddressOccupancy Occupancy,
    int? StationId = null,
    int? TagId = null,
    string? TypeText = null)
{
    /// <summary>占用范围文本（如 D100～D101、D100）。</summary>
    public string RangeText => Occupancy.RangeText;

    /// <summary>供占用清单展示的名称：跨工站带工站编码，固定地址用分类名，点位带名称。</summary>
    public string Label
    {
        get
        {
            var stationPrefix = string.IsNullOrWhiteSpace(StationCode) ? "" : $"工站 {StationCode} 的";
            return Category switch
            {
                "点位" => $"{stationPrefix}点位「{Name}」",
                _ => $"{stationPrefix}{Category}{(string.IsNullOrWhiteSpace(Name) ? "" : $"「{Name}」")}"
            };
        }
    }

    /// <summary>该占用是否属于采集端会写入的区域（写入区冲突需要管理员权限确认）。</summary>
    public string AccessText => IsWrite ? "写入" : "只读";
}

/// <summary>
/// 点位地址冲突检测：把待保存点位与当前工站、同一 PLC 下其他工站以及连接级写入区域逐一比对。
/// </summary>
/// <remarks>
/// 检测范围覆盖：当前工站其他点位、同一 PLC 下其他工站点位、触发/响应地址、确认握手地址、
/// 托盘码地址、有料地址、曲线数据区域与 PLC 心跳地址。报警条目本身不保存独立 PLC 地址
/// （通过关联点位取值），因此不重复比对。
/// 分级规则：与采集端写入区域重叠 → 高风险；与只读区域完全相同 → 警告（允许确认复用）；
/// 其他有交集 → 强警告（要求确认）。
/// </remarks>
public static class PlcAddressConflictAnalyzer
{
    /// <summary>
    /// 收集同一 PLC 下全部已占用地址（当前工站点位与固定地址、同 PLC 其他工站点位与固定地址、PLC 心跳），
    /// 按区域与起始偏移排序，供冲突检测、地址占用清单与推荐地址共用同一口径。
    /// </summary>
    public static IReadOnlyList<PlcAddressUsage> CollectUsages(
        PlcBrand brand,
        int? excludeTagId,
        IReadOnlyList<TagDefinition>? currentStationTags,
        Station? currentStation,
        IReadOnlyList<Station>? peerStations,
        PlcConnection? connection)
    {
        var usages = new List<PlcAddressUsage>();
        var plcId = connection?.Id ?? currentStation?.PlcConnectionId;

        // 1. 当前工站其他点位（页面对话框把列表放在 Siblings 里；没有时退回 Station.Tags）。
        var currentTags = currentStationTags is { Count: > 0 }
            ? currentStationTags
            : (IReadOnlyList<TagDefinition>?)currentStation?.Tags?.ToList() ?? [];
        foreach (var tag in currentTags)
        {
            if (tag is null || tag.Source != TagDataSource.Plc)
            {
                continue;
            }

            if (excludeTagId is { } selfId && selfId > 0 && tag.Id == selfId)
            {
                continue;
            }

            AddTagUsage(usages, brand, tag, stationCode: null, stationId: currentStation?.Id);
        }

        // 2. 当前工站的其它固定地址：触发/响应、握手、托盘码、有料地址、曲线。
        if (currentStation is not null)
        {
            AddStationFixedUsages(usages, brand, currentStation, stationCode: null, includeTags: false);
        }

        // 3. 同一 PLC 下其他工站：点位、固定地址与曲线区域都要比对。
        var seenStations = new HashSet<int>();
        if (currentStation is { Id: > 0 })
        {
            seenStations.Add(currentStation.Id);
        }

        foreach (var peer in peerStations ?? [])
        {
            if (peer is null)
            {
                continue;
            }

            if (peer.Id > 0 && !seenStations.Add(peer.Id))
            {
                continue;
            }

            if (plcId is > 0 && peer.PlcConnectionId > 0 && peer.PlcConnectionId != plcId)
            {
                continue;
            }

            foreach (var tag in peer.Tags ?? [])
            {
                if (tag is null || tag.Source != TagDataSource.Plc)
                {
                    continue;
                }

                AddTagUsage(usages, brand, tag, stationCode: peer.Code, stationId: peer.Id);
            }

            AddStationFixedUsages(usages, brand, peer, stationCode: peer.Code, includeTags: false);
        }

        // 4. PLC 连接级心跳地址：采集端会周期性写入，属于写入区域。
        if (connection?.Heartbeat is { Enabled: true } heartbeat
            && !string.IsNullOrWhiteSpace(heartbeat.Address))
        {
            AddUsage(
                usages, brand, "PLC 心跳地址", connection.Name, stationCode: null,
                isWrite: true, heartbeat.Address, PlcDataType.Int16, 0,
                typeText: "Int16");
        }

        return usages
            .OrderBy(usage => usage.Occupancy.Area, StringComparer.OrdinalIgnoreCase)
            .ThenBy(usage => usage.Occupancy.StartOffset)
            .ThenBy(usage => usage.Category, StringComparer.Ordinal)
            .ThenBy(usage => usage.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 检测 <paramref name="addressText"/> 在当前配置下与已有地址占用的冲突。
    /// 地址无法解析、位地址或越界时返回空列表（格式/范围由校验流程单独拦截）。
    /// </summary>
    public static IReadOnlyList<PlcAddressConflict> Analyze(
        PlcBrand brand,
        string? addressText,
        PlcDataType dataType,
        int stringLength,
        int? excludeTagId,
        IReadOnlyList<TagDefinition>? currentStationTags,
        Station? currentStation,
        IReadOnlyList<Station>? peerStations,
        PlcConnection? connection)
    {
        if (!PlcAddressOccupancy.TryCompute(brand, addressText, dataType, stringLength, out var candidate))
        {
            return [];
        }

        var usages = CollectUsages(brand, excludeTagId, currentStationTags, currentStation, peerStations, connection);
        var currentCode = currentStation?.Code;

        // 5. 逐项比对并分级。
        var conflicts = new List<PlcAddressConflict>();
        foreach (var usage in usages)
        {
            if (!candidate.Overlaps(usage.Occupancy))
            {
                continue;
            }

            var exact = candidate.SameRange(usage.Occupancy);
            var (severity, kind) = usage.IsWrite
                ? (PlcAddressConflictSeverity.HighRisk, PlcAddressConflictKind.WriteRegionOverlap)
                : exact
                    ? (PlcAddressConflictSeverity.Warning, PlcAddressConflictKind.ExactDuplicate)
                    : (PlcAddressConflictSeverity.StrongWarning, PlcAddressConflictKind.PartialOverlap);

            var message = BuildMessage(candidate, usage, kind, currentCode);
            conflicts.Add(new PlcAddressConflict(
                severity,
                kind,
                usage.Category,
                usage.Name,
                usage.Occupancy.RangeText,
                message,
                usage.StationCode));
        }

        return conflicts
            .OrderByDescending(conflict => conflict.Severity)
            .ThenBy(conflict => conflict.Message, StringComparer.Ordinal)
            .ToList();
    }

    private static void AddTagUsage(
        List<PlcAddressUsage> usages,
        PlcBrand brand,
        TagDefinition tag,
        string? stationCode,
        int? stationId = null)
    {
        if (string.IsNullOrWhiteSpace(tag.Address))
        {
            return;
        }

        AddUsage(
            usages, brand, "点位", tag.Name ?? "", stationCode,
            isWrite: false, tag.Address, tag.DataType, tag.Length,
            stationId: stationId, tagId: tag.Id > 0 ? tag.Id : null,
            typeText: FormatTagType(tag.DataType, tag.Length));
    }

    private static string FormatTagType(PlcDataType dataType, int length)
        => dataType == PlcDataType.String && length > 0
            ? $"String[{length}]"
            : dataType.ToString();


    private static void AddStationFixedUsages(
        List<PlcAddressUsage> usages,
        PlcBrand brand,
        Station station,
        string? stationCode,
        bool includeTags)
    {
        if (includeTags)
        {
            foreach (var tag in station.Tags ?? [])
            {
                if (tag is not null && tag.Source == TagDataSource.Plc)
                {
                    AddTagUsage(usages, brand, tag, stationCode);
                }
            }
        }

        // 触发与回写/响应共用一个寄存器：采集端完成后会把结果码写回，属于高风险写入区域。
        AddUsage(
            usages, brand, "触发 / 响应地址", "", stationCode,
            isWrite: true, station.TriggerAddress, PlcDataType.Int16, 0,
            stationId: station.Id, typeText: "Int16");

        // 确认握手：确认请求由上位机写入（5 字），确认回执与事件号由 PLC 提供（只读）。
        AddUsageWords(
            usages, brand, "确认请求地址", "", stationCode,
            isWrite: true, station.ConfirmationRequestAddress, 5,
            stationId: station.Id, typeText: "握手区 5 字");
        AddUsageWords(
            usages, brand, "确认响应地址", "", stationCode,
            isWrite: false, station.ConfirmationAckAddress, 5,
            stationId: station.Id, typeText: "握手区 5 字");
        AddUsageWords(
            usages, brand, "事件号地址", "", stationCode,
            isWrite: false, station.EventIdAddress, 4,
            stationId: station.Id, typeText: "握手区 4 字");

        // 托盘码 / 有条码语义的读地址；长度按字符数换算成寄存器字数。
        if (!string.IsNullOrWhiteSpace(station.PalletCodeAddress))
        {
            AddUsage(
                usages, brand, "托盘码地址", "", stationCode,
                isWrite: false, station.PalletCodeAddress,
                station.PalletCodeDataType, station.PalletCodeLength,
                stationId: station.Id,
                typeText: FormatTagType(station.PalletCodeDataType, station.PalletCodeLength));
        }

        // 产品位有料地址（只读）。
        foreach (var position in station.Positions ?? [])
        {
            if (!string.IsNullOrWhiteSpace(position.OccupiedAddress))
            {
                AddUsage(
                    usages, brand, "有料地址", $"产品位 {position.Index}", stationCode,
                    isWrite: false, position.OccupiedAddress, PlcDataType.Int16, 0,
                    stationId: station.Id, typeText: "Int16");
            }
        }

        // 曲线数据区域（只读）：起点 + 点数 × 步长，口径与 StationAcquisitionContract 一致。
        foreach (var curve in station.Curves ?? [])
        {
            if (curve.PointCount <= 0)
            {
                continue;
            }

            foreach (var series in curve.Series ?? [])
            {
                if (string.IsNullOrWhiteSpace(series.StartAddress))
                {
                    continue;
                }

                var typeWords = ValueCodec.WordCountOf(series.DataType);
                if (typeWords <= 0)
                {
                    continue;
                }

                var stride = Math.Max(typeWords, series.StrideWords);
                var wordCount = (curve.PointCount - 1) * stride + typeWords;
                AddUsageWords(
                    usages, brand, "曲线数据区域",
                    $"{(string.IsNullOrWhiteSpace(curve.Code) ? curve.Name : curve.Code)} / {series.Role}",
                    stationCode, isWrite: false, series.StartAddress, wordCount,
                    stationId: station.Id,
                    typeText: $"{series.DataType} × {curve.PointCount} 点");
            }
        }
    }

    private static void AddUsage(
        List<PlcAddressUsage> usages,
        PlcBrand brand,
        string category,
        string name,
        string? stationCode,
        bool isWrite,
        string? address,
        PlcDataType dataType,
        int stringLength,
        int? stationId = null,
        int? tagId = null,
        string? typeText = null)
    {
        if (!PlcAddressOccupancy.TryCompute(brand, address, dataType, stringLength, out var occupancy))
        {
            return;
        }

        usages.Add(new PlcAddressUsage(
            category, name ?? "", stationCode, isWrite, occupancy, stationId, tagId,
            typeText ?? FormatTagType(dataType, stringLength)));
    }

    private static void AddUsageWords(
        List<PlcAddressUsage> usages,
        PlcBrand brand,
        string category,
        string name,
        string? stationCode,
        bool isWrite,
        string? address,
        int wordCount,
        int? stationId = null,
        int? tagId = null,
        string? typeText = null)
    {
        if (!PlcAddressOccupancy.TryComputeWords(brand, address, wordCount, out var occupancy))
        {
            return;
        }

        usages.Add(new PlcAddressUsage(
            category, name ?? "", stationCode, isWrite, occupancy, stationId, tagId,
            typeText ?? $"{wordCount} 字"));
    }

    private static string BuildMessage(
        PlcAddressOccupancy candidate,
        PlcAddressUsage usage,
        PlcAddressConflictKind kind,
        string? currentStationCode)
    {
        // 当前工站点位按需求示例写「已有点位」；同 PLC 其他工站点位补上工站编码，方便定位。
        string target;
        if (usage.Category == "点位")
        {
            target = string.IsNullOrWhiteSpace(usage.StationCode)
                ? $"已有点位「{usage.Name}」"
                : $"工站 {usage.StationCode} 的点位「{usage.Name}」";
        }
        else
        {
            var stationPrefix = string.IsNullOrWhiteSpace(usage.StationCode)
                ? ""
                : $"工站 {usage.StationCode} 的";
            var nameSuffix = string.IsNullOrWhiteSpace(usage.Name) ? "" : $"「{usage.Name}」";
            target = $"{stationPrefix}{usage.Category}{nameSuffix}";
        }

        return kind switch
        {
            PlcAddressConflictKind.WriteRegionOverlap =>
                $"⚠ 地址 {candidate.StartText} 与{target}占用的 {usage.Occupancy.RangeText} 重叠，" +
                "该区域属于 PLC 写入区域，存在高风险，需管理员权限确认后才能保存。",
            PlcAddressConflictKind.ExactDuplicate =>
                $"⚠ 地址 {candidate.StartText} 与{target}占用的 {usage.Occupancy.RangeText} 完全相同，" +
                "如确认复用同一地址可继续保存。",
            _ =>
                $"⚠ 地址 {candidate.StartText} 与{target}占用的 {usage.Occupancy.RangeText} 重叠，" +
                "请检查数据类型或起始地址。"
        };
    }
}
