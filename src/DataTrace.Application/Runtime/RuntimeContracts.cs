using System.Linq;
using DataTrace.Application.Alarms;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Reporting;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;

namespace DataTrace.Application.Runtime;

/// <summary>固定业务时区来源：查询边界按同一时区换算，宿主时区改变不影响结果。</summary>
public interface IBusinessTimeZoneProvider
{
    BusinessTimeZone Current { get; }

    /// <summary>配置变更后使缓存失效，下次读取重新解析业务时区。</summary>
    void Invalidate() { }
}

public sealed class CollectSaveRequest
{
    public required string MonthKey { get; init; }
    public PalletSession? UpsertSession { get; init; }
    public bool CloseSession { get; init; }
    public required CollectRecord Record { get; init; }
    public IReadOnlyList<CurvePayloadWrite> Curves { get; init; } = [];
    public MesOutboxIntent? MesOutbox { get; init; }
    public ActiveSessionIndex? ActiveSession { get; init; }
    public bool RemoveActiveSession { get; init; }
    public long? ConfigurationRevisionId { get; init; }

    /// <summary>
    /// 这件是否需要登记 PLC 响应码确认留证。实时采集为 true：提交时就在月库事务里登记，
    /// 避免提交后、留证前硬退出造成重复采集。历史导入等不需要确认的请求才设为 false；
    /// spool 重放保留原值，以便未确认事件在补传后继续受保护。
    /// </summary>
    public bool RequiresWriteBack { get; set; } = true;

    /// <summary>
    /// In-memory dual-storage recovery only: when this exact request is eventually persisted,
    /// its confirmation row must remain blocked for an operator because device event identity
    /// was not established while storage was unavailable. Older spool files default to false.
    /// </summary>
    public bool RequiresManualReviewOnPersistence { get; set; }

    /// <summary>
    /// 月库已提交，仅提交后在制索引/状态修复未完成：补传时先按原记录修复并核对索引、MES 意图与待确认，
    /// 再删除缓存。诊断按“已入库待修复”单独展示。
    /// </summary>
    public bool PostCommitRepairPending { get; set; }

    public int? ConfirmationPlcConnectionId { get; set; }
    public string? ConfirmationTriggerAddress { get; set; }
    public short? ConfirmationTriggerValue { get; set; }
    public string? ConfirmationConnectionFingerprint { get; set; }
    /// <summary>Optional device event identity stored as its exact signed 64-bit bit pattern.</summary>
    public long? ConfirmationDeviceEventId { get; set; }
    public string? ConfirmationEventIdAddress { get; set; }
    public string? ConfirmationRequestAddress { get; set; }
    public string? ConfirmationAckAddress { get; set; }

    /// <summary>会话级事件身份/触发值/确认值/设备目标指纹更新（随记录同事务落库）。</summary>
    public SessionEventTrace? SessionTrace { get; init; }

    /// <summary>
    /// 首站新事件替换旧在制会话的可恢复意图：旧会话在新记录提交前保持原状，
    /// 提交后由索引阶段/对账器按旧月库键标异常并切换索引。
    /// </summary>
    public SessionReplacement? SessionReplacement { get; init; }
}

/// <summary>首站替换旧会话的持久化载荷：旧会话所在月库、会话 ID、流水号，供跨月恢复定位。</summary>
public sealed record SessionReplacement(
    string OldMonthKey,
    long OldSessionId,
    string OldSerialNo,
    string PalletCode);

/// <summary>会话索引替换意图载荷：对账器据此把旧月库旧会话标异常，再把新会话写入在制索引。</summary>
public sealed record SessionIndexReplacementPayload(
    string OldMonthKey,
    long OldSessionId,
    string OldSerialNo,
    ActiveSessionIndex ActiveSession);

/// <summary>跨月查找到的已提交记录及其所在月库键。</summary>
public sealed record LocatedCollectRecord(string MonthKey, CollectRecord Record);

/// <summary>设备最近一次已提交事件的游标，用于判断事件号归零/设备更换并生成可追溯设备批次。</summary>
public sealed record DeviceEventCursor(
    string MonthKey,
    long RecordId,
    int? DeviceId,
    string? DeviceBatch,
    long? DeviceEventId,
    DateTime TriggerTime,
    string? SerialNo);

/// <summary>
/// 会话状态推进的持久化载荷：事件身份、托盘身份、PLC 触发值/确认值、设备目标指纹与观测时刻。
/// 与采集记录同事务写入月库，避免断电后会话身份字段丢失。
/// </summary>
public sealed record SessionEventTrace(
    long SessionId,
    string PalletIdentity,
    string EventIdentity,
    short? TriggerValue,
    short? AckValue,
    string? DeviceTargetFingerprint,
    DateTime StartedAt);

public sealed class CurvePayloadWrite
{
    public required CurveRecord Record { get; init; }
    public required CurvePayload Payload { get; init; }

    /// <summary>采集时就地算好的波形特征，随曲线记录一起落库。</summary>
    public IReadOnlyList<CurveFeature> Features { get; init; } = [];

    /// <summary>
    /// 这条曲线自己的判定（实时看板按曲线着色用，不落库）：
    /// 配置了波形判据且全部通过 = OK；任一判据违例 = NG；
    /// 未配置判据或无法判定 = null（界面上显示「未判定」，绝不继承整站 NG）。
    /// </summary>
    public Judgement? Judgement { get; init; }

    /// <summary>NG 时的首条违例原因；OK/未判定为 null。</summary>
    public string? JudgementReason { get; init; }

    /// <summary>曲线类型：时间序列或 XY 工艺曲线。</summary>
    public DataTrace.Application.Evaluation.CurveKind Kind { get; init; }

    /// <summary>完整采样数据质量报告；判定始终使用完整采样，不用抽稀结果。</summary>
    public DataTrace.Application.Evaluation.CurveDataQualityReport? DataQuality { get; init; }

    /// <summary>数据无效时被跳过的判据名称列表，保留原始波形同时说明跳过范围。</summary>
    public IReadOnlyList<string> SkippedCriteria { get; init; } = [];

    /// <summary>XY 工艺曲线的加载/保压/卸载分段（按原始采样索引）。</summary>
    public IReadOnlyList<DataTrace.Application.Evaluation.CurveSegment> Segments { get; init; } = [];
}

