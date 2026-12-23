using System.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 单点只读试读的实现：PLC 点走现成的只读探针（优先复用采集队列），文件点只读解析，不触发任何采集握手。
/// </summary>
/// <remarks>
/// 解码与限值判定统一交给 <see cref="TrialTagDecoder"/>，与工站试读/正式采集保持一致；
/// 同一 PLC 的读取闸门由 <see cref="IPlcConnectionProbe"/> 与 <see cref="IStationTrialReader"/> 共用单据，
/// 本服务再对文件源按工站维度串行，保证多个试读请求不会重叠执行。
/// </remarks>
public sealed class TagTrialReader : ITagTrialReader
{
    private readonly IPlcConnectionProbe _probe;
    private readonly ILogger<TagTrialReader> _logger;
    private readonly INonProductionWorkGate _nonProductionGate;
    private readonly TrialRequestGate _requests;

    public TagTrialReader(
        IPlcConnectionProbe probe,
        ILogger<TagTrialReader> logger,
        INonProductionWorkGate? nonProductionGate = null,
        TrialRequestGate? requests = null)
    {
        _probe = probe;
        _logger = logger;
        _nonProductionGate = nonProductionGate ?? AlwaysOpenNonProductionWorkGate.Instance;
        _requests = requests ?? new TrialRequestGate();
    }

    public string? UnavailableReason(int plcConnectionId)
    {
        if (_requests.IsBusy(TrialRequestGate.PlcKey(plcConnectionId)))
        {
            return TrialRequestGate.BusyMessage;
        }

        return _nonProductionGate.IsThrottled(plcConnectionId, NonProductionWorkKind.TrialRead, out var reason)
            ? reason
            : null;
    }

    public async Task<TagTrialResult> ReadAsync(
        TagTrialRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // 克隆点位：读取期间界面可能继续改表单，不能把未固定的配置带进解码。
        var tag = request.Tag.Clone();
        tag.Address = tag.Address?.Trim() ?? "";
        tag.Enabled = true;

        if (tag.Source == TagDataSource.Computed)
        {
            var sw = Stopwatch.StartNew();
            return TagTrialResult.Failed(
                DateTime.Now,
                sw.Elapsed.TotalMilliseconds,
                tag,
                "计算点位依赖同工站其他点位，请使用多点联合试读或工站试读查看计算结果");
        }

        if (tag.Source == TagDataSource.JsonFile)
        {
            var fileKey = TrialRequestGate.FileKey(request.Station?.Id ?? 0);
            if (!_requests.TryEnter(fileKey, out var busy))
            {
                var busySw = Stopwatch.StartNew();
                return TagTrialResult.Failed(DateTime.Now, busySw.Elapsed.TotalMilliseconds, tag, busy ?? TrialRequestGate.BusyMessage);
            }

            try
            {
                return ReadFile(request, tag);
            }
            finally
            {
                _requests.Exit(fileKey);
            }
        }

        var connection = request.Connection;
        if (connection is null)
        {
            var sw = Stopwatch.StartNew();
            return TagTrialResult.Failed(DateTime.Now, sw.Elapsed.TotalMilliseconds, tag, "未关联 PLC 连接，无法试读");
        }

        if (_nonProductionGate.IsThrottled(connection.Id, NonProductionWorkKind.TrialRead, out var throttleReason))
        {
            var sw = Stopwatch.StartNew();
            return TagTrialResult.Failed(
                DateTime.Now,
                sw.Elapsed.TotalMilliseconds,
                tag,
                throttleReason ?? "慢工站/积压期间已暂停非生产试读。");
        }

        if (string.IsNullOrWhiteSpace(tag.Address))
        {
            var sw = Stopwatch.StartNew();
            return TagTrialResult.Failed(DateTime.Now, sw.Elapsed.TotalMilliseconds, tag, "请先填写 PLC 地址");
        }

        // 探针内部用共享闸门按 PLC 连接串行：与工站试读/连接页读取测试不会重叠。
        var probe = await _probe.ReadAsync(
            connection, tag.Address, tag.DataType, tag.Length, cancellationToken);
        var elapsedMs = probe.ElapsedPreciseMs > 0 ? probe.ElapsedPreciseMs : probe.ElapsedMs;
        if (!probe.Ok)
        {
            _logger.LogInformation("单点试读失败 {Connection} {Address}: {Error}", connection.Name, tag.Address, probe.Error);
            return TagTrialResult.Failed(probe.At, elapsedMs, tag, probe.Error ?? "读取失败") with
            {
                Words = probe.Words,
                RawText = TrialTagDecoder.FormatRawWords(probe.Words),
                ByteOrder = probe.ByteOrder,
                BlockBoundary = probe.BlockBoundary,
                UsedCollectorQueue = probe.UsedCollectorQueue
            };
        }

        if (probe.Words.Length == 0)
        {
            return TagTrialResult.Failed(probe.At, elapsedMs, tag, "读取结果缺少原始字") with
            {
                ByteOrder = probe.ByteOrder,
                BlockBoundary = probe.BlockBoundary,
                UsedCollectorQueue = probe.UsedCollectorQueue
            };
        }

        var decoded = TrialTagDecoder.DecodePlc(tag, connection, probe.Words, request.Recipe);
        return new TagTrialResult(
            probe.At,
            elapsedMs,
            true,
            null,
            tag.Address,
            tag.DataType,
            tag.Source,
            probe.Words,
            decoded.RawText,
            decoded.RawNumeric,
            decoded.Text,
            decoded.EngineeringValue,
            decoded.Status,
            decoded.StatusMessage,
            tag.Unit ?? "",
            probe.ByteOrder,
            probe.BlockBoundary,
            probe.UsedCollectorQueue)
        {
            Quality = decoded.Quality,
            QualityReason = decoded.QualityReason
        };
    }

