using System.Security.Cryptography;
using System.Text;

namespace DataTrace.Domain.Acquisition;

/// <summary>
/// 统一采集事件处理状态（五阶段）：接收 → 判定 → 落库 → 回写 → 确认。
/// </summary>
public enum CollectionEventProcessingStatus
{
    /// <summary>1. 接收：已识别触发并锁定设备事件身份，尚未完成判定。</summary>
    Received = 0,

    /// <summary>2. 判定：已完成数据读取、解码与质量判定，尚未落入运行库。</summary>
    Evaluated = 1,

    /// <summary>3. 落库：已提交到月库（或持久化缓存），已绑定唯一 CollectRecordId。</summary>
    Persisted = 2,

    /// <summary>4. 回写：已发起/正在执行 PLC 响应码回写与读回确认。</summary>
    WriteBack = 3,

    /// <summary>5. 确认：PLC 响应码已确认（或已人工核对完结），事件生命周期闭环。</summary>
    Confirmed = 4
}

/// <summary>
/// 设备确认状态，独立于处理状态以区分待确认、已确认、失败待重试、人工核对与阻止回写。
/// </summary>
public enum CollectionEventConfirmationStatus
{
    Pending = 0,
    Confirmed = 1,
    Failed = 2,
    ManualReviewRequired = 3,
    Suppressed = 4
}

/// <summary>
/// 统一采集事件身份构造器：禁止仅通过流水号或月份库内自增 ID 判定事件身份，
/// 必须结合站点、设备/PLC 地址、设备批次、设备事件号、工站、托盘码、UTC 触发时刻与协议版本生成稳定键。
/// </summary>
public static class CollectionEventIdentityKey
{
    public const string DefaultProtocolVersion = "trigger-v1";
    public const string DeviceEventProtocolVersion = "device-event-v1";

    public static string Build(
        string? siteId,
        int? plcConnectionId,
        string? plcAddress,
        string? deviceTargetFingerprint,
        string? deviceBatch,
        long? deviceEventId,
        int stationId,
        string? palletCode,
        DateTime triggerTimeUtc,
        string? protocolVersion = null)
    {
        var normalizedSite = (siteId ?? string.Empty).Trim();
        var normalizedAddress = (plcAddress ?? string.Empty).Trim();
        var normalizedFingerprint = (deviceTargetFingerprint ?? string.Empty).Trim();
        var normalizedBatch = (deviceBatch ?? string.Empty).Trim();
        var normalizedPallet = (palletCode ?? string.Empty).Trim();
        var normalizedProtocol = string.IsNullOrWhiteSpace(protocolVersion)
            ? (deviceEventId.HasValue ? DeviceEventProtocolVersion : DefaultProtocolVersion)
            : protocolVersion.Trim();
        var utcTicks = triggerTimeUtc.Kind == DateTimeKind.Utc
            ? triggerTimeUtc.Ticks
            : triggerTimeUtc.ToUniversalTime().Ticks;

        var canonical = deviceEventId.HasValue
            ? $"ev|{normalizedProtocol}|site={normalizedSite}|conn={plcConnectionId?.ToString() ?? ""}|addr={normalizedAddress}|fp={normalizedFingerprint}|batch={normalizedBatch}|st={stationId}|eid={deviceEventId.Value}"
            : $"tr|{normalizedProtocol}|site={normalizedSite}|conn={plcConnectionId?.ToString() ?? ""}|addr={normalizedAddress}|fp={normalizedFingerprint}|st={stationId}|pallet={normalizedPallet}|utc={utcTicks}";

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