public sealed class CurvePayload
{
    public required int PointCount { get; init; }
    public required IReadOnlyList<CurveSeriesPayload> Series { get; init; }
}

public sealed class CurveSeriesPayload
{
    public required string Name { get; init; }
    public required SeriesRole Role { get; init; }
    public required float[] Values { get; init; }
    /// <summary>仅来源数据类型能明确说明离散语义时置位；旧曲线文件默认按连续/未知处理。</summary>
    public bool IsDiscrete { get; init; }
}

public sealed class CollectQueryRequest
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string? PalletCode { get; init; }
    public string? SerialNo { get; init; }
    public int? StationId { get; init; }

    /// <summary>工站多选；非空时覆盖 <see cref="StationId"/>。</summary>
    public IReadOnlyList<int>? StationIds { get; init; }

    public Judgement? Judgement { get; init; }

    /// <summary>耗时下限（毫秒，含）；null = 不限。</summary>
    public int? DurationMinMs { get; init; }

    /// <summary>耗时上限（毫秒，含）；null = 不限。</summary>
    public int? DurationMaxMs { get; init; }

    /// <summary>仅含超限点位的记录：至少有一个 TagValue.IsOutOfLimit。</summary>
    public bool OnlyOutOfLimit { get; init; }

    /// <summary>按超限点位名称精确匹配；非空时隐含 OnlyOutOfLimit。</summary>
    public string? OutOfLimitTagName { get; init; }

    /// <summary>仅含预警点位的记录：至少有一个 TagValue.IsWarning。</summary>
    public bool OnlyWarning { get; init; }

    /// <summary>按预警点位名称精确匹配；非空时隐含 OnlyWarning。</summary>
    public string? WarningTagName { get; init; }

    /// <summary>导出宽表时带上 TagValues；列表翻页默认 false，避免拖慢分页。</summary>
    public bool IncludeTagValues { get; init; }

    /// <summary>
    /// 结果码过滤，与「判定」是两件事：判定说的是超没超限，结果码说的是这次采集成没成。
    /// 排查「PLC 读取失败」这类问题时只有它能筛出来。
    /// </summary>
    public short? ResultCode { get; init; }

    /// <summary>
    /// 型号过滤：null = 全部；"" = 仅「未选型号」；其它 = 精确匹配 RecipeCode。
    /// </summary>
    public string? RecipeCode { get; init; }

    /// <summary>跨改码追溯同一型号时使用；非空时按列表精确匹配并覆盖 <see cref="RecipeCode"/>。</summary>
    public IReadOnlyList<string>? RecipeCodes { get; init; }

    /// <summary>工单精确绑定过滤：稳定标识；仅匹配首站锁定了该工单的会话记录。</summary>
    public int? WorkOrderId { get; init; }

    /// <summary>工单快照号过滤；工单改名/删除后仍可按历史快照查询。</summary>
    public string? WorkOrderCode { get; init; }

    /// <summary>工单归属筛选口径：全部 / 已绑定 / 推断匹配 / 未绑定。</summary>
    public WorkOrderMatchMode WorkOrderMatchMode { get; init; } = WorkOrderMatchMode.All;

    /// <summary>推断匹配用的工单型号编码；仅 WorkOrderMatchMode=Inferred 时参与过滤。</summary>
    public string? InferredWorkOrderRecipeCode { get; init; }

    /// <summary>推断匹配用的工单时间窗起止；仅 WorkOrderMatchMode=Inferred 时参与过滤。</summary>
    public DateTime? InferredWorkOrderFrom { get; init; }
    public DateTime? InferredWorkOrderTo { get; init; }

    public int Skip { get; init; }
    public int Take { get; init; } = 50;

    /// <summary>Opaque continuation token returned by a previous page. Used for stable forward paging.</summary>
    public string? AfterCursor { get; init; }

    /// <summary>排序列，默认触发时间（页面的默认视图）。</summary>
    public CollectSortField SortBy { get; init; } = CollectSortField.TriggerTime;

    /// <summary>是否降序。时间列默认 true（最近在前）；点击其余列表头时默认升序。</summary>
    public bool SortDescending { get; init; } = true;

    /// <summary>本次查询使用的业务时区 ID；为空时使用系统固定的业务时区。</summary>
    public string? BusinessTimeZoneId { get; init; }
}

/// <summary>
/// 记录列表可排序的列。排序必须在存储侧完成：分页跨月份库，只排当前页等于没排。
/// </summary>
public enum CollectSortField
{
    TriggerTime,
    SerialNo,
    PalletCode,
    StationCode,
    RecipeCode,
    Judgement,
    ResultCode,
    DurationMs
}

public sealed class CollectRecordListItem
{
    public required string MonthKey { get; init; }
    public required CollectRecord Record { get; init; }

    /// <summary>触发时刻按业务时区实时换算的展示时间（显式标注展示来源与原始采集来源）。</summary>
    public DisplayTime? DisplayTriggerTime { get; init; }

    /// <summary>完成时刻按业务时区实时换算的展示时间。</summary>
    public DisplayTime? DisplayCompleteTime { get; init; }

    /// <summary>触发时间来源（ServerUtc / PlcClock）。</summary>
    public TimeSource TriggerTimeSource { get; init; } = TimeSource.ServerUtc;
}

/// <summary>
/// 单件履历：记录从对应月份库按精确流水号查出，并按会话 ID 归组。
/// Session 为空表示历史记录缺少有效的会话关联，不能假定履历完整。
/// </summary>
public sealed class CollectSessionTrace
{
    public required string MonthKey { get; init; }
    public long? SessionId { get; init; }
    public PalletSession? Session { get; init; }
    public required IReadOnlyList<CollectRecord> Records { get; init; }
}


