using System.ComponentModel.DataAnnotations.Schema;
using DataTrace.Domain.Enums;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.Time;

namespace DataTrace.Domain.Entities;

public class CollectRecord
{
    public long Id { get; set; }
    public long PalletSessionId { get; set; }
    public PalletSession? PalletSession { get; set; }

    public string SerialNo { get; set; } = "";
    public string PalletCode { get; set; } = "";
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public DateTime TriggerTime { get; set; }
    public DateTime CompleteTime { get; set; }
    public int DurationMs { get; set; }
    public short ResultCode { get; set; }
    public Judgement Judgement { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// 本次判定所用的产品型号编码；空串表示按点位默认限值判定。
    /// 限值会随型号切换而变，不记下来事后就无法解释"当时为什么判废"。
    /// </summary>
    public string RecipeCode { get; set; } = "";

    /// <summary>Immutable configuration revision captured by the pallet session for this record.</summary>
    public long? ConfigurationRevisionId { get; set; }

    /// <summary>会话首站锁定的工单稳定标识；未绑定时为空。</summary>
    public int? WorkOrderId { get; set; }

    /// <summary>会话首站锁定的工单号快照，后续工站、补传、质量单、导出和 MES 沿用。</summary>
    public string? WorkOrderCodeSnapshot { get; set; }

    /// <summary>会话首站锁定的工单型号快照。</summary>
    public string? WorkOrderModelSnapshot { get; set; }

    /// <summary>会话首站锁定的工单型号编码快照。</summary>
    public string? WorkOrderRecipeCodeSnapshot { get; set; }

    /// <summary>会话首站锁定工单的时刻。</summary>
    public DateTime? WorkOrderBoundAt { get; set; }

    /// <summary>是否已精确绑定工单（不落库，供查询展示）。</summary>
    [NotMapped]
    public bool HasWorkOrderBinding
        => WorkOrderId is not null || !string.IsNullOrWhiteSpace(WorkOrderCodeSnapshot);

    /// <summary>本次采集的稳定事件身份（站点 + 设备 + 事件号 + 采集批次），用于重放/补传去重。</summary>
    public string? EventIdentity { get; set; }

    /// <summary>站点标识；与 StationId / PalletCode / DeviceEventId 共同构成统一事件唯一性模型。</summary>
    public string SiteId { get; set; } = "";

    /// <summary>设备侧持久事件号（条件确认协议启用时有值），用于 StationId + DeviceEventId 唯一约束。</summary>
    public long? DeviceEventId { get; set; }

    /// <summary>采集尝试标识：同一次事件的 spool 重试/补传保持同一值，便于追查幂等来源。</summary>
    public string? CollectionAttemptId { get; set; }

    /// <summary>触发时刻对应的 UTC 时间；统一时间模型要求数据库保存 UTC，页面展示再换算现场时区。</summary>
    public DateTime? TriggerTimeUtc { get; set; }

    /// <summary>采集完成时刻对应的 UTC 时间。</summary>
    public DateTime? CompleteTimeUtc { get; set; }

    /// <summary>触发时间来源标识（ServerUtc 或 PlcClock）。</summary>
    public TimeSource TriggerTimeSource { get; set; } = TimeSource.ServerUtc;

    /// <summary>PLC 设备时钟换算后的 UTC 时间（仅当设备提供时钟时记录）。</summary>
    public DateTime? PlcClockTimeUtc { get; set; }

    /// <summary>服务器 UTC 时钟记录的接收/触发时刻。</summary>
    public DateTime? ServerTimeUtc { get; set; }

    /// <summary>业务时区标识（例如 Asia/Shanghai 或 Windows 时区 ID）。</summary>
    public string BusinessTimeZoneId { get; set; } = "";

    /// <summary>班次编号（按业务时区班次起点生成，跨年/跨月唯一）。</summary>
    public string ShiftCode { get; set; } = "";

    /// <summary>触发时刻业务时区相对 UTC 的偏移分钟数。</summary>
    public int? UtcOffsetMinutes { get; set; }

    /// <summary>夏令时调整信息：相对标准时长的分钟偏移（非夏令时为 0）。</summary>
    public int? DstAdjustmentMinutes { get; set; }

    /// <summary>规则判定解释 JSON（质量限值与曲线判据的 Rule/Actual/Limits/Result/RuleVersion）。</summary>
    public string? ExplanationJson { get; set; }

    /// <summary>
    /// 本次采集读到的原始 JSON 文件的归档相对路径。空串表示该工站点位不来自文件。
    /// 设备每件覆写同一个文件，归档是唯一能事后回看"设备当时到底写了什么"的东西。
    /// </summary>
    public string ArchivePath { get; set; } = "";

    public long ArchiveFileSize { get; set; }

    /// <summary>归档文件原始字节的 CRC32，读取时校验损坏（与曲线文件同一套做法）。</summary>
    public uint ArchiveCrc32 { get; set; }

    /// <summary>设备侧身份（PLC 连接 ID）；与站点、设备批次、设备事件号共同定位重复事件。</summary>
    public int? DeviceId { get; set; }

    /// <summary>
    /// 可追溯的设备批次：由设备目标指纹 + 事件号归零/设备更换后的序号组成。
    /// 设备更换或事件号重新计数时换新批次，避免把旧设备/旧批次的事件号误判成重复。
    /// </summary>
    public string? DeviceBatch { get; set; }

    /// <summary>由结果码与判定推导的领域状态（不落库；状态流转规则见 CollectRecordTransitions）。</summary>
    [NotMapped]
    public CollectRecordState State => CollectRecordTransitions.Resolve(ResultCode, Judgement);

    public ICollection<ProductRecord> Products { get; set; } = new List<ProductRecord>();
    public ICollection<TagValue> TagValues { get; set; } = new List<TagValue>();
    public ICollection<CurveRecord> Curves { get; set; } = new List<CurveRecord>();
}
