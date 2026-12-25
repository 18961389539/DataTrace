using System.Globalization;

namespace DataTrace.Domain.Time;

public enum AmbiguousTimeResolution
{
    /// <summary>夏令时回拨重叠时段取较早的 UTC 时刻（对应较大的本地偏移）。</summary>
    Earlier = 0,

    /// <summary>夏令时回拨重叠时段取较晚的 UTC 时刻。</summary>
    Later = 1
}

/// <summary>某个本地日期/月份在 UTC 时间轴上的边界；结束边界为不含上界。</summary>
public readonly record struct UtcTimeWindow(DateTimeOffset StartUtc, DateTimeOffset EndUtc)
{
    public bool Contains(DateTimeOffset instant) => instant >= StartUtc && instant < EndUtc;
}

/// <summary>查询用的 UTC 时间范围（起止都含），由明确的业务时区把本地条件换算而来。</summary>
public readonly record struct UtcQueryRange(DateTimeOffset FromInclusiveUtc, DateTimeOffset ToInclusiveUtc)
{
    public bool Contains(DateTimeOffset instant) => instant >= FromInclusiveUtc && instant <= ToInclusiveUtc;
}

/// <summary>
/// 一个业务班次在 UTC 时间轴上的窗口，同时保留本地墙钟起止用于展示。
/// 夏令时切换日班次真实时长可能是 11 或 13 小时，但本地起止墙钟不变。
/// </summary>
public sealed record BusinessShiftWindow(
    string TimeZoneId,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    DateTime StartLocal,
    DateTime EndLocal)
{
    public bool Contains(DateTimeOffset instant) => instant >= StartUtc && instant < EndUtc;

    public TimeSpan RealDuration => EndUtc - StartUtc;

    /// <summary>班次编号（按班次起点墙钟），跨年/跨月唯一。</summary>
    public string ShiftCode => $"{StartLocal:yyyyMMdd-HHmm}";

    public string Label
    {
        get
        {
            var last = EndLocal.AddTicks(-1);
            return StartLocal.Date == last.Date
                ? $"{StartLocal:MM-dd HH:mm}–{EndLocal:HH:mm}"
                : $"{StartLocal:MM-dd HH:mm}–{EndLocal:MM-dd HH:mm}";
        }
    }
}

/// <summary>
/// 业务时区上的时间规则：
/// - 持久化与领域事件统一 UTC；
/// - 页面显示与查询条件必须带明确时区；
/// - 班次、日/月库边界按业务时区墙钟计算后再换算成 UTC；
/// - 显式处理跨午夜、夏令时跳过（无效本地时间）与回拨（重复本地时间）。
/// </summary>
public sealed class BusinessTimeZone
{
    private BusinessTimeZone(TimeZoneInfo timeZone)
    {
        TimeZone = timeZone ?? throw new ArgumentNullException(nameof(timeZone));
    }

    public TimeZoneInfo TimeZone { get; }

    public string Id => TimeZone.Id;

    public static BusinessTimeZone Local { get; } = new(TimeZoneInfo.Local);