/// <summary>会话维度查询：按托盘会话 Open / Closed / Abnormal 浏览，而不是单站采集行。</summary>
public sealed class SessionQueryRequest
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public string? PalletCode { get; init; }
    public string? SerialNo { get; init; }
    public SessionStatus? Status { get; init; }
    public Judgement? Judgement { get; init; }

    /// <summary>型号过滤：null = 全部；"" = 仅「未选型号」；其它 = 精确匹配 RecipeCode（会话侧取首条记录快照或空）。</summary>
    public string? RecipeCode { get; init; }

    /// <summary>跨改码追溯同一型号时使用；非空时按列表精确匹配并覆盖 <see cref="RecipeCode"/>。</summary>
    public IReadOnlyList<string>? RecipeCodes { get; init; }

    /// <summary>工单精确绑定过滤：会话首站锁定的工单稳定标识。</summary>
    public int? WorkOrderId { get; init; }

    /// <summary>工单快照号过滤；工单改名/删除后仍可按历史快照查询。</summary>
    public string? WorkOrderCode { get; init; }

    /// <summary>工单归属筛选口径：全部 / 已绑定 / 推断匹配 / 未绑定。</summary>
    public WorkOrderMatchMode WorkOrderMatchMode { get; init; } = WorkOrderMatchMode.All;

    public int Skip { get; init; }
    public int Take { get; init; } = 50;

    /// <summary>会话游标分页续页令牌；与过滤条件/作用域绑定，传入时不再读取 Skip+Take 条候选。</summary>
    public string? AfterCursor { get; init; }

    /// <summary>本次查询使用的业务时区 ID；为空时使用系统固定的业务时区。</summary>
    public string? BusinessTimeZoneId { get; init; }
}

public sealed class SessionListItem
{
    public required string MonthKey { get; init; }
    public required PalletSession Session { get; init; }

    /// <summary>会话内采集站数；列表一眼看出走了几站。</summary>
    public int RecordCount { get; init; }

    /// <summary>会话关联的型号编码（取会话内任意一条记录的 RecipeCode；无记录时为空）。</summary>
    public string RecipeCode { get; init; } = "";

    /// <summary>会话开始时刻按业务时区实时换算的展示时间。</summary>
    public DisplayTime? DisplayStartTime { get; init; }

    /// <summary>会话结束时刻按业务时区实时换算的展示时间。</summary>
    public DisplayTime? DisplayEndTime { get; init; }

    /// <summary>会话开始时间来源（ServerUtc / PlcClock）。</summary>
    public TimeSource StartTimeSource { get; init; } = TimeSource.ServerUtc;
}

public sealed class SessionQueryResult
{
    public required int Total { get; init; }
    public required IReadOnlyList<SessionListItem> Items { get; init; }

    /// <summary>下一页会话游标；当前页已到末尾时为 null。</summary>
    public string? NextCursor { get; init; }

    /// <summary>本次查询无法读取或已隔离的月份库；非空表示结果不完整。</summary>
    public IReadOnlyList<string> UnavailableMonths { get; init; } = [];

    public IReadOnlyList<MonthQueryIssue> Issues { get; init; } = [];

    public bool IsComplete => UnavailableMonths.Count == 0;

    /// <summary>本次查询与展示时间换算所使用的业务时区 ID。</summary>
    public string BusinessTimeZoneId { get; init; } = "";
}

public sealed class CollectQueryResult
{
    public required int Total { get; init; }
    public required IReadOnlyList<CollectRecordListItem> Items { get; init; }
    /// <summary>Continuation token for the next page, when the current page is full.</summary>
    public string? NextCursor { get; init; }

    /// <summary>本次查询无法读取或已隔离的月份库；非空表示结果不完整。</summary>
    public IReadOnlyList<string> UnavailableMonths { get; init; } = [];

    public IReadOnlyList<MonthQueryIssue> Issues { get; init; } = [];

    public bool IsComplete => UnavailableMonths.Count == 0;

    /// <summary>本次查询与展示时间换算所使用的业务时区 ID。</summary>
    public string BusinessTimeZoneId { get; init; } = "";
}

/// <summary>
/// 跨月查询中某个月库的异常。默认只记录不抛出，由结果上的 UnavailableMonths 暴露；
/// 诊断与日志使用同一份原因。
/// </summary>
public sealed record MonthQueryIssue(string MonthKey, string Reason, bool Quarantined, string? QuarantineId = null);

/// <summary>跨月查询的统一超时设置。0 或负数表示不启用超时（仅受调用方取消令牌约束）。</summary>
public sealed class RuntimeQueryOptions
{
    public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>跨月查询允许同时打开/读取的月份库上限（全局并发闸门）；默认 4。</summary>
    public int MaxConcurrentMonthReads { get; init; } = 4;
}

/// <summary>查询超过统一超时上限。与调用方取消区分开：前者是系统保护，后者是用户/停机动作。</summary>
public sealed class QueryTimeoutException : TimeoutException
{
    public QueryTimeoutException(string operation, TimeSpan timeout, Exception? innerException = null)
        : base($"查询“{operation}”超过 {timeout.TotalSeconds:0.###} 秒超时限制", innerException)
    {
        Operation = operation;
        Timeout = timeout;
    }

    public string Operation { get; }
    public TimeSpan Timeout { get; }
}

/// <summary>月份库文件损坏（SQLITE_CORRUPT / SQLITE_NOTADB），已隔离到 quarantine 目录。</summary>
public sealed class MonthDatabaseCorruptException : IOException
{
    public MonthDatabaseCorruptException(string monthKey, string? quarantineId, Exception innerException)
        : base($"月份库 {monthKey} 已损坏并隔离{(quarantineId is null ? "" : $"（隔离编号 {quarantineId}）")}", innerException)
    {
        MonthKey = monthKey;
        QuarantineId = quarantineId;
    }

    public string MonthKey { get; }
    public string? QuarantineId { get; }
}

/// <summary>已隔离到 quarantine 的月份库。RestoredAt 非空表示已恢复，不再算未决故障。</summary>
public sealed record MonthQuarantineInfo(
    string Id,
    string MonthKey,
    DateTime QuarantinedAt,
    string Reason,
    DateTime? RestoredAt = null,
    string? RestoredFrom = null);

public sealed record MonthRestoreResult(bool Success, string? Error = null, string? BackupSource = null)
{
    public static MonthRestoreResult Ok(string backupSource) => new(true, null, backupSource);
    public static MonthRestoreResult Fail(string error) => new(false, error);
}

/// <summary>月库损坏隔离与恢复入口：自动隔离由 RuntimeDbFactory 在打开损坏库时完成，这里提供检查和恢复。</summary>
public interface IRuntimeMonthRecovery
{
    IReadOnlyList<MonthQuarantineInfo> ListQuarantined(bool includeRestored = false);

