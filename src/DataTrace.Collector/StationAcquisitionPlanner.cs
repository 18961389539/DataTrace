using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;

namespace DataTrace.Collector;

/// <summary>
/// 一次采集要读的字块。配置版本不变时可以复用，不必每次触发都重新解析地址。
/// </summary>
public sealed class StationAcquisitionPlan
{
    public required ReadPlan Plan { get; init; }

    /// <summary>进入读计划的原始请求（地址与字数），用于逐点读/块读对比。</summary>
    public IReadOnlyDictionary<string, AddressReadRequest> Requests { get; init; }
        = new Dictionary<string, AddressReadRequest>(StringComparer.OrdinalIgnoreCase);

    /// <summary>编译时采用的连接能力表快照，试读页据此展示字序与上限。</summary>
    public PlcConnectionCapability? Capability { get; init; }
}

public static class StationAcquisitionPlanner
{
    public static StationAcquisitionPlan Compile(Station station, PlcConnection connection, IPlcDriver driver)
    {
        var compilation = StationAcquisitionContract.Compile(
            station, connection, new DriverAddressParser(driver), driver.Capabilities);
        if (!compilation.Ok)
        {
            throw new PlcDriverException(string.Join("；", compilation.Errors));
        }

        return new StationAcquisitionPlan
        {
            Plan = compilation.Plan,
            Requests = compilation.Requests.ToDictionary(x => x.Key, StringComparer.OrdinalIgnoreCase),
            Capability = compilation.Capability
        };
    }

    /// <summary>无驱动实例时按品牌解析器编译（配置校验与测试共用）。</summary>
    public static StationAcquisitionPlan Compile(Station station, PlcConnection connection)
    {
        var compilation = StationAcquisitionContract.Compile(station, connection);
        if (!compilation.Ok)
        {
            throw new PlcDriverException(string.Join("；", compilation.Errors));
        }

        return new StationAcquisitionPlan
        {
            Plan = compilation.Plan,
            Requests = compilation.Requests.ToDictionary(x => x.Key, StringComparer.OrdinalIgnoreCase),
            Capability = compilation.Capability
        };
    }

    public static IReadOnlyList<string> Validate(Station station, PlcConnection connection)
        => StationAcquisitionContract.ValidateForSave(station, connection);

    private sealed class DriverAddressParser(IPlcDriver driver) : IAddressParser
    {
        public bool TryParse(string text, out PlcAddress address) => driver.TryParseAddress(text, out address);
    }
}

/// <summary>字块读取结果与分块耗时，供试读页并列展示。</summary>
public sealed record StationBlockReadResult(
    ushort[][] Buffers,
    IReadOnlyList<long> BlockElapsedMs,
    long TotalElapsedMs);

/// <summary>同一静态样本的逐点读与块读对比结果。</summary>
public sealed record StationBlockComparison(
    string Key,
    string Address,
    int WordCount,
    bool Match,
    long PointReadMs,
    long BlockReadMs,
    string Detail);

public static class StationBlockReader
{
    public static async Task<ushort[][]> ReadAsync(
        StationAcquisitionPlan plan,
        PlcRequestQueue queue,
        CancellationToken cancellationToken,
        PlcQueuePriority priority = PlcQueuePriority.Normal)
        => (await ReadTimedAsync(plan, queue, cancellationToken, priority).ConfigureAwait(false)).Buffers;

