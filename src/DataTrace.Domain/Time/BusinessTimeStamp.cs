using System.Diagnostics;

namespace DataTrace.Domain.Time;

/// <summary>
/// 时间来源标识：明确区分 PLC 设备时钟、服务器 UTC 时钟与业务时区展示时间。
/// </summary>
public enum TimeSource
{
    /// <summary>服务器 UTC 时钟（由 TimeProvider.GetUtcNow 获取）。</summary>
    ServerUtc = 0,

    /// <summary>PLC 设备时钟（无时区墙钟，按业务时区换算到 UTC）。</summary>
    PlcClock = 1,

    /// <summary>展示本地时间（由持久化 UTC 按业务时区实时换算）。</summary>
    DisplayLocal = 2
}

/// <summary>带有明确来源标识的 UTC 绝对时刻。</summary>
public readonly record struct SourcedTimestamp(DateTimeOffset Utc, TimeSource Source)
{
    public DateTime UtcDateTime => Utc.UtcDateTime;

    public DisplayTime ToDisplay(BusinessTimeZone timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        return timeZone.ToDisplay(Utc, Source);
    }
}

/// <summary>
/// 展示时间：由持久化 UTC 按业务时区实时换算得到，同时显式保留显示来源与原始采集来源。
/// </summary>
public sealed record DisplayTime(
    DateTime LocalWallTime,
    DateTimeOffset BusinessOffsetTime,
    string TimeZoneId,
    int UtcOffsetMinutes,
    int DstAdjustmentMinutes,
    bool IsDaylightSaving,
    TimeSource OriginSource,
    TimeSource Source = TimeSource.DisplayLocal);

/// <summary>某业务时刻的夏令时调整信息。</summary>
public readonly record struct BusinessDstInfo(
    bool IsDaylightSaving,
    int UtcOffsetMinutes,
    int AdjustmentMinutes);

/// <summary>
/// 统一业务时间戳：同一时刻同时固化 UTC、业务本地墙钟、班次编号、时区标识与夏令时调整信息。
/// 数据库保存本值；页面展示时再由业务时区换算为现场时间。
/// </summary>
/// <summary>
/// 一条记录/会话的三个独立业务时间口径：会话归档月、触发时刻、完工班次；
/// 每项均保留原始 UTC 偏移信息，查询边界必须按同一业务时区换算。
/// </summary>
public sealed record BusinessRecordTimeParts(
    string ArchiveMonthKey,
    DateTime TriggerTimeUtc,
    DateTime TriggerLocalTime,
    int TriggerOffsetMinutes,
    string TriggerShiftCode,
    DateTime CompleteTimeUtc,
    DateTime CompleteLocalTime,
    int CompleteOffsetMinutes,
    string CompletionShiftCode);

public sealed record BusinessTimeStamp(
    DateTimeOffset Utc,
    DateTime Local,
    string ShiftCode,
    string TimeZoneId,
    int UtcOffsetMinutes,
    int DstAdjustmentMinutes,
    bool IsDaylightSaving)
{
    public DateTime UtcDateTime => Utc.UtcDateTime;

    public DateTimeOffset ToBusiness(BusinessTimeZone timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        return timeZone.ToBusiness(Utc);
    }
}

/// <summary>
/// 采集耗时统一使用单调时钟计算，禁止用系统时间差（系统时间可能被 NTP/人工调整）。
/// </summary>
public static class MonotonicClock
{
    public static long Timestamp() => Stopwatch.GetTimestamp();

    public static TimeSpan ElapsedSince(long startTimestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    public static int ElapsedMilliseconds(long startTimestamp)
    {
        var elapsed = ElapsedSince(startTimestamp).TotalMilliseconds;
        if (elapsed <= 0)
        {
            return 0;
        }

        return elapsed >= int.MaxValue ? int.MaxValue : (int)elapsed;
    }

    public static long TicksSince(long startTimestamp) => ElapsedSince(startTimestamp).Ticks;
}
