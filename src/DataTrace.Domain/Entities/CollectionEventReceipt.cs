using DataTrace.Domain.Acquisition;

namespace DataTrace.Domain.Entities;

/// <summary>
/// 持久化事件接收记录（月库表 CollectionEventReceipts）。
/// 记录每一次设备事件的统一身份、来源、版本与五阶段处理/确认状态，
/// 保证同一 PLC 事件重复到达只生成一条采集记录，且任意阶段崩溃重启后可恢复重试。
/// </summary>
public sealed class CollectionEventReceipt
{
    public long Id { get; set; }

    /// <summary>确定性统一事件身份键（全局唯一索引，不依赖流水号或月库自增 ID）。</summary>
    public string EventIdentity { get; set; } = "";

    /// <summary>设备事件号（启用条件确认协议时由 PLC 提供；未启用时为 null）。</summary>
    public long? DeviceEventId { get; set; }

    public string SiteId { get; set; } = "";

    public int? DeviceId { get; set; }

    /// <summary>设备重启/事件号归零换批次后的可追溯批次号。</summary>
    public string? DeviceBatch { get; set; }

    public int? PlcConnectionId { get; set; }

    /// <summary>PLC 地址（连接端点与触发/事件地址摘要）。</summary>
    public string PlcAddress { get; set; } = "";

    public string? DeviceTargetFingerprint { get; set; }

    /// <summary>工站编号。</summary>
    public int StationId { get; set; }

    public string StationCode { get; set; } = "";

    /// <summary>托盘号。</summary>
    public string PalletCode { get; set; } = "";

    /// <summary>流水号（落库或首站生成后回填，不可单独作为事件身份）。</summary>
    public string SerialNo { get; set; } = "";

    /// <summary>所属月库键（yyyyMM），跨月操作必须携带。</summary>
    public string MonthKey { get; set; } = "";

    /// <summary>触发时间（业务时间）。</summary>
    public DateTime TriggerTime { get; set; }

    /// <summary>触发时间（UTC）。</summary>
    public DateTime TriggerTimeUtc { get; set; }

    /// <summary>协议版本（如 device-event-v1 / trigger-v1）。</summary>
    public string ProtocolVersion { get; set; } = CollectionEventIdentityKey.DefaultProtocolVersion;

    /// <summary>配置版本号。</summary>
    public int ConfigurationVersion { get; set; }

    public long? ConfigurationRevisionId { get; set; }

    /// <summary>处理状态：接收、判定、落库、回写、确认。</summary>
    public CollectionEventProcessingStatus ProcessingStatus { get; set; } = CollectionEventProcessingStatus.Received;

    /// <summary>确认状态：待确认、已确认、失败、需人工核对、已阻止。</summary>
    public CollectionEventConfirmationStatus ConfirmationStatus { get; set; } = CollectionEventConfirmationStatus.Pending;

    public long? CollectRecordId { get; set; }

    public long? PalletSessionId { get; set; }

    public short? ResultCode { get; set; }

    public int Attempts { get; set; } = 1;

    public string? LastError { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }

    public DateTime? ConfirmedAtUtc { get; set; }
}
