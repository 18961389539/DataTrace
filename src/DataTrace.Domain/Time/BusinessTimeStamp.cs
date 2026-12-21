using System.Diagnostics;

namespace DataTrace.Domain.Time;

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
