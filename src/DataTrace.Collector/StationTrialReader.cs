using System.Diagnostics;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 试读的实现：复用采集链路现成的三件套（读计划编译、字块读取、解码与限值判定），
/// 在进入任何副作用之前返回。
/// </summary>
/// <remarks>
/// 两处刻意的偏离，都是为了"配置验证"这个目的：
/// <list type="number">
/// <item>不经 <see cref="CollectEvaluator"/> —— 它在产品位空位时会跳过该位点位，
/// 而试读要看到"我配的每个点位都读到了什么"，空位也要读出来。</item>
/// <item>文件源点位自己读文件，<b>不复用 <see cref="FileSourceReader"/></b> ——
/// 后者一定先归档再解析，而归档本身就是副作用。</item>
/// </list>
/// 解码与判定仍走同一套 <see cref="ValueCodec"/> 与 <see cref="LimitEvaluator"/>，与真采口径一致。
/// </remarks>
public sealed class StationTrialReader : IStationTrialReader
{
    /// <summary>单次试读上限。PLC 未连接时会先走重连（3 次 × 2 秒），必须有个头。</summary>
    private const int TimeoutMs = 10_000;

    /// <summary>原始字最多显示几个，超出省略 —— 曲线块动辄上千字，全铺出来只会淹没页面。</summary>
    private const int MaxRawWords = 8;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IPlcQueueAccess _queues;
    private readonly ILogger<StationTrialReader> _logger;
    private readonly INonProductionWorkGate _nonProductionGate;

    public StationTrialReader(
        IServiceScopeFactory scopeFactory,
        IPlcQueueAccess queues,
        ILogger<StationTrialReader> logger,
        INonProductionWorkGate? nonProductionGate = null)
    {
        _scopeFactory = scopeFactory;
        _queues = queues;
        _logger = logger;
        _nonProductionGate = nonProductionGate ?? AlwaysOpenNonProductionWorkGate.Instance;
    }

    public string? UnavailableReason(int plcConnectionId)
    {
        if (_nonProductionGate.IsThrottled(plcConnectionId, NonProductionWorkKind.TrialRead, out var throttleReason))
        {
            return throttleReason;
        }

        if (!_queues.TryGetTrialQueue(plcConnectionId, out var queue, out var reason))
        {
            return reason;
        }

        // 冷却期内队列会立刻失败，不如提前说清楚，省得用户点了按钮等一个必然的失败。
        return queue.IsCoolingDown
            ? "PLC 处于断线冷却期（刚怀疑断过线），冷却结束后再试读。"
            : null;
    }

    public async Task<StationTrialResult> ReadAsync(
        Station station,
        PlcConnection connection,
        CancellationToken cancellationToken = default)
    {
        var at = DateTime.Now;
        var sw = Stopwatch.StartNew();

        if (_nonProductionGate.IsThrottled(connection.Id, NonProductionWorkKind.TrialRead, out var throttleReason))
        {
            return Failed(at, sw, throttleReason ?? "慢工站/积压期间已暂停非生产试读。");
        }

        if (!_queues.TryGetTrialQueue(connection.Id, out var queue, out var reason))
        {
            return Failed(at, sw, reason ?? "该工站的 PLC 连接不可用。");
        }

        if (queue.IsCoolingDown)
        {
            return Failed(at, sw, "PLC 处于断线冷却期，暂不能试读。");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeoutMs);

        // 地址非法在 Compile 里抛：这正是试读最该抓的错，如实报出来，不让页面崩。
        StationAcquisitionPlan plan;
        try
        {
            plan = StationAcquisitionPlanner.Compile(station, connection, queue.Driver);
        }
        catch (PlcDriverException ex)
        {
            _logger.LogWarning(ex, "工站 {Station} 试读：读计划无法编译", station.Code);
            return Failed(at, sw, ex.Message);
        }

        var capability = plan.Capability ?? PlcConnectionCapabilityTable.For(connection, queue.Driver.Capabilities);
        ushort[][] buffers;
        IReadOnlyList<long> blockElapsedMs;
        try
        {
            // 工程师试读是交互式操作，使用高优先级；配额仍保证正常采集的最低份额。
            var blockRead = await StationBlockReader.ReadTimedAsync(
                plan, queue, timeout.Token, PlcQueuePriority.High).ConfigureAwait(false);
            buffers = blockRead.Buffers;
            blockElapsedMs = blockRead.BlockElapsedMs;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return Failed(at, sw, $"试读超时（超过 {TimeoutMs / 1000} 秒）。PLC 可能未连接或链路不稳。");
        }
        catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException)
        {
            return Failed(at, sw, $"PLC 读取失败：{ex.Message}");
        }

