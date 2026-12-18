using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Domain.Entities;

namespace DataTrace.Domain.Runtime;

/// <summary>
/// 稳定事件身份：站点编号 + 设备编号 + 事件号 + 采集批次，托盘身份作为附加维度。
/// 不单独依赖时间、序号或托盘号：托盘可复用、序号可重排、时间可撞秒。
/// 设备支持条件确认协议时优先使用设备侧持久事件号；否则退化为本地批次号（触发时刻 Tick，
/// 与采集批次共同保证同一事件在重试/补传中保持稳定）。
/// </summary>
public sealed record CollectEventIdentity(
    string PalletIdentity,
    int StationId,
    int DeviceId,
    long EventNumber,
    string Batch,
    bool FromDeviceEvent)
{
    public const string DeviceEventSource = "device";
    public const string LocalBatchSource = "local";

    public string Format()
        => string.Create(CultureInfo.InvariantCulture,
            $"pallet={PalletIdentity};station={StationId};device={DeviceId};event={EventNumber};batch={Batch};source={(FromDeviceEvent ? DeviceEventSource : LocalBatchSource)}");

    /// <summary>托盘标准身份：去掉首尾空白并加命名空间前缀，保留原始大小写（设备侧区分大小写）。</summary>
    public static string NormalizePallet(string? palletCode)
        => $"pallet:{(palletCode ?? "").Trim()}";

    public static CollectEventIdentity ForDeviceEvent(
        string palletCode,
        int stationId,
        int deviceId,
        long deviceEventId,
        string batch)
    {
        if (deviceEventId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(deviceEventId), "设备事件号必须为正整数");
        }

        return new CollectEventIdentity(
            NormalizePallet(palletCode),
            stationId,
            deviceId,
            deviceEventId,
            NormalizeBatch(batch),
            FromDeviceEvent: true);
    }

    public static CollectEventIdentity ForLocalBatch(
        string palletCode,
        int stationId,
        int deviceId,
        DateTime triggerTime,
        string batch)
        => new(
            NormalizePallet(palletCode),
            stationId,
            deviceId,
            triggerTime.Ticks,
            NormalizeBatch(batch),
            FromDeviceEvent: false);

    public static string NormalizeBatch(string? batch)
        => string.IsNullOrWhiteSpace(batch) ? "unbatched" : batch.Trim();

    public static bool TryParse(string? text, out CollectEventIdentity? identity)
    {
        identity = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = segment.IndexOf('=');
            if (separator <= 0)
            {
                return false;
            }

            parts[segment[..separator].Trim()] = segment[(separator + 1)..].Trim();
        }

        if (!parts.TryGetValue("pallet", out var pallet)
            || !parts.TryGetValue("station", out var stationText)
            || !parts.TryGetValue("device", out var deviceText)
            || !parts.TryGetValue("event", out var eventText)
            || !parts.TryGetValue("batch", out var batch)
            || !int.TryParse(stationText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stationId)
            || !int.TryParse(deviceText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var deviceId)
            || !long.TryParse(eventText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventNumber))
        {
            return false;
        }

        var fromDevice = !parts.TryGetValue("source", out var source)
                         || string.Equals(source, DeviceEventSource, StringComparison.OrdinalIgnoreCase);
        identity = new CollectEventIdentity(pallet, stationId, deviceId, eventNumber, batch, fromDevice);
        return true;
    }
}

/// <summary>
/// 设备目标指纹：设备连接参数 + 工站触发/事件/确认地址与触发值。设备更换（即使地址端口不变，
/// 只要配置身份变化）或触发目标变更都会产生不同指纹，用于阻止把旧结果确认到新设备/新托盘。
/// </summary>
public static class DeviceTargetFingerprint
{
    public static string Of(PlcConnection? connection, Station station)
    {
        ArgumentNullException.ThrowIfNull(station);
        var canonical = new
        {
            Device = connection is null
                ? null
                : new
                {
                    connection.Id,
                    connection.Name,
                    Brand = connection.Brand.ToString(),
                    connection.Host,
                    connection.Port,
                    connection.TimeoutMs,
                    FloatWordOrder = connection.FloatWordOrder.ToString(),
                    connection.StringHighByteFirst,
                    connection.MergeGapWords,
                    connection.Enabled,
                    connection.Extra
                },
            Station = new
            {
                station.Id,
                station.Code,
                station.PlcConnectionId,
                station.TriggerAddress,
                station.TriggerValue,
                station.EventIdAddress,
                station.ConfirmationRequestAddress,
                station.ConfirmationAckAddress
            }
        };
        var json = JsonSerializer.Serialize(canonical);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }
}
