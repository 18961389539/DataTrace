using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Security;

namespace DataTrace.Plc.Planning;

public enum DeviceConfirmationOutcomeKind
{
    Confirmed = 0,
    AlreadyAcknowledged = 1,
    Rejected = 2,
    EventChanged = 3,
    AckMismatch = 4,
    ResultUnknown = 5,
    DeviceWriteFailed = 6
}

public sealed record DeviceConfirmationResult(
    DeviceConfirmationOutcomeKind Kind,
    long EventId,
    short ResultCode,
    ushort[] RequestWords,
    ushort[]? AckWords,
    long? ObservedEventId,
    string? Error,
    PlcWriteValidationResult? Validation = null)
{
    public bool Ok => Kind is DeviceConfirmationOutcomeKind.Confirmed or DeviceConfirmationOutcomeKind.AlreadyAcknowledged;

    /// <summary>读回块里出现非零字，说明 PLC 已给出与原请求不同的持久回执。</summary>
    public bool AckPresent => AckWords is { } ack && ack.Any(word => word != 0);
}

/// <summary>
/// 可选 PLC 条件确认协议。安全性由 PLC 侧原子校验当前事件和幂等处理保证，不能用普通触发位模拟。
/// 固定低字在前的 UInt64 身份；零为未就绪，设备重启和托盘复用均不能复用身份。
/// </summary>
public static class DeviceEventProtocol
{
    public static string DescribeWords(IReadOnlyList<ushort>? words)
        => words is null || words.Count == 0
            ? "无"
            : string.Join(",", words.Select(word => word.ToString()));

    public static bool TryDecodeIdentity(IReadOnlyList<ushort> words, out long identity)
    {
        identity = 0;
        if (words.Count < 4)
        {
            return false;
        }

        var value = (ulong)words[0] | ((ulong)words[1] << 16) | ((ulong)words[2] << 32) | ((ulong)words[3] << 48);
        if (value == 0)
        {
            return false;
        }

        identity = unchecked((long)value);
        return true;
    }

    public static bool Enabled(Station station) => !string.IsNullOrWhiteSpace(station.EventIdAddress)
        || !string.IsNullOrWhiteSpace(station.ConfirmationRequestAddress)
        || !string.IsNullOrWhiteSpace(station.ConfirmationAckAddress);

    public static string? ConfigurationError(Station station, Domain.Enums.PlcBrand brand)
    {
        if (!Enabled(station)) return null;
        var blocks = new List<(PlcAddress Address, int Words)>();
        foreach (var (text, length) in new[]
        {
            (station.EventIdAddress, 4), (station.ConfirmationRequestAddress, 5),
            (station.ConfirmationAckAddress, 5), (station.TriggerAddress, 1)
        })
        {
            if (!PlcAddressValidator.TryValidate(brand, text, out var address, out var error))
                return $"条件确认协议地址无效：{error}";
            var stride = address.OffsetUnit == OffsetUnit.Byte ? 2 : 1;
            if (blocks.Any(block => block.Address.Area == address.Area
                && block.Address.OffsetUnit == address.OffsetUnit
                && address.Offset < block.Address.Offset + block.Words * stride
                && block.Address.Offset < address.Offset + length * stride))
                return "事件号、确认请求、确认回执及触发寄存器不能相互重叠";
            blocks.Add((address, length));
        }
        return null;
    }

    public static long DecodeIdentity(IReadOnlyList<ushort> words)
    {
        if (words.Count < 4) throw new PlcDriverException("设备事件号响应不足4字");
        var value = (ulong)words[0] | ((ulong)words[1] << 16) | ((ulong)words[2] << 32) | ((ulong)words[3] << 48);
        if (value == 0) throw new PlcDriverException("设备事件号为0，PLC条件确认协议尚未就绪");
        return unchecked((long)value);
    }

    public static ushort[] Request(long eventId, short resultCode)
    {
        if (eventId == 0) throw new ArgumentOutOfRangeException(nameof(eventId));
        var value = unchecked((ulong)eventId);
        return [(ushort)value, (ushort)(value >> 16), (ushort)(value >> 32), (ushort)(value >> 48), unchecked((ushort)resultCode)];
    }

    private static PlcAddress Address(PlcRequestQueue queue, string text)
    {
        if (!queue.Driver.TryParseAddress(text, out var address) || address.IsBit)
            throw new PlcDriverException("条件确认协议需要有效字地址");
        return address;
    }

    public static async Task<long> ReadIdentityAsync(
        PlcRequestQueue queue,
        string address,
        CancellationToken token,
        PlcQueuePriority priority = PlcQueuePriority.High)
        => DecodeIdentity(await queue.ReadWordsAsync(Address(queue, address), 4, priority, token).ConfigureAwait(false));

