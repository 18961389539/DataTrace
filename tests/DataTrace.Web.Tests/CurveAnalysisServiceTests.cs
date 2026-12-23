using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Evaluation;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>
/// 曲线分析服务测试：按 OK/NG 分别取数、型号范围传递、曲线文件读取与 XY 序列解析、
/// 缺失文件提示、标准曲线生成和批量重新判定。
/// </summary>
public sealed class CurveAnalysisServiceTests
{
    private static CurveFeaturePoint Point(
        long id,
        string pallet,
        Judgement judgement,
        string path,
        DateTime time,
        string recipe = "R1")
        => new()
        {
            CurveRecordId = id,
            Time = time,
            PalletCode = pallet,
            ActualJudgement = judgement,
            RecipeCode = recipe,
            SeriesName = "压力",
            Role = SeriesRole.Y,
            DurationMs = 1000,
            CurvePointCount = 11,
            CurveFileRelativePath = path,
            CurveFileCrc32 = 0,
            Feature = new CurveFeature()
        };

    private static CurvePayload Payload(string name, float[] y, float[]? x = null)
    {
        var series = new List<CurveSeriesPayload>();
        if (x is not null)
        {
            series.Add(new CurveSeriesPayload { Name = "位移", Role = SeriesRole.X, Values = x });
        }

        series.Add(new CurveSeriesPayload { Name = name, Role = SeriesRole.Y, Values = y });
        return new CurvePayload { PointCount = y.Length, Series = series };
    }

