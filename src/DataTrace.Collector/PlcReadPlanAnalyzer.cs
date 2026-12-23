using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

/// <summary>一个实际分块读取边界（按当前合并间隙与单次最大字数切分）：用于地址内存地图叠加展示。</summary>
public sealed record PlcReadBlockBoundary(
    int PlcConnectionId,
    int StationId,
    string StationCode,
    string StationName,
    string Area,
    int StartOffset,
    int EndOffset,
    OffsetUnit OffsetUnit,
    int WordCount,
    string StartText,
    string EndText,
    string RangeText,
    IReadOnlyList<string> RequestKeys)
{
    /// <summary>块内容摘要（按请求键，超长截断避免表格撑爆）。</summary>
    public string RequestSummary => RequestKeys.Count == 0
        ? "—"
        : RequestKeys.Count <= 4
            ? string.Join("、", RequestKeys)
            : $"{string.Join("、", RequestKeys.Take(4))} 等 {RequestKeys.Count} 项";
}

/// <summary>分块读取边界分析结果；无法编译读取计划的工站进入 <see cref="Errors"/>，不影响其他工站。</summary>
public sealed record PlcReadBlockAnalysis(
    IReadOnlyList<PlcReadBlockBoundary> Blocks,
    IReadOnlyList<string> Errors);

/// <summary>单个工站在某条 PLC 连接上的读取方案成本评估与合并建议。</summary>
public sealed record PlcReadCostAssessment(
    int PlcConnectionId,
    int StationId,
    string StationCode,
    string StationName,
    int PointCount,
    int BlockCount,
    int TotalWordsRead,
    int UsefulWordCount,
    double EstimatedCost,
    int CurrentMergeGapWords,
    int RecommendedMergeGapWords,
    int RecommendedBlockCount,
    double RecommendedEstimatedCost,
    bool CanImprove,
    string Suggestion,
    string? Error = null)
{
    public bool Ok => Error is null;

    public int ReducibleBlockCount => Math.Max(0, BlockCount - RecommendedBlockCount);
}

/// <summary>一条 PLC 连接下所有工站的汇总评估。</summary>
public sealed record PlcReadPlanSummary(
    int PlcConnectionId,
    int StationCount,
    int PointCount,
    int BlockCount,
    int TotalWordsRead,
    double EstimatedCost,
    int CurrentMergeGapWords,
    int RecommendedMergeGapWords,
    int RecommendedBlockCount,
    bool CanImprove,
    string Suggestion,
    IReadOnlyList<PlcReadCostAssessment> Stations,
    IReadOnlyList<string> Errors);

/// <summary>
/// 连续地址读取优化分析：在现有分块读取能力（ReadPlanBuilder）之上比较不同合并间隙的通信成本，
/// 给出"当前几次通信、优化后几次"的建议。建议只是估算，实际效果仍需通过工站试读验证。
/// </summary>
public static class PlcReadPlanAnalyzer
{
    /// <summary>一次通信请求的估算成本（约等于往返与协议开销折算的字数）。</summary>
    public const int RequestOverheadUnits = 64;

    private static readonly int[] CandidateGaps = [0, 4, 8, 16, 32, 64, 128, 256];

    public static PlcReadCostAssessment Assess(Station station, PlcConnection connection)
    {
        ArgumentNullException.ThrowIfNull(station);
        ArgumentNullException.ThrowIfNull(connection);
        try
        {
            var plan = StationAcquisitionPlanner.Compile(station, connection);
            var requests = plan.Requests.Values.ToList();
            var maxWords = Math.Max(1, PlcCapabilities.For(connection.Brand).MaxWordsPerRead);
            var currentGap = Math.Max(0, connection.MergeGapWords);
            return AssessCore(
                requests,
                maxWords,
                currentGap,
                connection.Id,
                station.Id,
                station.Code,
                station.Name);
        }
        catch (PlcDriverException ex)
        {
            return new PlcReadCostAssessment(
                connection.Id, station.Id, station.Code, station.Name,
                0, 0, 0, 0, 0, Math.Max(0, connection.MergeGapWords), Math.Max(0, connection.MergeGapWords), 0, 0,
                false, $"工站读取计划无法编译：{ex.Message}", ex.Message);
        }
    }

