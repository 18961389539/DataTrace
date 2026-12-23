using DataTrace.Application.Quality;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;

namespace DataTrace.Tests;

public sealed class ShiftHandoverMetadataTests
{
    [Fact]
    public void Page_help_route_exposes_short_topics_complete_guide_and_title_mapping()
    {
        Assert.Equal(PageTitles.ShiftHandover, PageTitles.ByRoute("quality/shift-handover"));
        var topics = HelpTexts.ForPage("quality/shift-handover");
        Assert.Equal(2, topics.Count);
        Assert.Contains(topics, topic => topic.Title == "班次窗口");
        Assert.Contains(topics, topic => topic.Title == "复核关闭");
        var guide = HelpTexts.GuideForPage("quality/shift-handover");
        Assert.True(guide.Count >= 4);
        Assert.True(guide.Sum(section => section.Title.Length + section.Paragraphs.Sum(paragraph => paragraph.Length)) >= 500);
        Assert.All(guide, section => Assert.All(section.Paragraphs, paragraph => Assert.False(string.IsNullOrWhiteSpace(paragraph))));
    }

    [Fact]
    public void Shift_labels_metrics_and_status_names_are_stable()
    {
        var day = new DateTime(2026, 12, 22, 8, 0, 0);
        var night = new DateTime(2026, 12, 22, 20, 0, 0);
        Assert.Equal("20261222-0800", ShiftHandoverLabels.ShiftCode(day));
        Assert.Equal("2026-12-22 白班", ShiftHandoverLabels.FormatShiftLabel(day, day.AddHours(12)));
        Assert.Equal("2026-12-22 夜班", ShiftHandoverLabels.FormatShiftLabel(night, night.AddHours(12)));
        Assert.Equal("2026-12-22 全天班", ShiftHandoverLabels.FormatShiftLabel(day, day.AddHours(24)));
        Assert.Equal("白班", ShiftHandoverLabels.ShiftName(day, day.AddHours(8)));
        Assert.Equal("夜班", ShiftHandoverLabels.ShiftName(night, night.AddHours(8)));

        var metrics = new ShiftHandoverMetrics(1200, 1168, 1142, 26, 2, 5);
        Assert.Equal(1142d / 1168, metrics.PassRate, 6);
        Assert.Equal(0, new ShiftHandoverMetrics(0, 0, 0, 0, 0, 0).PassRate);
        Assert.Equal("草稿", ShiftHandoverStatus.Draft.Name());
        Assert.Equal("已确认接收", ShiftHandoverStatus.Acknowledged.Name());
        Assert.Equal("延续", ShiftHandoverItemOrigin.CarriedOver.Name());
        Assert.Equal("未完成", ShiftHandoverItemStatus.Open.Name());
        Assert.Equal("已完成", ShiftHandoverItemStatus.Completed.Name());
    }
}