    private static (Mock<IConfigRepository> Config, int CurveId, int StationId) ConfigMock()
    {
        var curve = new CurveDefinition
        {
            Id = 100,
            Code = "CURVE_PRESS",
            Name = "压装力曲线",
            Enabled = true,
            PointCount = 11,
            Series =
            [
                new CurveSeries { Id = 1001, Name = "压力", Role = SeriesRole.Y, Unit = "N" }
            ]
        };
        var station = new Station
        {
            Id = 10,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            Enabled = true,
            Curves = [curve]
        };
        var snapshot = new AppConfigurationSnapshot
        {
            Stations = [station],
            Recipes = [new Recipe { Id = 1, Code = "R1", Name = "型号一", Enabled = true }],
            ActiveRecipe = new Recipe { Id = 1, Code = "R1", Name = "型号一", Enabled = true }
        };
        var config = new Mock<IConfigRepository>();
        config.Setup(x => x.GetSnapshotAsync(It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        return (config, 100, 10);
    }

    [Fact]
    public async Task Analyze_loads_ok_and_ng_samples_reads_xy_payload_and_reports_missing_file_warnings()
    {
        var (config, curveId, _) = ConfigMock();
        var baseTime = new DateTime(2026, 12, 20, 8, 0, 0);
        IReadOnlyList<CurveFeaturePoint> okPoints =
        [
            Point(1, "P-OK1", Judgement.Ok, "ok1.dtcurve", baseTime),
            Point(2, "P-MISSING", Judgement.Ok, "missing.dtcurve", baseTime.AddMinutes(-1))
        ];
        IReadOnlyList<CurveFeaturePoint> ngPoints =
        [
            Point(3, "P-NG-SPIKE", Judgement.Ng, "ng1.dtcurve", baseTime.AddMinutes(-2)),
            Point(4, "P-NG-NORMAL", Judgement.Ng, "ng2.dtcurve", baseTime.AddMinutes(-3))
        ];

        var requestedRecipeCodes = new List<IReadOnlyCollection<string>?>();
        var analytics = new Mock<IRuntimeAnalytics>();
        analytics.Setup(x => x.QueryCurveFeaturesAsync(
                curveId,
                "压力",
                It.IsAny<DateTime>(),
                It.IsAny<DateTime>(),
                It.IsAny<int>(),
                It.IsAny<IReadOnlyCollection<string>?>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Judgement?>()))
            .ReturnsAsync((
                int id,
                string? series,
                DateTime from,
                DateTime to,
                int take,
                IReadOnlyCollection<string>? codes,
                CancellationToken ct,
                Judgement? judgement) =>
            {
                requestedRecipeCodes.Add(codes);
                return judgement == Judgement.Ok ? okPoints : judgement == Judgement.Ng ? ngPoints : [];
            });

        var payloads = new Dictionary<string, CurvePayload>
        {
            ["ok1.dtcurve"] = Payload("压力", [0f, 2f, 4f, 6f, 8f, 10f, 8f, 6f, 4f, 2f, 0f]),
            ["ng1.dtcurve"] = Payload("压力", [0f, 2f, 4f, 6f, 30f, 10f, 8f, 6f, 4f, 2f, 0f]),
            ["ng2.dtcurve"] = Payload(
                "压力",
                [0f, 2f, 4f, 6f, 8f, 10f, 8f, 6f, 4f, 2f, 0f],
                [0f, 2f, 4f, 6f, 8f, 10f, 12f, 14f, 16f, 18f, 20f])
        };
        var curves = new Mock<ICurveFileStore>();
        curves.Setup(x => x.ReadAsync(It.IsAny<string>(), It.IsAny<uint?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, uint? crc, CancellationToken ct) =>
                payloads.TryGetValue(path, out var payload)
                    ? payload
                    : throw new FileNotFoundException("曲线文件不存在", path));

        var service = new CurveAnalysisService(config.Object, analytics.Object, curves.Object);
        var report = await service.AnalyzeAsync(new CurveAnalysisQuery
        {
            CurveDefinitionId = curveId,
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2026, 12, 21),
            OkSampleCount = 10,
            NgSampleCount = 10,
            Options = new CurveAnalysisOptions
            {
                TolerancePercent = 10,
                AutoAlign = false,
                SlidingWindowSigma = 4,
                ClusterCount = 2
            }
        });

        Assert.True(report.HasData);
        Assert.Equal("CURVE_PRESS", report.CurveCode);
        Assert.Equal("压装力曲线", report.CurveName);
        Assert.Equal("ST010", report.StationCode);
        Assert.Equal("压力", report.SeriesName);
        Assert.Equal("N", report.Unit);
        Assert.Equal("R1", report.RecipeCode);
        Assert.Equal(3, report.Samples.Count);
        Assert.Contains(report.Warnings, w => w.Contains("#2", StringComparison.Ordinal) && w.Contains("读取失败", StringComparison.Ordinal));
        Assert.NotNull(report.Standard);
        Assert.Equal(1, report.Standard!.SampleCount);

        var okSample = report.Samples.Single(s => s.CurveRecordId == 1);
        Assert.Equal(CurveAnalysisVerdict.Pass, okSample.RejudgeVerdict);
        var spike = report.Samples.Single(s => s.CurveRecordId == 3);
        Assert.Equal(CurveAnalysisVerdict.Fail, spike.RejudgeVerdict);
        var normalNg = report.Samples.Single(s => s.CurveRecordId == 4);
        Assert.Equal(CurveAnalysisVerdict.Pass, normalNg.RejudgeVerdict);
        Assert.Equal(20, normalNg.ChartX.Max(), 6);
        Assert.NotEmpty(normalNg.ChartX);

        Assert.Equal(3, report.BatchRejudge.Total);
        Assert.Equal(2, report.BatchRejudge.OriginalNgCount);
        Assert.Equal(1, report.BatchRejudge.OriginalOkCount);
        Assert.Equal(1, report.BatchRejudge.WouldChangeCount);
        Assert.Contains(report.BatchRejudge.Items, i => i.CurveRecordId == 4 && i.WouldChange);

        Assert.NotEmpty(requestedRecipeCodes);
        Assert.All(requestedRecipeCodes, codes => Assert.Contains("R1", codes!));

        var rejudge = await service.RejudgeAsync(new CurveAnalysisQuery
        {
            CurveDefinitionId = curveId,
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2026, 12, 21),
            OkSampleCount = 10,
            NgSampleCount = 10,
            Options = new CurveAnalysisOptions { TolerancePercent = 10, AutoAlign = false }
        });
        Assert.Equal(3, rejudge.Total);
        Assert.Equal(1, rejudge.WouldChangeCount);
    }

    [Fact]
    public async Task Analyze_returns_explained_empty_report_for_unknown_curve_and_missing_series()
    {
        var (config, _, _) = ConfigMock();
        var analytics = new Mock<IRuntimeAnalytics>();
        var curves = new Mock<ICurveFileStore>();
        var service = new CurveAnalysisService(config.Object, analytics.Object, curves.Object);

        var unknown = await service.AnalyzeAsync(new CurveAnalysisQuery
        {
            CurveDefinitionId = 999,
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2026, 12, 21)
        });
        Assert.False(unknown.HasData);
        Assert.Contains("未找到", unknown.EmptyReason);

        var noSeriesCurve = new CurveDefinition { Id = 101, Code = "C2", Name = "空曲线", Enabled = true };
        var station = new Station
        {
            Id = 11,
            Code = "ST011",
            Name = "空工站",
            Curves = [noSeriesCurve]
        };
        config.Setup(x => x.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppConfigurationSnapshot { Stations = [station] });

        var missingSeries = await service.AnalyzeAsync(new CurveAnalysisQuery
        {
            CurveDefinitionId = 101,
            From = new DateTime(2026, 12, 1),
            To = new DateTime(2026, 12, 21)
        });
        Assert.False(missingSeries.HasData);
        Assert.Contains("序列", missingSeries.EmptyReason);
        curves.Verify(x => x.ReadAsync(It.IsAny<string>(), It.IsAny<uint?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