    public static async Task<ushort[]> ReadAckWordsAsync(
        PlcRequestQueue queue,
        Station station,
        CancellationToken token,
        PlcQueuePriority priority = PlcQueuePriority.High)
        => await queue.ReadWordsAsync(
            Address(queue, station.ConfirmationAckAddress), 5, priority, token).ConfigureAwait(false);

    /// <summary>只读持久确认块，检查 PLC 是否确认了指定事件号与结果码；绝不发起新的确认写入。</summary>
    public static async Task<bool> ReadAcknowledgedAsync(
        PlcRequestQueue queue,
        Station station,
        long eventId,
        short resultCode,
        CancellationToken token,
        PlcQueuePriority priority = PlcQueuePriority.High)
    {
        var ack = await ReadAckWordsAsync(queue, station, token, priority).ConfigureAwait(false);
        return ack.SequenceEqual(Request(eventId, resultCode));
    }

    /// <summary>先核对持久回执，再核对当前事件；只写独立请求块，绝不写普通触发寄存器。</summary>
    public static async Task<bool> ConfirmAsync(
        PlcRequestQueue queue,
        Station station,
        long eventId,
        short resultCode,
        CancellationToken token,
        PlcQueuePriority priority = PlcQueuePriority.High)
        => (await ConfirmDetailedAsync(queue, station, eventId, resultCode, token, priority).ConfigureAwait(false)).Ok;

