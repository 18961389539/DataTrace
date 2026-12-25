namespace DataTrace.Application.Alarms;

public enum LineAlarmKind
{
    HeartbeatStale = 0,
    MesBacklog = 1,
    ConsecutiveNg = 2,
    StationFault = 3,
    SpoolBacklog = 4,
    ConsecutiveProcess = 5,
    SessionSuperseded = 6,
    ConsecutiveWarning = 7,
    ProcessDrift = 8,
    OpenSession = 9,

    /// <summary>数据盘剩余空间不足。不看采集开关：产线停下磁盘照样会被备份与归档吃掉。</summary>
    DiskLow = 10,
    CollectionOverdue = 11,

    /// <summary>工站自定义设备报警（配置条目触发）。</summary>
    CustomDevice = 12,

    /// <summary>
    /// 队列容量饱和（改进项 5）：PLC 读取 / 采集任务 / 补传 / MES Outbox / 实时事件 / 日志
    /// 任一队列达到上限并已暂停接收新任务。
    /// </summary>
    QueueBacklog = 13,

    /// <summary>重复设备事件与已提交记录冲突（托盘/配方/关键载荷不一致），已阻止自动确认，需人工核对。</summary>
    DuplicateEventConflict = 14,

    /// <summary>月库与本地 spool 同时失败，原始采集请求仅留在内存保护队列（独立报警，不跨掉电）。</summary>
    MemoryHold = 15,

    /// <summary>月库与本地 spool 同时失败（双重存储故障）：即使应急缓存承接，也必须最高等级报警。</summary>
    DualStorageFailure = 16,

    /// <summary>自动备份失败、超过 RPO 阈值或最近恢复演练失败。</summary>
    BackupFailed = 17,

    /// <summary>HTTPS 证书即将过期、已过期或缺失。</summary>
    CertificateExpiring = 18,

    /// <summary>PLC 时钟与服务器偏差或工控机 NTP 偏差超过阈值。</summary>
    ClockDrift = 19
}

/// <summary>某工站当前处于内存保护状态（原始请求未持久化）。</summary>
public sealed record StationMemoryHoldNotice(
    int StationId,
    string StationCode,
    string SerialNo,
    DateTime HeldSince,
    int Attempts,
    string? Detail);

/// <summary>某工站发生月库与本地 spool 同时失败的双重存储故障（应急缓存或内存保护承接）。</summary>
public sealed record StationDualStorageNotice(
    int StationId,
    string StationCode,
    int EntryCount,
    string? SerialNo,
    string? EmergencyTier,
    string? Detail);

/// <summary>同一工站上分开计的两串连续不合格。</summary>
public enum StationStreakKind
{
    /// <summary>质量不合格（结果码 11）。</summary>
    Quality = 0,

    /// <summary>采集没采成或跳站（结果码 4、5、6、8）。</summary>
    Process = 1
}

/// <summary>
/// 一条正在呼叫的异常。Key 在同一次异常持续期间保持不变。
/// 可选字段携带去重与审计所需的现场上下文（工站、点位、配方、设备、设备状态、关联采集记录）。
/// </summary>
public sealed record LineAlarm(
    string Key,
    LineAlarmKind Kind,
    string Message,
    int? StationId = null,
    int? TagDefinitionId = null,
    string? RecipeCode = null,
    string? DeviceId = null,
    string? DeviceState = null,
    DataTrace.Domain.Enums.AlarmSeverity? Severity = null,
    string? RawValue = null,
    string? CollectRecordMonthKey = null,
    long? CollectRecordId = null);

public sealed class LineAlarmSnapshot
{
    public static LineAlarmSnapshot Empty { get; } = new([]);

    public LineAlarmSnapshot(IReadOnlyList<LineAlarm> alarms)
    {
        Alarms = alarms;
    }

    public IReadOnlyList<LineAlarm> Alarms { get; }

    public string Signature => string.Join('|', Alarms.Select(a => a.Key));
}

/// <summary>某一工站当前连续不合格的件数。合格会把质量不合格和采集失败两串都清掉。</summary>
public readonly record struct StationNgStreak(
    int StationId,
    string StationCode,
    int Count,
    StationStreakKind Kind = StationStreakKind.Quality);

/// <summary>一块正在故障的工站。只描述这一轮要不要叫人。</summary>
public readonly record struct StationFaultNotice(int StationId, string StationCode, string Detail);

/// <summary>一次性事件的 Key。条件消失后仍留着等人接手，直到被接手才允许解除。</summary>
public static class LineAlarmKeys
{
    public const string SessionSupersededPrefix = "abandon:";
    public const string DuplicateEventConflictPrefix = "duplicate-conflict:";

    public static string SessionSuperseded(long sessionId)
        => SessionSupersededPrefix + sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string DuplicateEventConflict(string monthKey, long recordId)
        => $"{DuplicateEventConflictPrefix}{monthKey}:{recordId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    public static bool StaysUntilAcknowledged(string key)
        => key.StartsWith(SessionSupersededPrefix, StringComparison.Ordinal)
           || key.StartsWith(DuplicateEventConflictPrefix, StringComparison.Ordinal);
}