    public static async Task<StationBlockReadResult> ReadTimedAsync(
        StationAcquisitionPlan plan,
        PlcRequestQueue queue,
        CancellationToken cancellationToken,
        PlcQueuePriority priority = PlcQueuePriority.Normal)
    {
        var buffers = new ushort[plan.Plan.Blocks.Count][];
        var timings = new long[plan.Plan.Blocks.Count];
        var total = Stopwatch.StartNew();
        for (var i = 0; i < plan.Plan.Blocks.Count; i++)
        {
            var block = plan.Plan.Blocks[i];
            var sw = Stopwatch.StartNew();
            buffers[i] = await queue.ReadWordsAsync(
                    block.StartAddress(), block.WordCount, priority, cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();
            timings[i] = sw.ElapsedMilliseconds;
        }

        total.Stop();
        return new StationBlockReadResult(buffers, timings, total.ElapsedMilliseconds);
    }

    /// <summary>
    /// 对同一静态样本比较逐点读与合并块读：块读只是减少请求次数，不能改变任何字的顺序或取值。
    /// 试读页在信任合并读取前调用；采集热路径不调用，避免无谓翻倍读取。
    /// </summary>
    public static async Task<IReadOnlyList<StationBlockComparison>> ComparePointAndBlockAsync(
        StationAcquisitionPlan plan,
        PlcRequestQueue queue,
        IReadOnlyList<ushort[]> blockBuffers,
        IReadOnlyList<long> blockElapsedMs,
        CancellationToken cancellationToken,
        PlcQueuePriority priority = PlcQueuePriority.Normal)
    {
        var comparisons = new List<StationBlockComparison>();
        foreach (var (key, request) in plan.Requests)
        {
            var blockMs = 0L;
            if (plan.Plan.Items.TryGetValue(key, out var slices))
            {
                foreach (var blockIndex in slices.Select(s => s.BlockIndex).Distinct())
                {
                    if (blockIndex >= 0 && blockIndex < blockElapsedMs.Count)
                    {
                        blockMs += blockElapsedMs[blockIndex];
                    }
                }
            }

            if (!TryGetWords(plan.Plan, blockBuffers, key, out var blockWords))
            {
                comparisons.Add(new StationBlockComparison(
                    key, Describe(request.Address), request.WordCount, false, 0, blockMs, "块读切片不足"));
                continue;
            }

            var sw = Stopwatch.StartNew();
            try
            {
                var pointWords = await queue.ReadWordsAsync(
                    request.Address, request.WordCount, priority, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                var match = pointWords.SequenceEqual(blockWords);
                comparisons.Add(new StationBlockComparison(
                    key,
                    Describe(request.Address),
                    request.WordCount,
                    match,
                    sw.ElapsedMilliseconds,
                    blockMs,
                    match ? "一致" : $"不一致：逐点 {pointWords.Length} 字 / 块读 {blockWords.Length} 字"));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException)
            {
                sw.Stop();
                comparisons.Add(new StationBlockComparison(
                    key, Describe(request.Address), request.WordCount, false,
                    sw.ElapsedMilliseconds, blockMs, $"逐点读失败：{ex.Message}"));
            }
        }

        return comparisons;
    }

    internal static bool TryGetWords(
        ReadPlan plan,
        IReadOnlyList<ushort[]> buffers,
        string key,
        out ushort[] words)
    {
        words = [];
        if (!plan.Items.TryGetValue(key, out var slices))
        {
            return false;
        }

        foreach (var slice in slices)
        {
            if (slice.BlockIndex >= buffers.Count
                || buffers[slice.BlockIndex].Length < slice.OffsetInBlock + slice.WordCount)
            {
                return false;
            }
        }

        words = plan.GetWords(key, buffers);
        return true;
    }

    private static string Describe(PlcAddress address)
        => string.IsNullOrWhiteSpace(address.Original) ? $"{address.Area}{address.Offset}" : address.Original;
}

public static class StationSampleDecoder
{
    public static string PalletCode(Station station, PlcConnection connection, ReadPlan plan, ushort[][] buffers)
    {
        var palletWords = plan.GetWords("pallet", buffers);
        return station.PalletCodeDataType == PlcDataType.String
            ? ValueCodec.DecodeAscii(palletWords, station.PalletCodeLength, connection.StringHighByteFirst)
            : ((int)ValueCodec.DecodeNumeric(palletWords, station.PalletCodeDataType, connection.FloatWordOrder, 1, 0)).ToString();
    }
}
