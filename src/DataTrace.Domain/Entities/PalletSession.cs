using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;

namespace DataTrace.Domain.Entities;

public class PalletSession
{
    public long Id { get; set; }
    public string SerialNo { get; set; } = "";
    public string PalletCode { get; set; } = "";
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }

    /// <summary>会话开始时刻 UTC。</summary>
    public DateTime? StartTimeUtc { get; set; }

    /// <summary>会话结束时刻 UTC。</summary>
    public DateTime? EndTimeUtc { get; set; }

    /// <summary>会话开始时间来源标识（ServerUtc 或 PlcClock）。</summary>
    public TimeSource StartTimeSource { get; set; } = TimeSource.ServerUtc;

    /// <summary>会话所属业务时区标识。</summary>
    public string BusinessTimeZoneId { get; set; } = "";

    /// <summary>会话开始班次编号。</summary>
    public string ShiftCode { get; set; } = "";

    /// <summary>开始时刻 UTC 偏移分钟数。</summary>
    public int? UtcOffsetMinutes { get; set; }

    /// <summary>开始时刻夏令时调整分钟数。</summary>
    public int? DstAdjustmentMinutes { get; set; }

    public SessionStatus Status { get; set; } = SessionStatus.Open;
    public Judgement Judgement { get; set; } = Judgement.None;

    /// <summary>Immutable rule snapshot created at the first station; retained after active index removal.</summary>
    public string? RecipeSnapshot { get; set; }

    /// <summary>
    /// 会话开始时固化的工艺路线快照（工站 Id/编码/名称/顺序的精简 JSON）。
    /// </summary>
    /// <remarks>
    /// 事后查询历史产品时，用的是<b>当前</b>启用工站列表去比对 —— 12 月 20 日新增了 ST025，
    /// 回头查 12 月 1 日的产品就会凭空多出一个"漏站"。这份快照是当时那条产线的真实路线，
    /// 与配方快照分开存：配方快照的格式会随版本演进（v1 只有限值覆盖行），
    /// 而"这条产线当时是哪几个站、按什么顺序"必须一直读得出来。
    /// </remarks>
    public string? RouteSnapshot { get; set; }

    /// <summary>首站精确绑定的工单稳定标识；台账模式下为空。</summary>
    public int? WorkOrderId { get; set; }

    /// <summary>首站锁定的工单号快照；工单改名或删除后仍按此追溯。</summary>
    public string? WorkOrderCodeSnapshot { get; set; }

    /// <summary>首站锁定的工单型号快照。</summary>
    public string? WorkOrderModelSnapshot { get; set; }

    /// <summary>首站锁定的工单型号编码快照。</summary>
    public string? WorkOrderRecipeCodeSnapshot { get; set; }

    /// <summary>首站锁定工单的时刻。</summary>
    public DateTime? WorkOrderBoundAt { get; set; }

    /// <summary>
    /// 会话判定为 NG 时，第一条触发 NG 的工站编码（按触发时刻，同一时刻再按记录 Id）。
    /// 判定本身只说"任一站 NG 即 NG"，事后区分不了"首站就废"和"末站才废" ——
    /// 首因就是回答"从哪一站、哪一刻开始出问题"。判定不为 NG 时为 null。
    /// </summary>
    public string? FirstNgStationCode { get; set; }

    /// <summary>首条 NG 记录的触发时刻，与 <see cref="FirstNgStationCode"/> 一起定位那一条。</summary>
    public DateTime? FirstNgAt { get; set; }

    /// <summary>首条 NG 记录的结果码：区分质量判废、数据校验失败与流程异常（跳站）。</summary>
    public short? FirstNgResultCode { get; set; }

    /// <summary>首因说明：首条 NG 记录的采集错误与各不良品位的判定原因去重拼成的一句。</summary>
    public string? FirstNgReason { get; set; }

    /// <summary>托盘稳定身份（去空白并带命名空间）；托盘码可复用，身份与采集批次共同定位一件。</summary>
    public string? PalletIdentity { get; set; }

    /// <summary>
    /// 稳定事件身份：站点编号 + 设备编号 + 事件号 + 采集批次（设备支持条件确认时取设备侧事件号）。
    /// 不单独依赖时间、序号或托盘号。
    /// </summary>
    public string? EventIdentity { get; set; }

    /// <summary>该会话最近一次采集命中时 PLC 的触发值。</summary>
    public short? TriggerValue { get; set; }

    /// <summary>该会话最近一次写入/确认到 PLC 的确认值（响应码）。</summary>
    public short? AckValue { get; set; }

    /// <summary>设备目标指纹：连接参数 + 工站触发/事件/确认地址与触发值；设备更换后指纹变化。</summary>
    public string? DeviceTargetFingerprint { get; set; }

    /// <summary>关闭原因：last_station_completed / superseded_by_next_pallet / process_abnormal / recovery_last_station_completed。</summary>
    public string? CloseReason { get; set; }

    /// <summary>最后一次 PLC 确认成功的时间；断电恢复后仍可据此区分已确认与待确认事件。</summary>
    public DateTime? LastConfirmedAt { get; set; }

    public ICollection<CollectRecord> Records { get; set; } = new List<CollectRecord>();
}