        // 同一静态样本下比较逐点读与合并块读：块读只能减少请求次数，不能改变任何字的顺序或取值。
        IReadOnlyList<StationBlockComparison> comparisons;
        try
        {
            comparisons = await StationBlockReader.ComparePointAndBlockAsync(
                plan, queue, buffers, blockElapsedMs, timeout.Token, PlcQueuePriority.High).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            comparisons = [new StationBlockComparison("all", "", 0, false, 0, 0, "逐点/块读对比超时")];
        }
        catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException)
        {
            comparisons = [new StationBlockComparison("all", "", 0, false, 0, 0, $"逐点/块读对比失败：{ex.Message}")];
        }

        var comparisonByKey = comparisons
            .GroupBy(c => c.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var trigger = await ReadTriggerAsync(station, queue, capability, timeout.Token).ConfigureAwait(false);
        var palletCode = TryPalletCode(station, connection, plan.Plan, buffers);
        var occupied = TryOccupied(plan.Plan, buffers);
        var (fileValues, fileError) = ReadFileValues(station);

        // 取不到配置快照不算失败：回落到点位默认限值，试读的其余结论照常给。
        var config = await SnapshotAsync(timeout.Token).ConfigureAwait(false);
        var recipe = config is null ? null : SessionRecipe.Select(config, station.IsFirstStation, frozenCode: null);

        var tags = BuildTags(
            station, connection, plan.Plan, buffers, blockElapsedMs, comparisonByKey,
            capability.ByteOrderText, fileValues, recipe);
        var curves = BuildCurves(
            station, plan.Plan, buffers, blockElapsedMs, comparisonByKey, capability.ByteOrderText);

        sw.Stop();
        return new StationTrialResult(
            at,
            sw.ElapsedMilliseconds,
            plan.Plan.Blocks.Count,
            plan.Plan.Blocks.Sum(b => b.WordCount),
            trigger,
            palletCode,
            occupied,
            tags,
            curves,
            fileError)
        {
            ByteOrder = capability.ByteOrderText,
            CapabilitySummary = capability.Describe(),
            BlockComparisons = comparisons
        };
    }

    /// <summary>
    /// 触发地址单独读一个字。它不进读计划（采集只在扫描循环里读它），
    /// 但"当前触发值 vs 配置期望值"恰恰是地址配错时最直接的证据。
    /// </summary>
    private async Task<StationTrialTrigger> ReadTriggerAsync(
        Station station,
        PlcRequestQueue queue,
        PlcConnectionCapability capability,
        CancellationToken cancellationToken)
    {
        var byteOrder = capability.ByteOrderText;
        if (string.IsNullOrWhiteSpace(station.TriggerAddress))
        {
            return new StationTrialTrigger("", station.TriggerValue, null, false, "未配置触发地址")
            {
                ByteOrder = byteOrder
            };
        }

        if (!capability.TryValidateAddress(
                station.TriggerAddress, PlcDataType.Int16, 0, 1, 0,
                out var address, out var addressError, parser: null))
        {
            return new StationTrialTrigger(station.TriggerAddress, station.TriggerValue, null, false, addressError ?? "触发地址无法解析")
            {
                ByteOrder = byteOrder
            };
        }

        var boundary = DescribeSingleAddress(address);
        var sw = Stopwatch.StartNew();
        try
        {
            var words = await queue.ReadWordsAsync(
                address, 1, PlcQueuePriority.High, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            if (words.Length == 0)
            {
                return new StationTrialTrigger(station.TriggerAddress, station.TriggerValue, null, false, "读到空")
                {
                    BlockBoundary = boundary,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    ByteOrder = byteOrder
                };
            }

            var value = words[0];
            return new StationTrialTrigger(
                station.TriggerAddress,
                station.TriggerValue,
                value,
                (short)value == station.TriggerValue,
                null)
            {
                RawText = $"0x{value:X4}",
                BlockBoundary = boundary,
                ElapsedMs = sw.ElapsedMilliseconds,
                ByteOrder = byteOrder
            };
        }
        catch (Exception ex) when (ex is PlcDriverException or InvalidOperationException)
        {
            sw.Stop();
            return new StationTrialTrigger(station.TriggerAddress, station.TriggerValue, null, false, ex.Message)
            {
                BlockBoundary = boundary,
                ElapsedMs = sw.ElapsedMilliseconds,
                ByteOrder = byteOrder
            };
        }
    }

    /// <summary>
    /// 安全取字。
    /// </summary>
    /// <remarks>
    /// 驱动返回的块可能比请求的短（PLC 断帧、越界），而 <see cref="ReadPlan.GetWords"/> 在这种情况下
    /// 会直接抛（它用 Array.Copy，不检查源长度）。试读必须把这变成"这一项没读齐"，
    /// 而不是让整次试读连带失败 —— 别的点位的信息仍然有价值。
    /// </remarks>
    private static bool TryGetWords(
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

    /// <summary>产品位有没有料。没配有料地址时返回 null（约定为恒为有料）。</summary>
    private static bool? TryOccupied(ReadPlan plan, IReadOnlyList<ushort[]> buffers)
    {
        if (!plan.Items.ContainsKey("occ_1"))
        {
            return null;
        }

        return TryGetWords(plan, buffers, "occ_1", out var words) && words.Length > 0 && words[0] != 0;
    }

    private static string? TryPalletCode(
        Station station,
        PlcConnection connection,
        ReadPlan plan,
        ushort[][] buffers)
    {
        try
        {
            var code = StationSampleDecoder.PalletCode(station, connection, plan, buffers);
            return string.IsNullOrWhiteSpace(code) ? null : code;
        }
        catch (Exception)
        {
            // 托盘码解不出来不该拖垮整次试读：其余点位的信息仍有价值。
            return null;
        }
    }

    private static List<StationTrialTag> BuildTags(
        Station station,
        PlcConnection connection,
        ReadPlan plan,
        IReadOnlyList<ushort[]> buffers,
        IReadOnlyList<long> blockElapsedMs,
        IReadOnlyDictionary<string, StationBlockComparison> comparisons,
        string byteOrder,
        IReadOnlyDictionary<int, SourceTagValue> fileValues,
        Recipe? recipe)
    {
        var result = new List<StationTrialTag>();
        foreach (var tag in station.Tags.Where(t => t.Enabled))
        {
            var fromFile = tag.Source == TagDataSource.JsonFile;
            string rawText;
            string? text = null;
            double? numeric = null;
            bool failed;
            var key = $"tag_{tag.Id}";
            var (boundary, elapsed) = fromFile
                ? ("", 0L)
                : DescribeBlocks(plan, key, blockElapsedMs);
            bool? blockMatch = !fromFile && comparisons.TryGetValue(key, out var comparison)
                ? comparison.Match
                : null;

            if (fromFile)
            {
                // 文件源没有"原始字"这回事；字段名已经在地址列里，这里留空避免重复。
                rawText = "";
                if (fileValues.TryGetValue(tag.Id, out var source))
                {
                    text = source.Text;
                    numeric = source.Numeric;
                }

                failed = tag.DataType == PlcDataType.String
                    ? string.IsNullOrWhiteSpace(text)
                    : numeric is null;
            }
            else
            {
                // 块短了也算没读到：完整数据拿不到，就不该拿半截去解码。
                var read = TryGetWords(plan, buffers, $"tag_{tag.Id}", out var words);
                failed = !read || words.Length == 0;
                rawText = failed
                    ? ""
                    : string.Join(' ', words.Take(MaxRawWords).Select(w => $"0x{w:X4}"))
                      + (words.Length > MaxRawWords ? $" …（共 {words.Length} 字）" : "");

                if (!failed)
                {
                    if (tag.DataType == PlcDataType.String)
                    {
                        text = ValueCodec.DecodeAscii(words, tag.Length, connection.StringHighByteFirst);
                    }
                    else
                    {
                        numeric = ValueCodec.DecodeNumeric(
                            words, tag.DataType, connection.FloatWordOrder, tag.Scale, tag.Offset);
                    }
                }
            }

            var limits = RecipeLimitResolver.Resolve(tag, recipe);

            // 字符串点位不判限（与真采一致）；"没读到"也不算"超限" —— 那是两件事。
            var status = failed || tag.DataType == PlcDataType.String
                ? LimitStatus.None
                : LimitEvaluator.Evaluate(limits, numeric, tag.IsRequired);

            result.Add(new StationTrialTag(
                tag.Name,
                tag.Address,
                fromFile,
                rawText,
                failed ? "—" : Display(tag.DataType == PlcDataType.String ? text : null, numeric, tag.Unit),
                failed,
                status == LimitStatus.OutOfSpec,
                status == LimitStatus.Warning,
                DescribeLimits(limits))
            {
                Unit = tag.Unit ?? "",
                BlockBoundary = boundary,
                ElapsedMs = elapsed,
                ByteOrder = byteOrder,
                PointVsBlockMatch = blockMatch
            });
        }

        return result;
    }

    private static List<StationTrialCurve> BuildCurves(
        Station station,
        ReadPlan plan,
        IReadOnlyList<ushort[]> buffers,
        IReadOnlyList<long> blockElapsedMs,
        IReadOnlyDictionary<string, StationBlockComparison> comparisons,
        string byteOrder)
    {
        var result = new List<StationTrialCurve>();
        foreach (var curve in station.Curves.Where(c => c.Enabled && c.PointCount > 0))
        {
            var series = curve.Series.ToList();
            var readOk = true;
            long elapsed = 0;
            var boundaries = new List<string>();
            bool? allMatch = series.Count == 0 ? null : true;
            foreach (var item in series)
            {
                var typeWords = ValueCodec.WordCountOf(item.DataType);
                var stride = Math.Max(typeWords, item.StrideWords);
                var expected = (curve.PointCount - 1) * stride + typeWords;
                var key = $"curve_{curve.Id}_{item.Id}";
                var (boundary, blockMs) = DescribeBlocks(plan, key, blockElapsedMs);
                if (boundary.Length > 0)
                {
                    boundaries.Add(boundary);
                }

                elapsed += blockMs;
                if (comparisons.TryGetValue(key, out var comparison) && !comparison.Match)
                {
                    allMatch = false;
                }

                if (!TryGetWords(plan, buffers, key, out var words) || words.Length < expected)
                {
                    readOk = false;
                    break;
                }
            }

            result.Add(new StationTrialCurve(
                curve.Name,
                series.FirstOrDefault()?.StartAddress ?? "",
                curve.PointCount,
                series.Count,
                readOk,
                readOk
                    ? $"{curve.PointCount} 点 · {series.Count} 序列读齐"
                    : $"{curve.PointCount} 点未读齐（字块不足）")
            {
                BlockBoundary = string.Join("；", boundaries),
                ElapsedMs = elapsed,
                ByteOrder = byteOrder,
                PointVsBlockMatch = allMatch
            });
        }

        return result;
    }

    private static (string Boundary, long ElapsedMs) DescribeBlocks(
        ReadPlan plan,
        string key,
        IReadOnlyList<long> blockElapsedMs)
    {
        if (!plan.Items.TryGetValue(key, out var slices) || slices.Count == 0)
        {
            return ("", 0);
        }

        var indices = slices.Select(s => s.BlockIndex).Distinct().OrderBy(i => i).ToList();
        var elapsed = indices.Where(i => i >= 0 && i < blockElapsedMs.Count).Sum(i => blockElapsedMs[i]);
        var parts = new List<string>();
        foreach (var index in indices)
        {
            if (index < 0 || index >= plan.Blocks.Count)
            {
                continue;
            }

            var block = plan.Blocks[index];
            var stride = block.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
            var start = block.StartOffset;
            var end = block.StartOffset + Math.Max(0, block.WordCount - 1) * stride;
            parts.Add(block.OffsetUnit == OffsetUnit.Byte && block.Area.StartsWith("DB", StringComparison.OrdinalIgnoreCase)
                ? $"{block.Area} 字节 {start}–{end}（块#{index + 1}，{block.WordCount} 字）"
                : $"{block.Area} {start}–{end}（块#{index + 1}，{block.WordCount} 字）");
        }

        return (string.Join("；", parts), elapsed);
    }

    private static string DescribeSingleAddress(PlcAddress address)
    {
        var stride = address.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
        var end = address.Offset + stride - 1;
        return address.OffsetUnit == OffsetUnit.Byte
            ? $"{address.Area} 字节 {address.Offset}–{end}（1 字 / 2 字节）"
            : $"{address.Area} {address.Offset}（1 字）";
    }

    /// <summary>
    /// 文件源点位的只读解析。
    /// </summary>
    /// <remarks>
    /// 刻意不复用 <see cref="FileSourceReader"/>：它会先把原始文件写进归档目录再解析，
    /// 而归档是副作用（试读承诺不落任何东西）。这里只复用它的两个纯解析器。
    /// </remarks>
    private static (IReadOnlyDictionary<int, SourceTagValue> Values, string? Error) ReadFileValues(Station station)
    {
        var fileTags = station.Tags.Where(t => t.Enabled && t.Source == TagDataSource.JsonFile).ToList();
        if (fileTags.Count == 0)
        {
            return (new Dictionary<int, SourceTagValue>(), null);
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(station.DataFilePath);
        }
        catch (Exception ex)
        {
            return (new Dictionary<int, SourceTagValue>(), $"数据文件读取失败：{ex.Message}");
        }

        var parsed = FileSourceContentParser.Parse(station, bytes);
        if (parsed.Status != FileSourceReadStatus.Ok)
        {
            var prefix = parsed.Status switch
            {
                FileSourceReadStatus.EncodingError => "数据文件编码错误：",
                FileSourceReadStatus.MissingColumn => "数据文件缺列：",
                FileSourceReadStatus.TypeMismatch => "数据文件字段类型不匹配：",
                _ => "数据文件解析失败："
            };
            return (parsed.Values, $"{prefix}{parsed.Error}");
        }

        return (parsed.Values, null);
    }

    /// <summary>取当前配置快照，只为了拿生效型号（限值覆盖来自型号）。取不到就回落到点位默认限值。</summary>
    private async Task<AppConfigurationSnapshot?> SnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            return await repo.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "试读读取配置快照失败，改用点位默认限值");
            return null;
        }
    }

    private static string Display(string? text, double? numeric, string? unit)
    {
        if (text is not null)
        {
            return string.IsNullOrWhiteSpace(text) ? "（空）" : text;
        }

        if (numeric is not double value)
        {
            return "—";
        }

        return string.IsNullOrWhiteSpace(unit) ? value.ToString("0.###") : $"{value.ToString("0.###")} {unit}";
    }

    private static string DescribeLimits(TagLimits limits)
    {
        if (!limits.HasAny)
        {
            return "不判定";
        }

        static string Number(double value) => value.ToString("0.###");
        return (limits.Lower, limits.Upper) switch
        {
            (double lower, double upper) => $"{Number(lower)}–{Number(upper)}",
            (double lower, null) => $"≥ {Number(lower)}",
            (null, double upper) => $"≤ {Number(upper)}",
            _ => "不判定"
        };
    }

    private static StationTrialResult Failed(DateTime at, Stopwatch sw, string error)
    {
        sw.Stop();
        return new StationTrialResult(
            at,
            sw.ElapsedMilliseconds,
            0,
            0,
            new StationTrialTrigger("", 0, null, false, null),
            null,
            null,
            [],
            [],
            error);
    }
}
