using DataTrace.Application.Alarms;
using DataTrace.Web.Components.Shared;
using DataTrace.Contracts;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Presentation;
using DataTrace.Security;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Web.Tests;

public class LineAlarmBarTests : WebTestBase
{
    [Fact]
    public void Summary_is_compact_separates_recovered_alarms_and_keeps_controls()
    {
        var board = new LineAlarmBoard();
        board.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("ng:1", LineAlarmKind.ConsecutiveNg, "工站 OP20 连续 3 件质量不合格。"),
            new LineAlarm("fault:2", LineAlarmKind.StationFault, "工站 OP30 采集故障：PLC 无响应。（已恢复，仍待接手）")
        ]));
        Context.Services.AddSingleton<ILineAlarmBoard>(board);

        var cut = Context.Render<LineAlarmBar>();

        var summary = cut.Find("[role=status]");
        Assert.Contains("当前异常 1", summary.TextContent);
        Assert.Contains("已恢复待确认 1", summary.TextContent);
        Assert.True(cut.Find("#dt-alarm-details").HasAttribute("hidden"));
        Assert.Empty(cut.FindAll("[role=alert]"));
        Assert.NotNull(cut.Find("a[href='/alarms']"));

        ClickButton(cut, "静音");

        Assert.Contains("声音已静音", cut.Find("[role=status]").TextContent);
        Assert.Contains("重新响铃", cut.Markup);

        ClickButton(cut, "展开详情");
        Assert.False(cut.Find("#dt-alarm-details").HasAttribute("hidden"));
        Assert.Contains("当前仍在发生（1）", cut.Find("#dt-alarm-details").TextContent);
        Assert.Contains("已恢复，待接手（1）", cut.Find("#dt-alarm-details").TextContent);
        Assert.Contains("工站 OP30 采集故障：PLC 无响应。", cut.Find("#dt-alarm-details").TextContent);
        Assert.Contains("工站 #1", cut.Find("#dt-alarm-details").TextContent);
        Assert.Contains("工站 #2", cut.Find("#dt-alarm-details").TextContent);
        Assert.DoesNotContain("已恢复，仍待接手", cut.Find("#dt-alarm-details").TextContent);
    }

    [Fact]
    public void Expanded_details_mark_line_wide_alarms_and_station_scope()
    {
        var board = new LineAlarmBoard();
        board.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("heartbeat", LineAlarmKind.HeartbeatStale, "采集心跳已停止。"),
            new LineAlarm("drift:8:1", LineAlarmKind.ProcessDrift, "工站 ST008 点位温度过程漂移"),
            new LineAlarm("collection-age:ST009", LineAlarmKind.CollectionOverdue, "工站 ST009 采集任务超时")
        ]));
        Context.Services.AddSingleton<ILineAlarmBoard>(board);

        var cut = Context.Render<LineAlarmBar>();
        ClickButton(cut, "展开详情");
        var details = cut.Find("#dt-alarm-details").TextContent;
        Assert.Contains("全线事项", details);
        Assert.Contains("工站 #8", details);
        Assert.Contains("工站 ST009", details);
    }

    [Fact]
    public void Only_current_collection_blockers_are_announced_assertively()
    {
        var board = new LineAlarmBoard();
        board.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("heartbeat", LineAlarmKind.HeartbeatStale, "采集心跳已停止。"),
            new LineAlarm("fault:1", LineAlarmKind.StationFault, "工站 OP20 采集故障：PLC 无响应。"),
            new LineAlarm("ng:2", LineAlarmKind.ConsecutiveNg, "工站 OP30 连续 3 件质量不合格。"),
            new LineAlarm("collection:3", LineAlarmKind.CollectionOverdue, "工站 OP40 采集任务超时。（已恢复，仍待接手）")
        ]));
        Context.Services.AddSingleton<ILineAlarmBoard>(board);

        var cut = Context.Render<LineAlarmBar>();

        var alert = Assert.Single(cut.FindAll("[role=alert]"));
        Assert.Equal("assertive", alert.GetAttribute("aria-live"));
        Assert.Contains("采集心跳已停止", alert.TextContent);
        Assert.Contains("工站 OP20 采集故障", alert.TextContent);
        Assert.DoesNotContain("工站 OP30 连续 3 件质量不合格", alert.TextContent);
        Assert.DoesNotContain("工站 OP40 采集任务超时", alert.TextContent);
        Assert.Contains("采集阻断 2", cut.Find("[role=status]").TextContent);
    }

    [Fact]
    public void Expanded_details_show_only_the_most_important_limited_alarms()
    {
        var board = new LineAlarmBoard();
        board.Replace(new LineAlarmSnapshot(
            Enumerable.Range(1, 7)
                .Select(i => new LineAlarm($"ng:{i}", LineAlarmKind.ConsecutiveNg, $"工站 {i} 连续不合格"))
                .ToList()));
        Context.Services.AddSingleton<ILineAlarmBoard>(board);

        var cut = Context.Render<LineAlarmBar>();

        Assert.Contains("当前异常 7", cut.Find("[role=status]").TextContent);
        ClickButton(cut, "展开详情");

        var details = cut.Find("#dt-alarm-details").TextContent;
        foreach (var alarmNumber in Enumerable.Range(1, 5))
        {
            Assert.Contains($"工站 {alarmNumber} 连续不合格", details);
        }
        Assert.DoesNotContain("工站 6 连续不合格", details);
        Assert.DoesNotContain("工站 7 连续不合格", details);
        Assert.Contains("另有 2 条当前异常", details);
    }

    [Fact]
    public void Most_severe_alarms_are_shown_first_and_bounded()
    {
        var board = new LineAlarmBoard();
        var alarms = Enumerable.Range(1, 5)
            .Select(i => new LineAlarm($"ng:{i}", LineAlarmKind.ConsecutiveNg, $"工站 {i} 连续不合格"))
            .Append(new LineAlarm("heartbeat", LineAlarmKind.HeartbeatStale, "采集心跳已停止。"))
            .Append(new LineAlarm("fault:2", LineAlarmKind.StationFault, "工站 OP20 采集故障：PLC 无响应。"))
            .ToList();
        board.Replace(new LineAlarmSnapshot(alarms));
        Context.Services.AddSingleton<ILineAlarmBoard>(board);

        var cut = Context.Render<LineAlarmBar>();
        ClickButton(cut, "展开详情");

        var details = cut.Find("#dt-alarm-details").TextContent;
        Assert.Contains("采集心跳已停止。", details);
        Assert.Contains("工站 OP20 采集故障：PLC 无响应。", details);
        Assert.Contains("工站 1 连续不合格", details);
        Assert.Contains("工站 2 连续不合格", details);
        Assert.Contains("工站 3 连续不合格", details);
        Assert.DoesNotContain("工站 4 连续不合格", details);
        Assert.DoesNotContain("工站 5 连续不合格", details);
        Assert.Contains("另有 2 条当前异常", details);
    }

    [Fact]
    public void Quiet_board_renders_nothing()
    {
        Context.Services.AddSingleton<ILineAlarmBoard>(new LineAlarmBoard());

        var cut = Context.Render<LineAlarmBar>();

        Assert.Empty(cut.FindAll("button"));
        Assert.DoesNotContain("静音", cut.Markup);
    }
}
