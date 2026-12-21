using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Domain.Entities;

namespace DataTrace.Domain.Runtime;

/// <summary>站点身份：优先读取部署配置/环境变量中的站点标识，未设置时为空串（单站点安装）。</summary>
public static class SiteIdentity
{
    public const string EnvironmentVariable = "DATATRACE_SITE_ID";

    public static string Current
        => CollectEventIdentity.NormalizeSite(Environment.GetEnvironmentVariable(EnvironmentVariable));
}

/// <summary>
/// 稳定事件身份：站点 + 设备 + 事件号 + 采集批次 + 托盘身份 + 触发时间 + 配置修订 + 采集尝试。
/// 不单独依赖时间、序号或托盘号：托盘可复用、序号可重排、时间可撞秒。
/// 设备支持条件确认协议时优先使用设备侧持久事件号；否则退化为本地批次号（触发时刻 Tick，
/// 与采集批次共同保证同一事件在重试/补传中保持稳定）。
/// 统一身份是数据库唯一约束（StationId+DeviceEventId、StationId+PalletCode+TriggerTime、
/// PalletCode+StationId+SerialNo）和 MES Outbox 幂等键的来源。
/// </summary>
public sealed record CollectEventIdentity(
    string PalletIdentity,
    int StationId,
    int DeviceId,
    long EventNumber,
    string Batch,
    bool FromDeviceEvent,
    string SiteId = "",
    long? DeviceEventIdValue = null,
    DateTimeOffset? TriggerTimeUtc = null,
    long? ConfigurationRevisionId = null,
    string? CollectionAttemptId = null,
    string? DeviceBatch = null)
{
    public const string DeviceEventSource = "device";
    public const string LocalBatchSource = "local";

    /// <summary>统一事件唯一性模型中的设备事件号（仅设备事件来源时有值）。</summary>
    public long? DeviceEventId => DeviceEventIdValue ?? (FromDeviceEvent ? EventNumber : null);

    /// <summary>触发时刻（与 <see cref="TriggerTimeUtc"/> 同义，统一 UTC）。</summary>
    public DateTimeOffset? TriggerTime => TriggerTimeUtc;

    /// <summary>去掉命名空间前缀后的托盘码，用于唯一索引（PalletCode 列）。</summary>
    public string PalletCode
        => PalletIdentity.StartsWith("pallet:", StringComparison.Ordinal)
            ? PalletIdentity["pallet:".Length..]
            : PalletIdentity;

    public string Format()
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"pallet={PalletIdentity};station={StationId};device={DeviceId};event={EventNumber};batch={Batch};source={(FromDeviceEvent ? DeviceEventSource : LocalBatchSource)}");
        if (!string.IsNullOrWhiteSpace(SiteId))
        {
            text += $";site={SiteId}";
        }

        if (TriggerTimeUtc is { } trigger)
        {
            text += $";triggerUtc={trigger.UtcDateTime.Ticks}";
        }

        if (ConfigurationRevisionId is { } revision)
        {
            text += string.Create(CultureInfo.InvariantCulture, $";configRevision={revision}");
        }

        if (!string.IsNullOrWhiteSpace(DeviceBatch))
        {
            text += $";deviceBatch={DeviceBatch.Trim()}";
        }

        if (!string.IsNullOrWhiteSpace(CollectionAttemptId))
        {
            text += $";attempt={CollectionAttemptId.Trim()}";
        }

        return text;
    }

    /// <summary>托盘标准身份：去掉首尾空白并加命名空间前缀，保留原始大小写（设备侧区分大小写）。</summary>
    public static string NormalizePallet(string? palletCode)
        => $"pallet:{(palletCode ?? "").Trim()}";

    public static CollectEventIdentity ForDeviceEvent(
        string palletCode,
        int stationId,
        int deviceId,
        long deviceEventId,
        string batch,
        string? siteId = null,
        DateTimeOffset? triggerTimeUtc = null,
        long? configurationRevisionId = null,
        string? collectionAttemptId = null,
        string? deviceBatch = null)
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
            FromDeviceEvent: true,
            SiteId: NormalizeSite(siteId),
            DeviceEventIdValue: deviceEventId,
            TriggerTimeUtc: triggerTimeUtc?.ToUniversalTime(),
            ConfigurationRevisionId: configurationRevisionId,
            CollectionAttemptId: NormalizeAttempt(collectionAttemptId),
            DeviceBatch: string.IsNullOrWhiteSpace(deviceBatch) ? null : deviceBatch.Trim());
    }

    public static CollectEventIdentity ForLocalBatch(
        string palletCode,
        int stationId,
        int deviceId,
        DateTime triggerTime,
        string batch,
        string? siteId = null,
        long? configurationRevisionId = null,
        string? collectionAttemptId = null)
    {
        var utc = triggerTime.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(triggerTime),
            DateTimeKind.Local => new DateTimeOffset(triggerTime).ToUniversalTime(),
            _ => new DateTimeOffset(DateTime.SpecifyKind(triggerTime, DateTimeKind.Local)).ToUniversalTime()
        };
        return new CollectEventIdentity(
            NormalizePallet(palletCode),
            stationId,
            deviceId,
            triggerTime.Ticks,
            NormalizeBatch(batch),
            FromDeviceEvent: false,
            SiteId: NormalizeSite(siteId),
            DeviceEventIdValue: null,
            TriggerTimeUtc: utc,
            ConfigurationRevisionId: configurationRevisionId,
            CollectionAttemptId: NormalizeAttempt(collectionAttemptId));
    }

    public static string NormalizeBatch(string? batch)
        => string.IsNullOrWhiteSpace(batch) ? "unbatched" : batch.Trim();

    public static string NormalizeSite(string? siteId)
        => string.IsNullOrWhiteSpace(siteId) ? "" : siteId.Trim();

    public static string? NormalizeAttempt(string? attemptId)
        => string.IsNullOrWhiteSpace(attemptId) ? null : attemptId.Trim();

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
        parts.TryGetValue("site", out var siteId);
        DateTimeOffset? triggerUtc = null;
        if (parts.TryGetValue("triggerUtc", out var triggerText)
            && long.TryParse(triggerText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var triggerTicks))
        {
            triggerUtc = new DateTimeOffset(new DateTime(triggerTicks, DateTimeKind.Utc));
        }

        long? revisionId = null;
        if (parts.TryGetValue("configRevision", out var revisionText)
            && long.TryParse(revisionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRevision))
        {
            revisionId = parsedRevision;
        }

        var attempt = parts.TryGetValue("attempt", out var attemptText) ? NormalizeAttempt(attemptText) : null;
        var deviceBatch = parts.TryGetValue("deviceBatch", out var deviceBatchText)
            ? (string.IsNullOrWhiteSpace(deviceBatchText) ? null : deviceBatchText.Trim())
            : null;
        identity = new CollectEventIdentity(
            pallet,
            stationId,
            deviceId,
            eventNumber,
            batch,
            fromDevice,
            NormalizeSite(siteId),
            fromDevice ? eventNumber : null,
            triggerUtc,
            revisionId,
            string.IsNullOrWhiteSpace(attempt) ? null : attempt,
            deviceBatch);
        return true;
    }
}

/// <summary>
/// 统一事件唯一性模型：三类数据库唯一索引的键与生成规则。
/// 任何采集入口（实时采集、进程重启恢复、spool 补传、并发线程）都必须先按这些键判重。
/// </summary>
public sealed record CollectionEventUniqueKeys(
    string SiteId,
    int StationId,
    string PalletCode,
    long? DeviceEventId,
    DateTime? TriggerTime,
    string SerialNo)
{
    public static CollectionEventUniqueKeys FromRecord(CollectRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return new CollectionEventUniqueKeys(
            CollectEventIdentity.NormalizeSite(record.SiteId),
            record.StationId,
            record.PalletCode?.Trim() ?? "",
            record.DeviceEventId,
            record.TriggerTime,
            record.SerialNo?.Trim() ?? "");
    }

    public static CollectionEventUniqueKeys FromIdentity(
        CollectEventIdentity identity,
        string serialNo,
        DateTime localTriggerTime)
        => new(
            identity.SiteId,
            identity.StationId,
            identity.PalletCode,
            identity.DeviceEventId,
            localTriggerTime,
            (serialNo ?? "").Trim());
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
