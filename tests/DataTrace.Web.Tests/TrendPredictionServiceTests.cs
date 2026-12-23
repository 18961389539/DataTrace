using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class TrendPredictionServiceTests
{
    private static readonly DateTime T0 = new(2027, 1, 10, 8, 0, 0, DateTimeKind.Local);

    [Fact]
    public async Task Service_scans_enabled_measurement_tags_and_summarizes_prediction_and_backtest_state()
    {
        var config = CreateConfig(includeRecipeOverride: false);
        var pressure = HourlyPoints(15.2, 15.8, 16.4, 17.1, 17.8);
        var torque = HourlyPoints(25.0, 25.1, 24.9, 25.0, 25.05);
        var analytics = new Mock<IRuntimeAnalytics>();
        analytics.Setup(item => item.QueryTagTrendAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime _, DateTime _, int tagId, string? _, int _, CancellationToken _) =>
                tagId == 1 ? pressure : torque);
        var service = new TrendPredictionService(config, analytics.Object, new TrendPredictionOptions());

        var report = await service.AnalyzeAsync(new TrendPredictionRequest
        {
            From = T0.AddHours(-1),
            To = T0.AddHours(6),
            BucketMinutes = 60
        });

        Assert.Equal(2, report.ScannedTagCount);
        Assert.Equal(2, report.TagsWithDataCount);
        Assert.Equal(1, report.WarningCount);
        Assert.Equal(0, report.CriticalCount);
        var warning = Assert.Single(report.Warnings);
        Assert.Equal(1, warning.TagId);
        Assert.Equal("压装压力", warning.TagName);
        Assert.Equal("ST020", warning.StationCode);
        Assert.Equal(TrendAlertLevel.Warning, warning.AlertLevel);
        Assert.Equal(0.65, warning.Forecast.SlopePerHour, 2);
        Assert.InRange(warning.Forecast.HoursToLimit!.Value, 3.3, 3.6);
        Assert.Contains("ST020 压装工位 压装压力", warning.AlertMessage);
        Assert.Contains("预计约 3.4 小时后接近规格上限 20 kN", warning.AlertMessage);
        Assert.Contains("工装磨损", warning.AlertMessage);
        Assert.False(warning.Backtest.Evaluated);
        Assert.Contains("历史桶数不足", warning.Backtest.Note);

        var normal = report.Tags.Single(item => item.TagId == 2);
        Assert.Equal("拧紧扭矩", normal.TagName);
        Assert.Equal(TrendAlertLevel.None, normal.AlertLevel);
        Assert.Equal("N·m", normal.Unit);
        Assert.Contains("未发现显著趋势预警", normal.AlertMessage);
        Assert.Contains("发现 1 个预警点位", report.Summary);
        Assert.Contains("ST020 压装压力", report.Summary);
        Assert.Contains("预计约 3.4 小时后接近规格上限", report.Summary);
        Assert.False(report.Backtest.Evaluated);
        Assert.DoesNotContain(report.Tags, item => item.TagId == 3 || item.TagId == 4);

        analytics.Verify(item => item.QueryTagTrendAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<string?>(),
            TrendPredictionService.MaxRawSamplesPerTag + 1, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Service_filters_by_tag_station_recipe_and_aggregates_backtest_false_alarm_rate_and_lead_time()
    {
        var config = CreateConfig(includeRecipeOverride: false);
        var values = new[]
        {
            10.0, 10.1, 9.9, 10.0, 10.1, 9.9, 10.0, 10.0,
            12.0, 12.1, 12.0, 10.0, 10.0, 10.1, 9.9,
            13.0, 15.0, 17.0, 19.0, 21.0
        };
        var points = HourlyPoints(values);
        string? capturedRecipe = null;
        var analytics = new Mock<IRuntimeAnalytics>();
        analytics.Setup(item => item.QueryTagTrendAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<DateTime, DateTime, int, string?, int, CancellationToken>((_, _, _, recipe, _, _) => capturedRecipe = recipe)
            .ReturnsAsync(points);
        var service = new TrendPredictionService(config, analytics.Object, new TrendPredictionOptions
        {
            AnalysisWindowBuckets = 16,
            BacktestMinTrainBuckets = 8,
            BacktestHorizonBuckets = 4
        }, new FixedClock(T0.AddHours(20)));

        var report = await service.AnalyzeAsync(new TrendPredictionRequest
        {
            From = T0,
            To = T0.AddHours(20),
            TagId = 1,
            StationCode = "ST020",
            RecipeCode = "A01",
            BucketMinutes = 60
        });

        Assert.Equal("A01", capturedRecipe);
        Assert.Equal(1, report.ScannedTagCount);
        Assert.Equal(1, report.TagsWithDataCount);
        Assert.Equal(T0.AddHours(20), report.GeneratedAt);
        var result = Assert.Single(report.Tags);
        Assert.Equal(20, result.Buckets.Count);
        Assert.True(report.Backtest.Evaluated);
        Assert.Equal(1, report.Backtest.TrueAlarms);
        Assert.True(report.Backtest.FalseAlarms > 0);
        Assert.Equal(4.0, report.Backtest.AverageLeadTimeHours!.Value, 6);
        Assert.Equal(report.Backtest.FalseAlarms / (double)report.Backtest.WarningCount, report.Backtest.FalseAlarmRate!.Value, 6);
        Assert.Contains("历史回测", report.Summary);
        Assert.Contains("误报率", report.Summary);
        Assert.Contains("平均提前 4.0 小时", report.Summary);
        Assert.Equal(9, result.Backtest.Events.Count);
        Assert.Equal(9, result.Backtest.EvaluatedOrigins);
    }

    [Fact]
    public async Task Service_applies_recipe_limit_override_when_record_has_no_limit_snapshot()
    {
        var config = CreateConfig(includeRecipeOverride: true);
        var analytics = new Mock<IRuntimeAnalytics>();
        analytics.Setup(item => item.QueryTagTrendAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HourlyPoints(15.2, 15.8, 16.4, 17.1, 17.8));
        var service = new TrendPredictionService(config, analytics.Object);

        var report = await service.AnalyzeAsync(new TrendPredictionRequest
        {
            From = T0.AddHours(-1),
            To = T0.AddHours(6),
            TagId = 1,
            RecipeCode = "A01"
        });

        var result = Assert.Single(report.Tags);
        Assert.Equal(21d, result.UpperLimit!.Value);
        Assert.Equal(1d, result.LowerLimit!.Value);
        Assert.Equal(21d, result.Forecast.LimitValue!.Value);
        Assert.InRange(result.Forecast.HoursToLimit!.Value, 4.8, 5.1);
        Assert.False(result.Forecast.Triggered);
        Assert.Equal(5, result.Buckets.Count);
    }

    [Fact]
    public async Task Service_returns_clear_notes_when_tag_or_station_is_missing_or_request_invalid()
    {
        var config = CreateConfig(includeRecipeOverride: false);
        var analytics = new Mock<IRuntimeAnalytics>();
        var service = new TrendPredictionService(config, analytics.Object);

        var missingTag = await service.AnalyzeAsync(new TrendPredictionRequest
        {
            From = T0,
            To = T0.AddHours(2),
            TagId = 999
        });
        Assert.Equal(0, missingTag.ScannedTagCount);
        Assert.Empty(missingTag.Tags);
        Assert.Contains("#999", missingTag.Summary);
        Assert.Contains("不存在", missingTag.Notes[0]);

        var missingStation = await service.AnalyzeAsync(new TrendPredictionRequest
        {
            From = T0,
            To = T0.AddHours(2),
            StationCode = "ST999"
        });
        Assert.Equal(0, missingStation.ScannedTagCount);
        Assert.Contains("没有启用的质量测量点位", missingStation.Notes[0]);

        await Assert.ThrowsAsync<ArgumentException>(() => service.AnalyzeAsync(new TrendPredictionRequest
        {
            From = T0,
            To = T0
        }));
        analytics.Verify(item => item.QueryTagTrendAsync(
            It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static FakeConfigRepository CreateConfig(bool includeRecipeOverride)
    {
        var config = new FakeConfigRepository
        {
            Snapshot = new AppConfigurationSnapshot
            {
                Stations =
                [
                    new Station
                    {
                        Id = 20,
                        Code = "ST020",
                        Name = "压装工位",
                        Sequence = 1,
                        Enabled = true,
                        Tags =
                        [
                            new TagDefinition
                            {
                                Id = 1, StationId = 20, Name = "压装压力", Unit = "kN",
                                Purpose = TagPurpose.QualityMeasurement, LowerLimit = 0, UpperLimit = 20, Enabled = true
                            },
                            new TagDefinition
                            {
                                Id = 2, StationId = 20, Name = "拧紧扭矩", Unit = "N·m",
                                Purpose = TagPurpose.QualityMeasurement, LowerLimit = 10, UpperLimit = 50, Enabled = true
                            },
                            new TagDefinition
                            {
                                Id = 3, StationId = 20, Name = "停用点位", Unit = "kN",
                                Purpose = TagPurpose.QualityMeasurement, UpperLimit = 20, Enabled = false
                            },
                            new TagDefinition
                            {
                                Id = 4, StationId = 20, Name = "状态字", Unit = "",
                                Purpose = TagPurpose.Diagnostic, UpperLimit = 1, Enabled = true
                            }
                        ]
                    }
                ],
                Recipes =
                [
                    new Recipe
                    {
                        Id = 10, Code = "A01", Name = "电机控制器", Enabled = true,
                        Limits = includeRecipeOverride
                            ? [new RecipeLimit { Id = 1, RecipeId = 10, TagId = 1, LowerLimit = 1, UpperLimit = 21 }]
                            : []
                    }
                ]
            }
        };
        return config;
    }

    private static List<TagTrendPoint> HourlyPoints(params double[] values)
        => values.Select((value, index) => new TagTrendPoint
        {
            Time = T0.AddHours(index),
            Value = value,
            PurposeSnapshot = TagPurpose.QualityMeasurement
        }).ToList();

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(now, DateTimeKind.Utc));
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
