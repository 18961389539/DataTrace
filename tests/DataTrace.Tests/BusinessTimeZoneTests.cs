using DataTrace.Domain.Time;

namespace DataTrace.Tests;

public class BusinessTimeZoneTests
{
    private static readonly BusinessTimeZone NewYorkLike = BusinessTimeZone.From(BuildDstZone());

    private static TimeZoneInfo BuildDstZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2020, 1, 1),
            new DateTime(2030, 12, 31),
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone("Test-DST", TimeSpan.FromHours(-5), "Test DST", "Test STD", "Test DST",
            [rule]);
    }

    [Fact]
    public void Utc_and_business_local_time_round_trip_across_dst()
    {
        var winter = NewYorkLike.ToUtc(new DateTime(2026, 1, 15, 8, 0, 0));
        Assert.Equal(new DateTimeOffset(2026, 1, 15, 13, 0, 0, TimeSpan.Zero), winter);

        var summer = NewYorkLike.ToUtc(new DateTime(2026, 7, 15, 8, 0, 0));
        Assert.Equal(new DateTimeOffset(2026, 7, 15, 12, 0, 0, TimeSpan.Zero), summer);

        Assert.Equal(new DateTime(2026, 7, 15, 8, 0, 0), NewYorkLike.ToLocal(summer));
    }

    [Fact]
    public void Spring_forward_gap_is_rejected_and_fallback_ambiguity_is_explicit()
    {
        // 2026-03-08 02:00 本地时间不存在
        Assert.Throws<ArgumentException>(() => NewYorkLike.ToUtc(new DateTime(2026, 3, 8, 2, 30, 0)));
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 7, 30, 0, TimeSpan.Zero),
            NewYorkLike.ToUtc(new DateTime(2026, 3, 8, 3, 30, 0)));

        // 2026-11-01 01:30 本地时间出现两次
        var earlier = NewYorkLike.ToUtc(new DateTime(2026, 11, 1, 1, 30, 0), AmbiguousTimeResolution.Earlier);
        var later = NewYorkLike.ToUtc(new DateTime(2026, 11, 1, 1, 30, 0), AmbiguousTimeResolution.Later);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), earlier);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 6, 30, 0, TimeSpan.Zero), later);
        Assert.Equal(TimeSpan.FromHours(1), later - earlier);
    }

    [Fact]
    public void Night_shift_crossing_midnight_and_dst_has_real_utc_bounds()
    {
        // 2026-03-08 02:00 春季跳时。夜班 3/7 20:00 → 3/8 08:00 实际只有 11 小时。
        var instant = new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero); // 本地 02:00 EST → 03:00 EDT 附近
        var shift = NewYorkLike.ShiftContaining(instant, 20, 12);

        Assert.Equal(new DateTime(2026, 3, 7, 20, 0, 0), shift.StartLocal);
        Assert.Equal(new DateTime(2026, 3, 8, 8, 0, 0), shift.EndLocal);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 1, 0, 0, TimeSpan.Zero), shift.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 3, 8, 12, 0, 0, TimeSpan.Zero), shift.EndUtc);
        Assert.Equal(TimeSpan.FromHours(11), shift.RealDuration);
        Assert.True(shift.Contains(instant));
        Assert.Equal("03-07 20:00–03-08 08:00", shift.Label);
        Assert.False(shift.Contains(shift.EndUtc));

        // 普通日班次跨午夜：20:00 → 次日 08:00，12 小时
        var normal = NewYorkLike.ShiftContaining(
            new DateTimeOffset(2026, 10, 8, 2, 0, 0, TimeSpan.Zero), 20, 12); // 本地 10/7 22:00 EDT
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero), normal.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero), normal.EndUtc);
        Assert.Equal(TimeSpan.FromHours(12), normal.RealDuration);
    }

    [Fact]
    public void Month_and_day_bounds_are_computed_in_business_timezone_then_converted_to_utc()
    {
        var march = NewYorkLike.MonthBounds("202603");
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 5, 0, 0, TimeSpan.Zero), march.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 4, 1, 4, 0, 0, TimeSpan.Zero), march.EndUtc);
        Assert.True(march.Contains(new DateTimeOffset(2026, 3, 31, 23, 30, 0, TimeSpan.Zero)));

        // UTC 已是 4 月，但业务时区仍是 3 月：月库键按业务时区归属
        Assert.Equal("202603", NewYorkLike.MonthKey(new DateTimeOffset(2026, 4, 1, 3, 30, 0, TimeSpan.Zero)));
        Assert.Equal("202604", NewYorkLike.MonthKey(new DateTimeOffset(2026, 4, 1, 4, 30, 0, TimeSpan.Zero)));

        var day = NewYorkLike.DayBounds(new DateOnly(2026, 7, 15));
        Assert.Equal(new DateTimeOffset(2026, 7, 15, 4, 0, 0, TimeSpan.Zero), day.StartUtc);
        Assert.Equal(new DateTimeOffset(2026, 7, 16, 4, 0, 0, TimeSpan.Zero), day.EndUtc);

        Assert.Throws<ArgumentException>(() => NewYorkLike.MonthBounds("202613"));
        Assert.Throws<ArgumentException>(() => NewYorkLike.MonthBounds("2026-3"));
    }

    [Fact]
    public void Explicit_timezone_query_range_and_plc_wall_clock_drift()
    {
        var range = NewYorkLike.ToUtcQueryRange(
            new DateTime(2026, 10, 8, 8, 0, 0),
            new DateTime(2026, 10, 8, 20, 0, 0));
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero), range.FromInclusiveUtc);
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 0, 0, 0, TimeSpan.Zero), range.ToInclusiveUtc);

        var dateRange = NewYorkLike.DateRangeToUtcQuery(new DateOnly(2026, 10, 8), new DateOnly(2026, 10, 8));
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 4, 0, 0, TimeSpan.Zero), dateRange.FromInclusiveUtc);
        Assert.Equal(new DateTimeOffset(2026, 10, 9, 3, 59, 59, 999, TimeSpan.Zero).AddTicks(9999),
            dateRange.ToInclusiveUtc);

        var plc = new PlcWallClock(new DateTime(2026, 10, 8, 8, 0, 0));
        var expectedUtc = new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(expectedUtc, plc.ToUtc(NewYorkLike));
        var drift = PlcWallClock.Drift(plc.WallTime, expectedUtc.AddSeconds(30), NewYorkLike);
        Assert.Equal(TimeSpan.FromSeconds(-30), drift);
        Assert.False(PlcWallClock.ExceedsTolerance(drift, TimeSpan.FromMinutes(1)));
        Assert.True(PlcWallClock.ExceedsTolerance(drift, TimeSpan.FromSeconds(10)));
    }
}