    public static PlcReadPlanSummary Summarize(
        PlcConnection connection,
        IEnumerable<Station> stations)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);
        var assessments = stations
            .Where(station => station.PlcConnectionId == connection.Id)
            .OrderBy(station => station.Sequence)
            .ThenBy(station => station.Id)
            .Select(station => Assess(station, connection))
            .ToList();
        var valid = assessments.Where(item => item.Ok).ToList();
        var errors = assessments.Where(item => !item.Ok).Select(item => $"{item.StationCode}: {item.Error}").ToList();
        var blockCount = valid.Sum(item => item.BlockCount);
        var recommendedBlocks = valid.Sum(item => item.RecommendedBlockCount);
        var pointCount = valid.Sum(item => item.PointCount);
        var words = valid.Sum(item => item.TotalWordsRead);
        var cost = valid.Sum(item => item.EstimatedCost);
        var recommendedGap = valid.Count == 0
            ? Math.Max(0, connection.MergeGapWords)
            : valid.OrderByDescending(item => item.BlockCount - item.RecommendedBlockCount)
                .ThenBy(item => item.RecommendedMergeGapWords)
                .First().RecommendedMergeGapWords;
        var canImprove = valid.Any(item => item.CanImprove) && recommendedBlocks < blockCount;
        string suggestion;
        if (canImprove)
        {
            suggestion = $"地址较分散，建议调整寄存器分配。当前读取需要 {blockCount} 次通信，优化后预计可减少至 {recommendedBlocks} 次，实际效果需通过试读验证。";
        }
        else if (valid.Count == 0)
        {
            suggestion = errors.Count == 0
                ? "该 PLC 下还没有配置工站点位。"
                : $"读取计划尚无法评估：{string.Join("；", errors.Take(3))}";
        }
        else
        {
            suggestion = $"当前读取计划已较紧凑（{blockCount} 次通信 / {words} 字），未发现更低成本的合并方案；调整后实际效果需通过试读验证。";
        }

        return new PlcReadPlanSummary(
            connection.Id,
            assessments.Count,
            pointCount,
            blockCount,
            words,
            cost,
            Math.Max(0, connection.MergeGapWords),
            recommendedGap,
            recommendedBlocks,
            canImprove,
            suggestion,
            assessments,
            errors);
    }

    /// <summary>
    /// 按当前合并间隙与单次最大读取字数，列出每条工站在该 PLC 上实际形成的分块读取边界。
    /// 与 <see cref="Assess"/> 使用同一套编译与分块逻辑，供地址内存地图展示"读取块覆盖到哪些地址"。
    /// </summary>
    public static PlcReadBlockAnalysis AnalyzeBlocks(PlcConnection connection, IEnumerable<Station> stations)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(stations);
        var blocks = new List<PlcReadBlockBoundary>();
        var errors = new List<string>();
        var maxWords = Math.Max(1, PlcCapabilities.For(connection.Brand).MaxWordsPerRead);
        var mergeGap = Math.Max(0, connection.MergeGapWords);

        foreach (var station in stations
                     .Where(station => station.PlcConnectionId == connection.Id)
                     .OrderBy(station => station.Sequence)
                     .ThenBy(station => station.Id))
        {
            try
            {
                var plan = StationAcquisitionPlanner.Compile(station, connection);
                var requests = plan.Requests.Values.ToList();
                var readPlan = ReadPlanBuilder.Build(requests, maxWords, mergeGap);
                for (var blockIndex = 0; blockIndex < readPlan.Blocks.Count; blockIndex++)
                {
                    var block = readPlan.Blocks[blockIndex];
                    var stride = block.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
                    var endOffset = block.StartOffset + Math.Max(0, block.WordCount - 1) * stride;
                    var startText = PlcAddressOccupancy.FormatOffset(
                        connection.Brand, block.Area, block.StartOffset, block.OffsetUnit);
                    var endText = PlcAddressOccupancy.FormatOffset(
                        connection.Brand, block.Area, endOffset, block.OffsetUnit);
                    var rangeText = block.WordCount <= 1 ? startText : $"{startText}～{endText}";
                    var keys = readPlan.Items
                        .Where(item => item.Value.Any(slice => slice.BlockIndex == blockIndex))
                        .Select(item => item.Key)
                        .OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    blocks.Add(new PlcReadBlockBoundary(
                        connection.Id,
                        station.Id,
                        station.Code,
                        station.Name,
                        block.Area,
                        block.StartOffset,
                        endOffset,
                        block.OffsetUnit,
                        block.WordCount,
                        startText,
                        endText,
                        rangeText,
                        keys));
                }
            }
            catch (Exception ex) when (ex is PlcDriverException or ArgumentException)
            {
                errors.Add($"{station.Code}: {ex.Message}");
            }
        }

        return new PlcReadBlockAnalysis(blocks, errors);
    }

    /// <summary>纯请求级评估，供测试与离线分析直接使用，不依赖完整工站实体。</summary>
    public static PlcReadCostAssessment AssessRequests(
        IReadOnlyList<AddressReadRequest> requests,
        int maxWordsPerRead,
        int currentMergeGapWords,
        int plcConnectionId = 0,
        int stationId = 0,
        string stationCode = "ST",
        string stationName = "")
    {
        ArgumentNullException.ThrowIfNull(requests);
        return AssessCore(
            requests,
            Math.Max(1, maxWordsPerRead),
            Math.Max(0, currentMergeGapWords),
            plcConnectionId,
            stationId,
            stationCode,
            stationName);
    }

    private static PlcReadCostAssessment AssessCore(
        IReadOnlyList<AddressReadRequest> requests,
        int maxWordsPerRead,
        int currentGap,
        int plcConnectionId,
        int stationId,
        string stationCode,
        string stationName)
    {
        var pointCount = requests.Count;
        var usefulWords = requests.Sum(request => request.WordCount);
        var currentPlan = ReadPlanBuilder.Build(requests, maxWordsPerRead, currentGap);
        var currentBlocks = currentPlan.Blocks.Count;
        var currentWords = currentPlan.Blocks.Sum(block => block.WordCount);
        var currentCost = Cost(currentBlocks, currentWords);

        var bestGap = currentGap;
        var bestBlocks = currentBlocks;
        var bestCost = currentCost;
        foreach (var gap in CandidateGaps.Where(gap => gap != currentGap))
        {
            var plan = ReadPlanBuilder.Build(requests, maxWordsPerRead, gap);
            var blocks = plan.Blocks.Count;
            var words = plan.Blocks.Sum(block => block.WordCount);
            var cost = Cost(blocks, words);
            if (cost < bestCost || (cost == bestCost && blocks < bestBlocks))
            {
                bestGap = gap;
                bestBlocks = blocks;
                bestCost = cost;
            }
        }

        var canImprove = bestBlocks < currentBlocks && bestCost < currentCost;
        if (!canImprove)
        {
            bestGap = currentGap;
            bestBlocks = currentBlocks;
            bestCost = currentCost;
        }

        var suggestion = canImprove
            ? $"当前读取需要 {currentBlocks} 次通信，优化后预计可减少至 {bestBlocks} 次（建议合并间隙 {currentGap} → {bestGap} 字），实际效果需通过试读验证。"
            : $"当前读取计划已较紧凑（{currentBlocks} 次通信 / {currentWords} 字），未发现更低成本的合并方案；调整后实际效果需通过试读验证。";

        return new PlcReadCostAssessment(
            plcConnectionId,
            stationId,
            stationCode,
            stationName,
            pointCount,
            currentBlocks,
            currentWords,
            usefulWords,
            currentCost,
            currentGap,
            bestGap,
            bestBlocks,
            bestCost,
            canImprove,
            suggestion);
    }

    private static double Cost(int blocks, int words)
        => blocks * RequestOverheadUnits + words;
}