    Task<MonthRestoreResult> RestoreFromFileAsync(string monthKey, string backupDbPath, CancellationToken cancellationToken = default);

    Task<MonthRestoreResult> RestoreFromBackupSetAsync(string monthKey, string backupSetDirectory, CancellationToken cancellationToken = default);
}

/// <summary>
/// 产量统计的一格：某天 × 某型号 × 某判定的记录数。
/// 报表最终只画十来个格子，所以计数在 SQL 侧完成 ——
/// 区间内有几万条记录时，把行拉进内存再分组是纯浪费（实测占页面进入耗时的一大半）。
/// </summary>
public sealed class JudgementCount
{
    /// <summary>触发时刻所在自然日（当天 00:00）。和 <see cref="Hour"/> 一起才能归进班次。</summary>
    public DateTime Day { get; init; }

    /// <summary>触发时刻的小时，0–23。班次按整点切，同一小时不会跨班。</summary>
    public int Hour { get; init; }
    /// <summary>判定时生效的型号编码；空字符串表示当时未选型号。</summary>
    public string RecipeCode { get; init; } = "";
    public Judgement Judgement { get; init; }
    public int Count { get; init; }
}

/// <summary>不良 / 预警统计的窄投影。没读到数和越过红线都可能标着超限，用 <see cref="Missing"/> 分开。</summary>
public sealed class TagIssuePoint
{
    public string TagName { get; init; } = "";

    /// <summary>必填点位没有数值。这种行不是工艺超差。</summary>
    public bool Missing { get; init; }
}

/// <summary>还在规格限内的一次读数，用来算离红线还有多远。</summary>
public readonly record struct InSpecReading(double Value, double? Lower, double? Upper);

/// <summary>
/// 趋势统计的窄投影：只要某个点位自身的数值、时间与托盘码。
/// </summary>
public sealed class TagTrendPoint
{
    public DateTime Time { get; init; }
    public double Value { get; init; }
    public string PalletCode { get; init; } = "";
    public TagPurpose? PurposeSnapshot { get; init; }

    /// <summary>采集当时生效的规格限，与 <see cref="Value"/> 同源；改动前的历史行为 null。</summary>
    public double? LowerLimit { get; init; }

    public double? UpperLimit { get; init; }
}

/// <summary>
/// 波形特征的窄投影：一次取回建基线与打分所需的全部字段。
/// 服务端按曲线定义 + 序列过滤，不展开任何导航集合。
/// </summary>
public sealed class CurveFeaturePoint
{
    public long CurveRecordId { get; init; }

    public DateTime Time { get; init; }

    public string PalletCode { get; init; } = "";

    /// <summary>所属采集记录的实际判定；只有 OK 样本可以建立基线。</summary>
    public Judgement ActualJudgement { get; init; }

    public bool IsNg => ActualJudgement == Judgement.Ng;

    /// <summary>该曲线判定时生效的产品型号；用于避免切换型号后基线整体失配。</summary>
    public string RecipeCode { get; init; } = "";

    public string SeriesName { get; init; } = "";

    public SeriesRole Role { get; init; }

    public CurveFeature Feature { get; init; } = new();

    /// <summary>本次采集耗时（毫秒），与曲线点数一起用于估算采样频率。</summary>
    public int DurationMs { get; init; }

    /// <summary>曲线记录里的实际点数（定义点数与落盘点数可能不同）。</summary>
    public int CurvePointCount { get; init; }

    /// <summary>曲线文件相对路径；用于在基线页按需加载原始波形预览。</summary>
    public string CurveFileRelativePath { get; init; } = "";

    /// <summary>曲线文件 CRC32；0 表示历史记录没有校验值。</summary>
    public uint CurveFileCrc32 { get; init; }
}

/// <summary>区间内某序列某个型号的样本计数。</summary>
public sealed record CurveRecipeSampleCount(string RecipeCode, int Total, int Ng, int Unjudged = 0);

/// <summary>采集写入：落一条记录，或把在制会话标成异常。</summary>
public sealed class PostCommitStateUpdateException : Exception
{
    public PostCommitStateUpdateException(Exception innerException)
        : base("采集记录已入库，但在制会话索引更新失败", innerException)
    {
    }
}

