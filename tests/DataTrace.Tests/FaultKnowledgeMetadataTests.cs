using DataTrace.Application.Diagnostics;
using DataTrace.Globalization;

namespace DataTrace.Tests;

public sealed class FaultKnowledgeMetadataTests
{
    [Fact]
    public void Page_help_route_exposes_topics_complete_guide_and_title_mapping()
    {
        Assert.Equal(PageTitles.FaultKnowledge, PageTitles.ByRoute("diagnostics/fault-knowledge"));
        Assert.Contains("设备故障", PageDescriptions.FaultKnowledge);
        var topics = HelpTexts.ForPage("diagnostics/fault-knowledge");
        Assert.Equal(3, topics.Count);
        Assert.Contains(topics, topic => topic.Title == "排查次序");
        Assert.Contains(topics, topic => topic.Title == "异常证据");
        Assert.Contains(topics, topic => topic.Title == "复核关闭");
        var guide = HelpTexts.GuideForPage("diagnostics/fault-knowledge");
        Assert.True(guide.Count >= 4);
        Assert.True(guide.Sum(section => section.Title.Length + section.Paragraphs.Sum(paragraph => paragraph.Length)) >= 500);
        Assert.All(guide, section => Assert.All(section.Paragraphs, paragraph => Assert.False(string.IsNullOrWhiteSpace(paragraph))));
    }

    [Fact]
    public void Labels_format_duration_and_plc_brands()
    {
        Assert.Equal("0 分钟", FaultKnowledgeLabels.FormatDuration(0));
        Assert.Equal("45 分钟", FaultKnowledgeLabels.FormatDuration(45));
        Assert.Equal("2 小时", FaultKnowledgeLabels.FormatDuration(120));
        Assert.Equal("2 小时 5 分钟", FaultKnowledgeLabels.FormatDuration(125));
        Assert.Contains("三菱 MC 3E", FaultKnowledgeLabels.PlcBrandOptions);
        Assert.Equal("西门子 S7", FaultKnowledgeLabels.PlcBrandName(DataTrace.Domain.Enums.PlcBrand.SiemensS7));
    }

    [Fact]
    public void Matcher_scores_structured_and_text_fields_returns_reasons_total_and_respects_exclusion()
    {
        var strong = Case(1, "上料工站伺服报警 定位偏差超限", "ST-01", "三菱 MC 3E", "E-ALM-204", "同步带松动", 10, "上料工站",
            updatedAt: new DateTime(2026, 12, 22, 10, 5, 0));
        var second = Case(2, "上料工站伺服报警 定位偏差超限", "ST-01", "三菱 MC 3E", "E-ALM-204", "同步带松动", 11, "上料工站");
        var third = Case(3, "上料工站伺服报警 定位偏差超限", "ST-01", "三菱 MC 3E", "E-ALM-204", "同步带松动", 12, "上料工站");
        var fourth = Case(4, "上料工站伺服报警 定位偏差超限", "ST-01", "三菱 MC 3E", "E-ALM-204", "同步带松动", 13, "上料工站");
        var unrelated = Case(5, "烘箱温度采集波动", "ST-09", "西门子 S7", "E-TEMP-01", "热电偶老化", 14, "烘箱");

        var result = FaultKnowledgeMatcher.Match(new FaultKnowledgeMatchRequest
        {
            Symptom = "上料工站伺服报警 定位偏差超限",
            StationCode = "ST-01",
            PlcBrand = "三菱 MC 3E",
            AlarmCode = "E-ALM-204",
            EquipmentName = "上料工站",
            RootCause = "同步带松动",
            Take = 2
        }, [strong, second, third, fourth, unrelated]);

        Assert.Equal(4, result.TotalSimilarCases);
        Assert.Equal(2, result.Matches.Count);
        Assert.Equal(strong.Id, result.MostSimilar!.Case.Id);
        Assert.True(result.MostSimilar.SimilarityScore >= 0.20);
        Assert.Contains(result.MostSimilar.MatchReasons, reason => reason.Contains("同工站"));
        Assert.Contains(result.MostSimilar.MatchReasons, reason => reason.Contains("同报警代码"));
        Assert.Contains(result.MostSimilar.MatchReasons, reason => reason.Contains("同 PLC 品牌"));
        Assert.DoesNotContain(result.Matches, match => match.Case.Id == 5);

        var excluded = FaultKnowledgeMatcher.Match(new FaultKnowledgeMatchRequest
        {
            Symptom = "上料工站伺服报警 定位偏差超限",
            StationCode = "ST-01",
            AlarmCode = "E-ALM-204",
            ExcludeCaseId = strong.Id,
            Take = 5
        }, [strong, second, third, fourth]);
        Assert.Equal(3, excluded.TotalSimilarCases);
        Assert.DoesNotContain(excluded.Matches, match => match.Case.Id == strong.Id);

        var none = FaultKnowledgeMatcher.Match(new FaultKnowledgeMatchRequest
        {
            Symptom = "完全不同的包装膜张力异常",
            StationCode = "ST-77",
            AlarmCode = "E-PACK-99",
            PlcBrand = "欧姆龙 FINS"
        }, [strong, unrelated]);
        Assert.Equal(0, none.TotalSimilarCases);
        Assert.Null(none.MostSimilar);
    }

    private static FaultKnowledgeCaseDetail Case(
        long id,
        string symptom,
        string stationCode,
        string brand,
        string alarmCode,
        string rootCause,
        int duration,
        string equipment,
        DateTime? updatedAt = null)
        => new(
            id,
            $"FK-20261222-{id:D6}",
            symptom,
            equipment,
            10,
            stationCode,
            brand,
            alarmCode,
            "现场记录",
            rootCause,
            "张紧同步带并复紧",
            duration,
            "连续 50 件合格",
            "",
            new DateTime(2026, 12, 22, 8, 0, 0),
            null,
            null,
            null,
            [],
            true,
            "engineer1",
            updatedAt ?? new DateTime(2026, 12, 22, 10, 0, 0),
            "engineer1",
            updatedAt ?? new DateTime(2026, 12, 22, 10, 0, 0));
}