    /// <summary>
    /// 条件确认的完整结果：保留原请求与读回值，区分事件号变化、回执码不一致、写入被拒绝与超时未知。
    /// 写入前重复核对事件号；事件号变化立即停止旧请求，绝不把旧结果写到新事件。
    /// </summary>
    public static async Task<DeviceConfirmationResult> ConfirmDetailedAsync(
        PlcRequestQueue queue,
        Station station,
        long eventId,
        short resultCode,
        CancellationToken token,
        PlcQueuePriority priority = PlcQueuePriority.High,
        PlcWriteGuard? guard = null,
        string actor = "collector",
        string? connectionFingerprint = null,
        int? stationId = null,
        string? stationCode = null,
        PlcBrand? brand = null,
        string? recordKey = null,
        PlcWritePurpose purpose = PlcWritePurpose.ConditionalConfirmation,
        string? targetFingerprint = null)
    {
        var request = Request(eventId, resultCode);
        var ackAddress = Address(queue, station.ConfirmationAckAddress);
        var requestAddress = Address(queue, station.ConfirmationRequestAddress);
        PlcWriteRequest? writeRequest = null;
        PlcWriteValidationResult? validation = null;
        ushort[]? ack = null;
        long? observed = null;
        var writeCompleted = false;
        var audited = false;

        void Audit(bool executed, bool succeeded, bool readBackOk, string? error, bool recordWritten)
        {
            if (audited || guard is null || writeRequest is null || validation is null)
            {
                return;
            }

            audited = true;
            guard.RecordOutcome(writeRequest, validation, executed, succeeded, readBackOk, error, recordWritten);
        }

        DeviceConfirmationResult Result(
            DeviceConfirmationOutcomeKind kind,
            string? error,
            long? observedIdentity = null,
            bool recordWritten = false)
        {
            var succeeded = kind is DeviceConfirmationOutcomeKind.Confirmed or DeviceConfirmationOutcomeKind.AlreadyAcknowledged;
            Audit(writeCompleted, succeeded, succeeded, error, recordWritten);
            return new DeviceConfirmationResult(kind, eventId, resultCode, request, ack, observedIdentity ?? observed, error, validation);
        }

        try
        {
            // 1. 先只读持久回执：PLC 已确认过原事件则直接收口，不再触碰请求块。
            ack = await queue.ReadWordsAsync(ackAddress, 5, priority, token).ConfigureAwait(false);
            if (ack.SequenceEqual(request))
            {
                return new DeviceConfirmationResult(
                    DeviceConfirmationOutcomeKind.AlreadyAcknowledged, eventId, resultCode, request, ack, eventId, null, validation);
            }

            // 2. 统一写入用途校验：只读连接、目标指纹/站点/地址/长度/允许值不合规时绝不写。
            if (guard is not null)
            {
                writeRequest = new PlcWriteRequest(
                    Actor: actor,
                    ConnectionName: station.Code,
                    Address: station.ConfirmationRequestAddress,
                    Words: request,
                    EventId: eventId,
                    Reason: "条件确认请求",
                    RecordKey: recordKey,
                    Purpose: purpose,
                    ConnectionFingerprint: connectionFingerprint,
                    StationId: stationId ?? station.Id,
                    StationCode: stationCode ?? station.Code,
                    Brand: brand,
                    TargetFingerprint: targetFingerprint);
                validation = guard.Validate(writeRequest);
                if (!validation.Allowed)
                {
                    var rejectedError = $"写入被拒绝（{PlcWritePurposeText.Describe(purpose)}）：{validation.FirstViolation}；原请求={DescribeWords(request)}";
                    return Result(DeviceConfirmationOutcomeKind.Rejected, rejectedError);
                }
            }

            // 3. 写入前核对当前事件号，并在真正写请求块前再核对一次，事件 A→B 时立即停止旧请求。
            observed = await ReadIdentityAsync(queue, station.EventIdAddress, token, priority).ConfigureAwait(false);
            if (observed != eventId)
            {
                return Result(
                    DeviceConfirmationOutcomeKind.EventChanged,
                    $"设备事件号已从 {eventId} 变为 {observed}，停止旧请求；原请求={DescribeWords(request)}；读回={DescribeWords(ack)}");
            }

            var recheck = await ReadIdentityAsync(queue, station.EventIdAddress, token, priority).ConfigureAwait(false);
            observed = recheck;
            if (recheck != eventId)
            {
                return Result(
                    DeviceConfirmationOutcomeKind.EventChanged,
                    $"设备事件号在写入前已从 {eventId} 变为 {recheck}，停止旧请求；原请求={DescribeWords(request)}；读回={DescribeWords(ack)}");
            }

            // 4. 只写独立 5 字请求块；PLC 仅接受匹配当前事件号的请求。
            await queue.WriteWordsAsync(requestAddress, request, priority, token).ConfigureAwait(false);
            writeCompleted = true;

            // PLC 一个扫描周期后才可能产出回执。没有回执则保留留证，下次先核对，不猜测成功。
            ack = await queue.ReadWordsAsync(ackAddress, 5, priority, token).ConfigureAwait(false);
            if (ack.SequenceEqual(request))
            {
                return Result(DeviceConfirmationOutcomeKind.Confirmed, null, eventId, recordWritten: true);
            }

            long? afterIdentity = null;
            try
            {
                afterIdentity = await ReadIdentityAsync(queue, station.EventIdAddress, token, priority).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 回执不一致时事件号读取失败不掩盖原始回执证据。
            }

            if (afterIdentity is { } changed && changed != eventId)
            {
                observed = changed;
                return Result(
                    DeviceConfirmationOutcomeKind.EventChanged,
                    $"设备事件号已从 {eventId} 变为 {changed}，停止旧请求；原请求={DescribeWords(request)}；读回={DescribeWords(ack)}",
                    changed,
                    recordWritten: true);
            }

            if (!ack.Any(word => word != 0))
            {
                var missing = $"PLC未返回对应原事件及结果的持久确认回执：请求事件号={eventId} 结果码={resultCode}，读回块=[{DescribeWords(ack)}]；保留原留证不重写";
                return Result(DeviceConfirmationOutcomeKind.AckMismatch, missing, recordWritten: true);
            }

            var ackEventText = TryDecodeIdentity(ack, out var ackEvent) ? ackEvent.ToString() : "未识别";
            var ackCode = ack.Length >= 5 ? unchecked((short)ack[4]) : (short?)null;
            var mismatch = $"回执码不一致：请求事件号={eventId} 结果码={resultCode}，读回事件号={ackEventText} 结果码={(ackCode is null ? "不足5字" : ackCode.Value.ToString())}，读回块=[{DescribeWords(ack)}]；保留原留证不重写";
            return Result(DeviceConfirmationOutcomeKind.AckMismatch, mismatch, recordWritten: true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            var stage = writeCompleted ? "写入后等待回执" : "条件确认";
            var error = $"设备结果未知：{stage}超时；原请求=[{DescribeWords(request)}]；读回=[{(ack is null ? "未取得" : DescribeWords(ack))}]";
            return Result(DeviceConfirmationOutcomeKind.ResultUnknown, error, recordWritten: writeCompleted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var timedOut = ex is PlcQueueTimeoutException;
            var kind = writeCompleted || timedOut
                ? DeviceConfirmationOutcomeKind.ResultUnknown
                : DeviceConfirmationOutcomeKind.DeviceWriteFailed;
            var readBackText = ack is null ? "未取得" : DescribeWords(ack);
            var error = kind == DeviceConfirmationOutcomeKind.ResultUnknown
                ? $"设备结果未知：{(writeCompleted ? "写入后读取回执" : "条件确认")}超时或响应丢失（{ex.Message}）；原请求=[{DescribeWords(request)}]；读回=[{readBackText}]"
                : $"条件确认写入失败：{ex.Message}；原请求=[{DescribeWords(request)}]";
            return Result(kind, error, recordWritten: writeCompleted);
        }
    }
}