    private static readonly Dictionary<string, string> WindowsToIanaIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["China Standard Time"] = "Asia/Shanghai",
        ["Taipei Standard Time"] = "Asia/Taipei",
        ["Tokyo Standard Time"] = "Asia/Tokyo",
        ["Korea Standard Time"] = "Asia/Seoul",
        ["Singapore Standard Time"] = "Asia/Singapore",
        ["India Standard Time"] = "Asia/Kolkata",
        ["GMT Standard Time"] = "Europe/London",
        ["W. Europe Standard Time"] = "Europe/Berlin",
        ["Eastern Standard Time"] = "America/New_York",
        ["Central Standard Time"] = "America/Chicago",
        ["Mountain Standard Time"] = "America/Denver",
        ["Pacific Standard Time"] = "America/Los_Angeles",
        ["UTC"] = "UTC"
    };

    public static BusinessTimeZone From(TimeZoneInfo timeZone) => new(timeZone);

    /// <summary>
    /// 解析固定业务时区：配置为空时继承旧安装环境（宿主本地时区）。
    /// Windows 旧时区 ID 在 Linux 上按 IANA 别名回落，保证迁移前后同一产线口径一致。
    /// </summary>
    public static BusinessTimeZone Resolve(string? configuredTimeZoneId, BusinessTimeZone? legacyFallback = null)
    {
        if (string.IsNullOrWhiteSpace(configuredTimeZoneId))
        {
            return legacyFallback ?? Local;
        }

        return TryFromId(configuredTimeZoneId, out var zone) ? zone : legacyFallback ?? Local;
    }

    public static bool TryFromId(string? timeZoneId, out BusinessTimeZone zone)
    {
        zone = null!;
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return false;
        }

        var raw = timeZoneId.Trim();
        foreach (var candidate in CandidateIds(raw))
        {
            if (TimeZoneInfo.TryFindSystemTimeZoneById(candidate, out var info))
            {
                zone = new BusinessTimeZone(info);
                return true;
            }
        }

        return false;
    }

    public static bool IsValidId(string? timeZoneId) => TryFromId(timeZoneId, out _);

    public static BusinessTimeZone FromId(string timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            throw new ArgumentException("业务时区 ID 不能为空", nameof(timeZoneId));
        }

        if (TryFromId(timeZoneId, out var zone))
        {
            return zone;
        }

        throw new ArgumentException($"找不到业务时区「{timeZoneId}」", nameof(timeZoneId));
    }

    private static IEnumerable<string> CandidateIds(string id)
    {
        yield return id;
        if (WindowsToIanaIds.TryGetValue(id, out var iana) && !string.Equals(iana, id, StringComparison.OrdinalIgnoreCase))
        {
            yield return iana;
        }

        foreach (var pair in WindowsToIanaIds)
        {
            if (string.Equals(pair.Value, id, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(pair.Key, id, StringComparison.OrdinalIgnoreCase))
            {
                yield return pair.Key;
            }
        }
    }

    /// <summary>某 UTC 瞬间在业务时区的夏令时状态、偏移量与相对标准时长的调整分钟数。</summary>
    public BusinessDstInfo DstInfoAt(DateTimeOffset instant)
    {
        var utc = instant.ToUniversalTime();
        var offset = TimeZone.GetUtcOffset(utc);
        var isDaylight = TimeZone.IsDaylightSavingTime(utc);
        var adjustment = (int)Math.Round((offset - TimeZone.BaseUtcOffset).TotalMinutes);
        return new BusinessDstInfo(isDaylight, (int)offset.TotalMinutes, adjustment);
    }

    /// <summary>班次编号：按业务时区墙钟的班次起点（yyyyMMdd-HHmm），跨年/跨月不重号。</summary>
    public string ShiftCodeFor(DateTimeOffset instant, int startHour, int lengthHours)
    {
        var shift = ShiftContaining(instant, startHour, lengthHours);
        return $"{shift.StartLocal:yyyyMMdd-HHmm}";
    }

    /// <summary>由 UTC 瞬间生成完整业务时间戳。</summary>
    public BusinessTimeStamp StampFromUtc(
        DateTimeOffset instant,
        int startHour,
        int lengthHours,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        var utc = instant.ToUniversalTime();
        var local = ToLocal(utc);
        var dst = DstInfoAt(utc);
        return new BusinessTimeStamp(
            utc,
            local,
            ShiftCodeFor(utc, startHour, lengthHours),
            Id,
            dst.UtcOffsetMinutes,
            dst.AdjustmentMinutes,
            dst.IsDaylightSaving);
    }

    /// <summary>
    /// 由系统时钟值生成完整业务时间戳：Local/Utc 按绝对时刻换算，避免宿主时区改变后同一时刻落入不同班次；
    /// Unspecified（测试或 PLC 无时区墙钟）按业务时区本地墙钟解释。
    /// </summary>
    public BusinessTimeStamp StampFromClock(
        DateTime clockTime,
        int startHour,
        int lengthHours,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        var instant = ToInstant(clockTime, resolution);
        return StampFromUtc(instant, startHour, lengthHours, resolution);
    }

    /// <summary>把系统时钟值换算成绝对时刻；Unspecified 按业务时区墙钟解释。</summary>
    public DateTimeOffset ToInstant(
        DateTime clockTime,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
        => clockTime.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(clockTime, TimeSpan.Zero),
            DateTimeKind.Local => new DateTimeOffset(clockTime).ToUniversalTime(),
            _ => ToUtc(clockTime, resolution, rejectInvalidTime: false)
        };

    /// <summary>会话归档月：按首站触发绝对时刻在业务时区所在月定义。</summary>
    public string ArchiveMonthFor(DateTimeOffset triggerInstant) => MonthKey(triggerInstant);

    /// <summary>完工班次：按末站完工绝对时刻在业务时区所在班次定义。</summary>
    public string CompletionShiftFor(
        DateTimeOffset completeInstant,
        int startHour,
        int lengthHours,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
        => ShiftCodeFor(completeInstant, startHour, lengthHours);

    /// <summary>同时定义会话归档月、记录触发时刻与完工班次，保留各自原偏移。</summary>
    public BusinessRecordTimeParts RecordTimeParts(
        DateTimeOffset triggerInstant,
        DateTimeOffset completeInstant,
        int startHour,
        int lengthHours,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        var trigger = StampFromUtc(triggerInstant, startHour, lengthHours, resolution);
        var complete = StampFromUtc(completeInstant, startHour, lengthHours, resolution);
        return new BusinessRecordTimeParts(
            ArchiveMonthKey: MonthKey(trigger.Utc),
            TriggerTimeUtc: trigger.UtcDateTime,
            TriggerLocalTime: trigger.Local,
            TriggerOffsetMinutes: trigger.UtcOffsetMinutes,
            TriggerShiftCode: trigger.ShiftCode,
            CompleteTimeUtc: complete.UtcDateTime,
            CompleteLocalTime: complete.Local,
            CompleteOffsetMinutes: complete.UtcOffsetMinutes,
            CompletionShiftCode: complete.ShiftCode);
    }

    /// <summary>
    /// 由业务时区本地墙钟生成完整业务时间戳。
    /// 夏令时跳过区间按“向后找到第一个有效本地时刻”收敛，避免采集因时钟跳变直接失败。
    /// </summary>
    public BusinessTimeStamp StampFromLocal(
        DateTime localWallTime,
        int startHour,
        int lengthHours,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        var wall = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
        var utc = ToUtc(wall, resolution, rejectInvalidTime: false);
        return StampFromUtc(utc, startHour, lengthHours, resolution);
    }

    /// <summary>本地墙钟时间 → UTC。无效时间（夏令时跳过）默认拒绝；ambiguous 按策略选择。</summary>
    public DateTimeOffset ToUtc(
        DateTime localWallTime,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier,
        bool rejectInvalidTime = true)
    {
        var wall = DateTime.SpecifyKind(localWallTime, DateTimeKind.Unspecified);
        if (TimeZone.IsInvalidTime(wall))
        {
            if (rejectInvalidTime)
            {
                throw new ArgumentException(
                    $"本地时间 {wall:yyyy-MM-dd HH:mm:ss} 处于时区 {Id} 的夏令时跳过区间，无法直接换算为 UTC。",
                    nameof(localWallTime));
            }

            return FindFirstValidInstant(wall);
        }

        if (TimeZone.IsAmbiguousTime(wall))
        {
            var offsets = TimeZone.GetAmbiguousTimeOffsets(wall);
            var offset = resolution == AmbiguousTimeResolution.Earlier
                ? offsets.Max()
                : offsets.Min();
            return new DateTimeOffset(wall, offset).ToUniversalTime();
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wall, TimeZone), TimeSpan.Zero);
    }

    /// <summary>UTC 时间 → 业务时区本地时间（Kind=Unspecified，表示业务墙钟）。</summary>
    public DateTime ToLocal(DateTimeOffset instant)
        => DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, TimeZone).DateTime, DateTimeKind.Unspecified);

    public DateTimeOffset ToBusiness(DateTimeOffset instant)
        => TimeZoneInfo.ConvertTime(instant, TimeZone);

    /// <summary>将持久化 UTC 时刻按业务时区实时换算为带来源标识的展示时间。</summary>
    public DisplayTime ToDisplay(DateTimeOffset instant, TimeSource originSource = TimeSource.ServerUtc)
    {
        var utc = instant.ToUniversalTime();
        var business = TimeZoneInfo.ConvertTime(utc, TimeZone);
        var local = DateTime.SpecifyKind(business.DateTime, DateTimeKind.Unspecified);
        var dst = DstInfoAt(utc);
        return new DisplayTime(
            local,
            business,
            Id,
            dst.UtcOffsetMinutes,
            dst.AdjustmentMinutes,
            dst.IsDaylightSaving,
            originSource,
            TimeSource.DisplayLocal);
    }

    /// <summary>将持久化 UTC DateTime 按业务时区实时换算为带来源标识的展示时间。</summary>
    public DisplayTime ToDisplay(DateTime utcDateTime, TimeSource originSource = TimeSource.ServerUtc)
    {
        var utc = utcDateTime.Kind switch
        {
            DateTimeKind.Utc => new DateTimeOffset(utcDateTime, TimeSpan.Zero),
            DateTimeKind.Local => new DateTimeOffset(utcDateTime).ToUniversalTime(),
            _ => new DateTimeOffset(DateTime.SpecifyKind(utcDateTime, DateTimeKind.Utc), TimeSpan.Zero)
        };
        return ToDisplay(utc, originSource);
    }

    /// <summary>UTC 瞬间所在的月库键（业务时区口径）。</summary>
    public string MonthKey(DateTimeOffset instant)
        => ToLocal(instant).ToString("yyyyMM", CultureInfo.InvariantCulture);

    /// <summary>本地日期所在的月库键。</summary>
    public static string MonthKey(DateTime localDate)
        => localDate.ToString("yyyyMM", CultureInfo.InvariantCulture);

    /// <summary>月库键 [yyyyMM, yyyyMM] 对应的 UTC 区间：起始含、结束不含。</summary>
    public UtcTimeWindow MonthBounds(string monthKey)
    {
        if (!TryParseMonthKey(monthKey, out var year, out var month))
        {
            throw new ArgumentException($"月库键「{monthKey}」必须是 yyyyMM 格式", nameof(monthKey));
        }

        var startLocal = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var endLocal = startLocal.AddMonths(1);
        return new UtcTimeWindow(ToBoundaryUtc(startLocal), ToBoundaryUtc(endLocal));
    }

    /// <summary>本地日期对应的 UTC 区间：起始含、结束不含。</summary>
    public UtcTimeWindow DayBounds(DateOnly localDate)
    {
        var startLocal = localDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var endLocal = startLocal.AddDays(1);
        return new UtcTimeWindow(ToBoundaryUtc(startLocal), ToBoundaryUtc(endLocal));
    }

    /// <summary>
    /// 把包含 <paramref name="instant"/> 的班次换算成 UTC 窗口。
    /// 班次按业务时区墙钟定义（整点开始，时长 8/12/24），跨午夜与夏令时均保持不变。
    /// </summary>
    public BusinessShiftWindow ShiftContaining(
        DateTimeOffset instant,
        int startHour,
        int lengthHours,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        if (startHour is < 0 or > 23)
        {
            throw new ArgumentOutOfRangeException(nameof(startHour), "班次起点必须在 0–23 之间");
        }

        if (lengthHours is not (8 or 12 or 24))
        {
            throw new ArgumentOutOfRangeException(nameof(lengthHours), "班次时长只能是 8、12 或 24 小时");
        }

        var localWall = ToLocal(instant);
        var localWindow = ShiftWindow.Containing(localWall, startHour, lengthHours);
        var startUtc = ToUtcForShiftBoundary(localWindow.Start, resolution);
        var endUtc = ToUtcForShiftBoundary(localWindow.End, resolution);
        return new BusinessShiftWindow(Id, startUtc, endUtc, localWindow.Start, localWindow.End);
    }

    /// <summary>按明确的业务时区把本地起止时刻（都含）换算成 UTC 查询范围。</summary>
    public UtcQueryRange ToUtcQueryRange(
        DateTime localFromInclusive,
        DateTime localToInclusive,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
        => new(
            ToUtc(localFromInclusive, resolution),
            ToUtc(localToInclusive, resolution));

    /// <summary>按业务时区的本地日期区间（都含）换算成 UTC 查询范围：开始取当日 00:00，结束取末日 23:59:59.9999999。</summary>
    public UtcQueryRange DateRangeToUtcQuery(
        DateOnly fromDate,
        DateOnly toDate,
        AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        if (toDate < fromDate)
        {
            throw new ArgumentException("结束日期不能早于开始日期", nameof(toDate));
        }

        var start = fromDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var end = toDate.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Unspecified);
        return new UtcQueryRange(
            ToBoundaryUtc(start, resolution),
            ToUtc(end, resolution));
    }

    public static bool TryParseMonthKey(string? monthKey, out int year, out int month)
    {
        year = 0;
        month = 0;
        if (monthKey is not { Length: 6 } || !monthKey.All(char.IsAsciiDigit))
        {
            return false;
        }

        year = int.Parse(monthKey.AsSpan(0, 4), CultureInfo.InvariantCulture);
        month = int.Parse(monthKey.AsSpan(4, 2), CultureInfo.InvariantCulture);
        return year is >= 1900 and <= 9999 && month is >= 1 and <= 12;
    }

    private DateTimeOffset ToBoundaryUtc(DateTime localWall, AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        if (TimeZone.IsInvalidTime(localWall))
        {
            return FindFirstValidInstant(localWall, resolution);
        }

        return ToUtc(localWall, resolution);
    }

    private DateTimeOffset ToUtcForShiftBoundary(DateTime localWall, AmbiguousTimeResolution resolution)
    {
        if (TimeZone.IsInvalidTime(localWall))
        {
            return FindFirstValidInstant(localWall, resolution);
        }

        // 班次边界按本地墙钟定义；重复小时内边界取"较早"或"较晚"由调用方明确决定。
        return ToUtc(localWall, resolution);
    }

    /// <summary>夏令时跳过区间没有该本地墙钟；按分钟向前找到第一个有效时刻（跳变通常整小时）。</summary>
    private DateTimeOffset FindFirstValidInstant(DateTime invalidWall, AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        for (var minutes = 1; minutes <= 24 * 60; minutes++)
        {
            var probe = invalidWall.AddMinutes(minutes);
            if (!TimeZone.IsInvalidTime(probe))
            {
                return ToUtc(probe, resolution);
            }
        }

        throw new InvalidOperationException($"时区 {Id} 的无效时间 {invalidWall:O} 无法解析");
    }
}

/// <summary>
/// PLC 本地时钟没有时区：把它当作业务时区墙钟挂到 UTC 时间轴，并用服务器时钟检测偏差。
/// </summary>
public readonly record struct PlcWallClock(DateTime WallTime)
{
    public DateTimeOffset ToUtc(BusinessTimeZone businessTimeZone, AmbiguousTimeResolution resolution = AmbiguousTimeResolution.Earlier)
    {
        ArgumentNullException.ThrowIfNull(businessTimeZone);
        return businessTimeZone.ToUtc(WallTime, resolution);
    }

    /// <summary>PLC 时间（按业务时区解释）与服务器 UTC 时间的有符号偏差。</summary>
    public static TimeSpan Drift(DateTime plcWallTime, DateTimeOffset serverUtc, BusinessTimeZone businessTimeZone)
        => businessTimeZone.ToUtc(plcWallTime) - serverUtc;

    public static bool ExceedsTolerance(TimeSpan drift, TimeSpan tolerance)
        => drift.Duration() > tolerance;
}