    /// <summary>
    /// 文件源只读解析：与采集共用 <see cref="FileSourceContentParser"/> 的纯解析入口，
    /// 不经过会先归档的 <see cref="FileSourceReader"/>，因此不会产生任何副作用。
    /// </summary>
    private TagTrialResult ReadFile(TagTrialRequest request, TagDefinition tag)
    {
        var at = DateTime.Now;
        var sw = Stopwatch.StartNew();

        TagTrialResult Fail(string error)
            => TagTrialResult.Failed(at, sw.Elapsed.TotalMilliseconds, tag, error);

        if (string.IsNullOrWhiteSpace(request.DataFilePath))
        {
            return Fail("工站尚未配置数据文件路径，无法试读");
        }

        if (string.IsNullOrWhiteSpace(tag.Address))
        {
            return Fail("请先填写文件字段名");
        }

        // FileSourceContentParser 用点位 Id 作为结果字典键；未保存的新点位给一个临时 Id。
        if (tag.Id <= 0)
        {
            tag.Id = 1;
        }

        try
        {
            var bytes = File.ReadAllBytes(request.DataFilePath);
            var previewStation = new Station
            {
                Id = request.Station?.Id ?? 0,
                Code = request.Station?.Code ?? "",
                DataFilePath = request.DataFilePath,
                DataFileFormat = request.FileFormat,
                DataFileEventField = request.Station?.DataFileEventField ?? "",
                Tags = [tag]
            };
            var parsed = FileSourceContentParser.Parse(previewStation, bytes);
            if (parsed.Status != FileSourceReadStatus.Ok)
            {
                return Fail(parsed.Error ?? "数据文件解析失败");
            }

            if (!parsed.Values.TryGetValue(tag.Id, out var value))
            {
                var missing = parsed.MissingFields.FirstOrDefault();
                return Fail(
                    missing.Field is { Length: > 0 } field
                        ? $"数据文件里缺少字段「{field}」"
                        : "数据文件里没有该字段，或字段值为空");
            }

            var decoded = TrialTagDecoder.DecodeFile(tag, value.Numeric, value.Text, request.Recipe);
            return new TagTrialResult(
                at,
                sw.Elapsed.TotalMilliseconds,
                true,
                null,
                tag.Address,
                tag.DataType,
                tag.Source,
                [],
                "",
                decoded.RawNumeric,
                decoded.Text,
                decoded.EngineeringValue,
                decoded.Status,
                decoded.StatusMessage,
                tag.Unit ?? "",
                "",
                "",
                null)
            {
                Quality = decoded.Quality,
                QualityReason = decoded.QualityReason
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail($"数据文件读取失败：{ex.Message}");
        }
    }
}