public interface ICollectWriter
{
    Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default);
    Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default);
    Task MarkSessionAbnormalAsync(string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default);

    /// <summary>
    /// 响应码确认为成功后，把 PLC 确认值与最后一次确认时间记到会话上。
    /// 默认空实现保持旧写入器/测试替身兼容。
    /// </summary>
    Task RecordSessionConfirmationAsync(
        string monthKey,
        long sessionId,
        short ackValue,
        DateTime confirmedAt,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

/// <summary>
/// 分阶段写入回执：月库事务提交后，会话索引更新所需的意图标识。
/// <see cref="Duplicate"/> 为 true 表示命中统一事件唯一键，已按幂等语义跳过重复写入。
/// </summary>
public sealed record CollectCommitReceipt(
    long? IndexIntentId = null,
    bool Duplicate = false,
    long? ExistingRecordId = null,
    string? ExistingMonthKey = null,
    string? ExistingSerialNo = null,
    short? ExistingResultCode = null,
    Judgement? ExistingJudgement = null,
    bool ExistingConfirmed = false,
    string? ExistingConfirmationStatus = null,
    CollectRecord? ExistingRecord = null);

/// <summary>
/// 把「月库提交」与「提交后在制索引更新」拆成两个可独立治理的显式阶段。
/// 未实现本接口的写入器仍由 <see cref="ICollectWriter.SaveAsync"/> 一步完成，采集协调器回退适配。
/// </summary>
public interface ICollectStagedWriter
{
    /// <summary>提交月库事务（记录、会话、曲线元数据、索引意图、待回写留证、MES 意图）并返回回执；提交后索引尚未更新。</summary>
    Task<CollectCommitReceipt> CommitRecordAsync(CollectSaveRequest request, CancellationToken cancellationToken = default);

    /// <summary>提交后更新配置库在制索引并清理已完成的索引意图；失败抛出 <see cref="PostCommitStateUpdateException"/>。</summary>
    Task CompleteSessionIndexAsync(CollectSaveRequest request, CollectCommitReceipt receipt, CancellationToken cancellationToken = default);
}

/// <summary>采集查询：明细、会话履历。不包含报表聚合。</summary>
public interface ICollectQuery
{
    Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default);
    Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default); Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 某个月库里是否已有这个流水号。单个托盘会跨工站复用流水号，不能用它判断某次采集是否已入库。
    /// </summary>
    Task<bool> ExistsBySerialAsync(string monthKey, string serialNo, CancellationToken cancellationToken = default);
    /// <summary>补传幂等判断：同一流水号下的不同工站或不同触发必须分别入库。</summary>
    Task<bool> ExistsCollectAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default);
    Task<long?> FindCollectRecordIdAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default);

    /// <summary>按统一事件身份判断记录是否已入库（防 PLC 重复触发、重启重复落库、补传重复写入）。</summary>
    Task<bool> ExistsByEventIdentityAsync(string monthKey, string eventIdentity, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>按统一事件身份查找已入库记录主键；未找到返回 null。</summary>
    Task<long?> FindRecordIdByEventIdentityAsync(string monthKey, string eventIdentity, CancellationToken cancellationToken = default)
        => Task.FromResult<long?>(null);
    Task<PalletSession?> GetSessionAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CollectRecord>> GetSessionRecordsAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按站点、设备、设备批次、工站和设备事件号跨月查找已提交记录（用于设备事件早查重）。
    /// 旧实现未覆盖时返回 null，由调用方继续走原有落库查重。
    /// </summary>
    Task<LocatedCollectRecord?> FindDeviceEventRecordAsync(
        string siteId,
        int deviceId,
        string deviceBatch,
        int stationId,
        long deviceEventId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<LocatedCollectRecord?>(null);

    /// <summary>查找同一站点/设备/工站最近一次已提交的设备事件，用于识别设备更换或事件号归零。</summary>
    Task<DeviceEventCursor?> FindLatestDeviceEventAsync(
        string siteId,
        int deviceId,
        int stationId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DeviceEventCursor?>(null);
    Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(string serialNo, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(long sessionId, CancellationToken cancellationToken = default);
}

/// <summary>报表与基线用的窄投影。调用方看不到写入和删库。</summary>
/// <summary>配置历史回测查询条件：按月库聚合读取带点位值/曲线特征的原始记录（只读）。</summary>
public sealed record ConfigurationBacktestQuery(
    DateTime From,
    DateTime To,
    int? StationId = null,
    string? StationCode = null,
    string? RecipeCode = null,
    int? WorkOrderId = null,
    string? WorkOrderCode = null,
    int MaxRecords = 20000);

public sealed record ConfigurationBacktestRecordRow(string MonthKey, CollectRecord Record);

public interface IRuntimeAnalytics
{
    Task<IReadOnlyList<CollectRecord>> QueryForReportAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>
    /// 配置修改历史回测用：跨月库读取区间内最近 MaxRecords+1 条匹配记录（含点位值、产品位占用、曲线特征）。
    /// 只读 AsNoTracking，不修改任何历史生产数据。
    /// </summary>
    Task<IReadOnlyList<ConfigurationBacktestRecordRow>> QueryForConfigBacktestAsync(
        ConfigurationBacktestQuery query,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ConfigurationBacktestRecordRow>>([]);

    /// <summary>
    /// 产量统计：按 日 × 型号 × 判定 在服务端聚合好的计数。
    /// </summary>
    /// <param name="stationId">工站过滤：null = 全部工站。</param>
    /// <param name="recipeCode">型号过滤：null = 不限；"" = 仅「未选型号」；其它 = 精确匹配。</param>
    Task<IReadOnlyList<JudgementCount>> CountJudgementsAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 末站已经关掉的件。时间按会话结束时刻，不按各站的采集时刻。
    /// 型号在取数时过滤；工站筛选留给汇总，因为选了工站之后看的是这一站自己的判定。
    /// </summary>
    Task<IReadOnlyList<FinishedPieceObservation>> ListFinishedPiecesAsync(DateTime from, DateTime to, string? recipeCode = null, CancellationToken cancellationToken = default);

    /// <summary>按工单绑定快照统计进度；单位是件（会话/产品），不累加工站行。</summary>
    Task<WorkOrderProgress> GetWorkOrderProgressAsync(WorkOrderProgressQuery query, CancellationToken cancellationToken = default)
        => Task.FromResult(new WorkOrderProgress(query.PlannedQuantity, 0, 0, 0, 0, 0, 0));

    /// <summary>历史记录中出现过的工单绑定快照（去重），供工单改名/删除后仍能按快照查询。</summary>
    Task<IReadOnlyList<WorkOrderBindingSnapshot>> ListWorkOrderSnapshotsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<WorkOrderBindingSnapshot>>([]);

    /// <summary>
    /// 各站完成时刻。用来判断某一班哪一站停过。
    /// 调用方要多取班次两端以外的记录，才能看见跨过班次边界的那一段停顿。
    /// </summary>
    Task<IReadOnlyList<StationPass>> ListStationPassesAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>OEE 窄投影查询：返回区间内的工站完成事件（含判定、配方与工单快照）。</summary>
    Task<IReadOnlyList<DataTrace.Application.Reporting.Oee.OeePassObservation>> ListOeePassesAsync(
        DateTime from,
        DateTime to,
        IReadOnlyCollection<int>? stationIds = null,
        int? workOrderId = null,
        string? workOrderCode = null,
        string? recipeCode = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<DataTrace.Application.Reporting.Oee.OeePassObservation>>([]);

    /// <summary>区间内按工站统计 OK/NG/未判定的采集记录数（按完成时刻圈定）。</summary>
    Task<IReadOnlyList<StationJudgementCount>> CountStationJudgementsAsync(
        DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>日期范围内出现过的型号编码（含空串）；跨月库去重。</summary>
    Task<IReadOnlyList<string>> ListRecipeCodesAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>不良点位的窄投影查询（服务端按 IsOutOfLimit 过滤）。</summary>
    /// <param name="stationId">工站过滤：null = 全部工站。</param>
    /// <param name="recipeCode">型号过滤：null = 不限；"" = 仅「未选型号」；其它 = 精确匹配。</param>
    Task<IReadOnlyList<TagIssuePoint>> QueryOutOfLimitTagsAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 某个点在合格件上、且没有越出规格限的读数。直通率那个点用它看离红线还有多远。
    /// 不选工站时，件的判定是整件合格；选了工站时，只看这一站自己合格的记录。
    /// </summary>
    Task<IReadOnlyList<InSpecReading>> ListInSpecReadingsAsync(
        DateTime from,
        DateTime to,
        string stationCode,
        string tagName,
        int? stationId,
        string? recipeCode = null,
        CancellationToken cancellationToken = default);

    /// <summary>预警点位的窄投影查询（服务端按 IsWarning 过滤）。</summary>
    /// <param name="stationId">工站过滤：null = 全部工站。</param>
    /// <param name="recipeCode">型号过滤：null = 不限；"" = 仅「未选型号」；其它 = 精确匹配。</param>
    Task<IReadOnlyList<TagIssuePoint>> QueryWarningTagsAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default);

    /// <summary>单点位趋势的窄投影查询（服务端按 TagId 过滤）。</summary>
    /// <param name="recipeCode">型号过滤：null = 不限；"" = 仅「未选型号」；其它 = 精确匹配。</param>
    /// <param name="take">最多取区间内<b>最新</b>的多少点（升序返回）；0 表示不限。</param>
    Task<IReadOnlyList<TagTrendPoint>> QueryTagTrendAsync(DateTime from, DateTime to, int tagId, string? recipeCode = null, int take = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// 智能点位诊断用的样本窄投影：比 <see cref="TagTrendPoint"/> 多带质量标记、原始值、倍率与归档 CRC。
    /// 没有质量/原值就判不了"频繁无效值"和"类型对照"。
    /// </summary>
    /// <param name="take">最多取区间内<b>最新</b>的多少点（升序返回）；0 表示不限。</param>
    Task<IReadOnlyList<TagQualitySample>> QueryTagQualitySamplesAsync(
        int tagId,
        DateTime from,
        DateTime to,
        int take = 200,
        string? recipeCode = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TagQualitySample>>([]);

    /// <summary>区间内采集记录数（生产周期数），用于"周期性丢失"与停机抑制。</summary>
    Task<int> CountCollectRecordsAsync(
        DateTime from,
        DateTime to,
        int? stationId = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    /// <summary>
    /// 波形特征的窄投影查询：取某条曲线某个序列在区间内<b>最新的 take 条</b>。
    /// 基线应当反映设备"最近"的正常状态，而不是整段历史的平均，
    /// 因此用 take 限制样本量而不是把区间内全部特征拉进内存。
    /// </summary>
    /// <param name="seriesName">序列名；null 表示该曲线的全部序列。</param>
    /// <param name="recipeCodes">
    /// 型号过滤（服务端）；null 或空集合表示不限。必须传进来而不是取回内存再筛：
    /// take 是"最新 N 条"，先截断再按型号过滤的话，另一种型号最近产量大一点
    /// 就会把本型号的样本整段挤出去，基线直接空掉。
    /// </param>
    Task<IReadOnlyList<CurveFeaturePoint>> QueryCurveFeaturesAsync(
        int curveDefinitionId,
        string? seriesName,
        DateTime from,
        DateTime to,
        int take,
        IReadOnlyCollection<string>? recipeCodes = null,
        CancellationToken cancellationToken = default,
        Judgement? judgement = null);

    /// <summary>
    /// 区间内某条曲线某序列的样本数按型号分布（型号编码 → 条数）。
    /// 不受 take 限制，用于解释"型号不匹配"，也让"取到多少条样本"是真数而不是截断后的数。
    /// </summary>
    Task<IReadOnlyList<CurveRecipeSampleCount>> CountCurveFeaturesByRecipeAsync(
        int curveDefinitionId,
        string? seriesName,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <summary>当月每条记录的工站与判定，供进程启动时重算连续 NG。库不存在时返回空，不新建月份库。</summary>
    Task<IReadOnlyList<StationJudgementMark>> ListMonthJudgementsAsync(string monthKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// 每个工站每个点位最近 perTag 条观测，供启动时重算预警连续件数和过程漂移。
    /// 只取 since 之后的记录。库不存在时返回空，不新建月份库。
    /// </summary>
    Task<IReadOnlyList<TagObservation>> ListRecentTagObservationsAsync(
        string monthKey,
        DateTime since,
        int perTag,
        CancellationToken cancellationToken = default);
}

/// <summary>按月保留：列出月份库并整月删除。</summary>
public interface IRuntimeRetention
{
    IReadOnlyList<string> ListMonthKeys();

    /// <summary>
    /// 删除前的阻断检查（R10）：未确认回写留证、未决索引意图、未发布 MES 意图、
    /// 未关闭会话、以及截止之后仍有写入的跨月记录 —— 任何一项存在都说明这个月库
    /// 还被业务或恢复链路引用，整月删除会撕碎防重复证据或丢投递。
    /// </summary>
    Task<IReadOnlyList<string>> GetDeletionBlockersAsync(string monthKey, DateTime cutoff, CancellationToken cancellationToken = default);

    /// <summary>Counts curve/raw-file references in all retained month DBs except the candidate DB being removed.</summary>
    Task<(int Curves, int Archives)> GetExternalFileReferenceCountsAsync(
        string fileMonthKey, string excludingRuntimeMonthKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetExternalFileMonthKeysAsync(string runtimeMonthKey, CancellationToken cancellationToken = default);

    Task DeleteMonthAsync(string monthKey, CancellationToken cancellationToken = default);
}

/// <summary>运行库的全部能力。新代码按上面的窄接口依赖，这个组合留给仍要一次拿全的调用方。</summary>
public interface IRuntimeStore : ICollectWriter, ICollectQuery, IRuntimeAnalytics, IRuntimeRetention
{
    /// <summary>有权限人员补认历史记录工单归属；返回实际更新的记录数。</summary>
    Task<int> AssignWorkOrderAsync(
        string monthKey,
        IReadOnlyList<long> recordIds,
        WorkOrderBindingSnapshot binding,
        CancellationToken cancellationToken = default)
        => Task.FromResult(0);
}

public interface IActiveSessionStore
{
    Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default);
    Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default);
    Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 在制索引意图对账：月库提交后、config.db 索引更新前的硬退出窗口留下的未决意图，
/// 由它按产生顺序条件重放（仿 MES Outbox）。启动时先跑一轮，再周期兜底。
/// </summary>
public interface ISessionIndexRelay
{
    /// <summary>处理各月库未决意图，返回成功应用（而非作废）的条数。</summary>
    Task<int> RelayPendingAsync(int takePerMonth, CancellationToken cancellationToken = default);
    Task<int> CountPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 先应用未完成意图，再从各月库未关闭会话重建在制索引；核对索引指向是否存在并清理过期项。
    /// 幂等：索引已正确时返回 0，重复调用不会重复恢复。
    /// </summary>
    Task<int> RebuildFromRuntimeAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
}

/// <summary>
/// "已提交、待回写确认"事件的留证存取。留证落在记录所在月库，重启后依然生效；
/// 触发命中时查到未确认留证就只重试确认，绝不重新采集。
/// </summary>
public interface IPendingWriteBackStore
{
    /// <summary>留证一件已提交但回写未确认的事件；(流水号, 工站) 唯一，重复留证幂等。</summary>
    Task SaveAsync(PendingWriteBack pending, CancellationToken cancellationToken = default);

    /// <summary>某工站最早的未确认留证；没有返回 null。跨月份库查找。</summary>
    Task<PendingWriteBack?> FindOldestUnconfirmedAsync(int stationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingWriteBack>> ListManualReviewAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PendingWriteBack>> ListUnconfirmedAsync(CancellationToken cancellationToken = default);

    /// <summary>仅用于可证明事件身份的兼容路径；当前设备无稳定事件号时不得调用。</summary>
    Task DeleteAsync(string monthKey, long id, CancellationToken cancellationToken = default);

    /// <summary>只销账与当前月库记录精确匹配的非人工留证。</summary>
    Task DeleteByRecordIdAsync(string monthKey, long collectRecordId, CancellationToken cancellationToken = default);

    /// <summary>兼容留证重试元数据；当前无事件身份协议时人工阻塞不会推进自动重试。</summary>
    Task RecordFailedAttemptAsync(string monthKey, long id, int attempts, DateTime nextAttemptAt, CancellationToken cancellationToken = default);

    Task RequireManualReviewAsync(string monthKey, long id, string reason, CancellationToken cancellationToken = default);
    Task RequireManualReviewByRecordIdAsync(string monthKey, long collectRecordId, string reason, CancellationToken cancellationToken = default);

    /// <summary>按原月库键与记录 ID 查待确认留证（重复事件返回原确认状态）。</summary>
    Task<PendingWriteBack?> FindByRecordIdAsync(string monthKey, long collectRecordId, CancellationToken cancellationToken = default)
        => Task.FromResult<PendingWriteBack?>(null);

    Task<bool> ResolveManualReviewAsync(string monthKey, long id, string operatorName, string reason, string deviceStateEvidence, DateTime resolvedAt, CancellationToken cancellationToken = default);
}

public sealed record ManualConfirmationResolutionResult(bool Resolved, string? Error = null);

public enum PendingConfirmationResolutionMode
{
    /// <summary>Operator verified the original physical event is still present; write and read back its saved result code.</summary>
    SameEventConfirmed,
    /// <summary>Operator verified the original device already cleared the trigger; require the configured target to read non-trigger.</summary>
    DeviceAlreadyAcknowledged
}

/// <summary>Explicit operator resolution after the physical trigger/event has been checked and handled.</summary>
public interface IConfirmationRecoveryService
{
    Task<IReadOnlyList<PendingWriteBack>> ListPendingAsync(CancellationToken cancellationToken = default);
    Task<ManualConfirmationResolutionResult> ResolveAsync(
        string monthKey,
        long pendingId,
        string operatorName,
        string reason,
        string deviceStateEvidence,
        PendingConfirmationResolutionMode mode,
        CancellationToken cancellationToken = default);
}

public interface ISerialNumberGenerator
{
    Task<string> NextAsync(DateTime date, CancellationToken cancellationToken = default);
}

public interface ICurveFileStore
{
    /// <summary>
    /// 写入一条曲线的采样负载，返回实际落盘的相对路径与校验信息。
    /// </summary>
    /// <remarks>
    /// <b>不会覆盖已有文件</b>：目标路径被占用时自动让开一格（追加 <c>-2</c>、<c>-3</c>…）。
    /// 文件名里没有记录的唯一标识，序列号重复时两条记录会争同一个路径；
    /// 若覆盖后再因入库失败回滚，删掉的就是上一条记录的波形。因此调用方拿到的
    /// <c>RelativePath</c> 未必等于按命名规则推出的那个路径，必须用它返回的这一份。
    /// </remarks>
    Task<(string RelativePath, long FileSize, uint Crc32)> WriteAsync(
        DateTime triggerTime,
        string serialNo,
        int stationId,
        int positionIndex,
        string curveCode,
        CurvePayload payload,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 读回曲线负载。<paramref name="expectedCrc"/> 非空时校验内容，
    /// 不一致抛 <see cref="InvalidDataException"/>（界面据此区分"损坏"与"缺失"）；
    /// 传 null 表示不校验（历史行没有校验值时只能这样）。
    /// </summary>
    Task<CurvePayload> ReadAsync(string relativePath, uint? expectedCrc = null, CancellationToken cancellationToken = default);

    /// <summary>删掉某个已写入的曲线文件（相对路径由 <see cref="WriteAsync"/> 给出）。文件不在时静默返回。</summary>
    Task DeleteFileAsync(string relativePath, CancellationToken cancellationToken = default);

    Task DeleteMonthAsync(string yyyy, string mm, CancellationToken cancellationToken = default);
}

/// <summary>归档一次文件源原始字节时携带的来源元数据（格式、编码、原文件名、事件标识、摘要）。</summary>
public sealed record CollectArchiveWriteRequest(
    DateTime TriggerTime,
    string PalletCode,
    int StationId,
    byte[] Content,
    DataFileFormat Format = DataFileFormat.Json,
    string? OriginalFileName = null,
    string? SourceEncoding = null,
    string? EventIdentity = null,
    string? Sha256 = null);

/// <summary>
/// 文件源工站读到的原始 JSON 的归档。与曲线文件同一套思路：
/// 内容单独落盘、记录里只存 相对路径 + 大小 + CRC32，读取时按 CRC 区分损坏与缺失。
/// </summary>
/// <remarks>
/// 归档的是设备写下的<b>原始字节</b>，不重新序列化：判废争议时它是唯一能证明
/// "设备当时到底写了什么"的东西，任何二次加工都会削弱这个作用。
/// </remarks>
public interface ICollectArchiveStore
{
    /// <summary>
    /// 归档一份原始 JSON，返回实际落盘的相对路径与校验信息。
    /// </summary>
    /// <remarks>
    /// <b>不会覆盖已有文件</b>：目标路径被占用时自动让开一格（追加 <c>-2</c>、<c>-3</c>…）。
    /// 调用方必须使用返回值里的路径，不要自己按命名规则去拼。
    /// </remarks>
    Task<(string RelativePath, long FileSize, uint Crc32)> WriteAsync(
        DateTime triggerTime,
        string palletCode,
        int stationId,
        byte[] content,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 带来源元数据的归档：新实现按格式命名（.json/.csv）并保存格式、编码、原始文件名、事件标识与摘要；
    /// 旧实现未覆盖时回退到 <see cref="WriteAsync"/>，保证既有存储实现仍可用。
    /// </summary>
    Task<(string RelativePath, long FileSize, uint Crc32)> WriteWithMetadataAsync(
        CollectArchiveWriteRequest request,
        CancellationToken cancellationToken = default)
        => WriteAsync(request.TriggerTime, request.PalletCode, request.StationId, request.Content, cancellationToken);

    /// <summary>
    /// 读回归档。<paramref name="expectedCrc"/> 非空时校验内容，
    /// 不一致抛 <see cref="InvalidDataException"/>（界面据此区分"损坏"与"缺失"）；
    /// 传 null 表示不校验（历史行没有校验值）。
    /// </summary>
    Task<byte[]> ReadAsync(string relativePath, uint? expectedCrc = null, CancellationToken cancellationToken = default);

    /// <summary>删掉某个已归档的文件（相对路径由 <see cref="WriteAsync"/> 给出）。文件不在时静默返回。</summary>
    Task DeleteFileAsync(string relativePath, CancellationToken cancellationToken = default);

    Task DeleteMonthAsync(string yyyy, string mm, CancellationToken cancellationToken = default);
}

/// <summary>还没补传入库的缓存件数，以及最早一笔的写入时间。</summary>
public readonly record struct SpoolBacklog(int Count, DateTime? OldestAt);

/// <summary>
/// 补传队列里的一条。
/// </summary>
/// <remarks>
/// 光有件数不足以排查"为什么一直补不进去"：得看到底是哪几件、试了几次、上一次失败的具体原因。
/// <paramref name="Attempts"/> 与 <paramref name="LastError"/> 来自补传失败时写的旁车文件，
/// 补传成功（文件被删）时一起消失。
/// </remarks>
public sealed record SpoolEntry(
    string FileName,
    DateTime CreatedAt,
    string MonthKey,
    string StationCode,
    string PalletCode,
    string SerialNo,
    DateTime TriggerTime,
    short ResultCode,
    int Attempts,
    DateTime? LastAttemptAt,
    string? LastError,
    bool PostCommitRepairPending = false,
    bool RequiresManualReview = false,
    string? EventIdentity = null,
    long? DeviceEventId = null,
    int? StationId = null,
    string? FailureStage = null,
    string? RepairResult = null);

/// <summary>手动补传一条的结果。</summary>
public sealed record SpoolReplayResult(bool Ok, string? Error)
{
    public static SpoolReplayResult Success { get; } = new(true, null);
}

public interface ISpoolStore
{
    /// <summary>
    /// 把一次落库失败的采集请求缓存到本地。
    /// </summary>
    /// <returns>缓存文件名。</returns>
    /// <remarks>
    /// 返回文件名是为了让调用方把它写进日志：光有"工站 ST020 写库失败"这一行，
    /// 与之后那行"补传成功 datatrace_..._xxx.spool.json"之间没有任何共同字段，
    /// 事后只能靠时间戳手工比对。文件名是这两端天然的交汇点。
    /// </remarks>
    Task<string> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListAsync(CancellationToken cancellationToken = default);
    /// <summary>只反序列化有限页的最早缓存，避免大积压一次性载入所有曲线载荷。</summary>
    Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListPageAsync(int skip, int take, CancellationToken cancellationToken = default);

    /// <summary>只列缓存文件名，不反序列化请求和曲线。补传按文件名再逐条读取。</summary>
    async Task<IReadOnlyList<string>> ListFileNamesAsync(CancellationToken cancellationToken = default)
        => (await ListAsync(cancellationToken).ConfigureAwait(false)).Select(item => item.FileName).ToList();
    Task<bool> HasMonthEntriesAsync(string monthKey, CancellationToken cancellationToken = default);
    Task<bool> HasPendingForStationAsync(int stationId, CancellationToken cancellationToken = default);
    Task DeleteAsync(string fileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// 按文件名读回一条缓存；文件不在（多半刚被补传成功或清理）或读不出来时返回 null。
    /// </summary>
    /// <remarks>
    /// 手动补传单条走这里，而不是 <see cref="ListAsync"/>：队列大起来之后，
    /// 为找一条而把整队反序列化一遍，点击的代价会随队列长度增长。
    /// </remarks>
    Task<CollectSaveRequest?> ReadOneAsync(string fileName, CancellationToken cancellationToken = default);

    /// <summary>只数文件、不读内容。看板和报警轮询用它，避免把每条缓存反序列化一遍。</summary>
    Task<SpoolBacklog> DescribeAsync(CancellationToken cancellationToken = default);

    /// <summary>带失败记录的清单。会反序列化每条缓存，只给诊断页按需调用。</summary>
    Task<IReadOnlyList<SpoolEntry>> ListEntriesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// 记下一次补传失败：尝试次数加一，并把原因写进旁车文件。
    /// </summary>
    /// <remarks>
    /// 不写旁车就只能靠翻日志 —— 而日志是滚动且有限量的，等你要查"昨天为什么补不进去"时它可能已经被滚掉了。
    /// </remarks>
    Task NoteFailureAsync(string fileName, string error, CancellationToken cancellationToken = default);
}
