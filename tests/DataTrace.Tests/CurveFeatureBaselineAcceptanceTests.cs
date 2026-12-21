using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Reporting;
using DataTrace.Presentation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

/// <summary>任务 10：曲线类型/质量分段、完整采样判定、抽稀保留关键点、基线版本与历史重算。</summary>
public class CurveFeatureBaselineAcceptanceTests
{
    private static Station BuildCurveStation(CurveDefinition curve, int pointCount = 5)
    {
        curve.Enabled = true;
        curve.PointCount = pointCount;
        curve.PositionIndex = 0;
        return new Station
        {
            Id = 10,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            Enabled = true,
            PositionCount = 0,
            Curves = [curve]
        };
    }

    private static CurveProcessorResult ProcessCurve(
        CurveDefinition curve,
        params (CurveSeries Series, float[] Values)[] seriesValues)
    {
        var station = BuildCurveStation(curve, curve.PointCount);
        var decoded = new DecodedStationSample
        {
            Occupied = [true],
            Tags = new Dictionary<int, DecodedTagSample>(),
            Curves = seriesValues.ToDictionary(
                item => (curve.Id, item.Series.Id),
                item => new DecodedCurveSeries(item.Values, false))
        };
        var state = QualityEvaluator.Evaluate(station, decoded, null, null);
        var connection = new PlcConnection { Id = 1 };
        CurveProcessor.Process(station, connection, decoded, null, null, state);
        return new CurveProcessorResult(state, state.Curves);
    }

    private sealed record CurveProcessorResult(QualityEvaluationState State, IReadOnlyList<CurvePayloadWrite> Curves);

    [Fact]
    public void Quality_analyzer_classifies_time_xy_checks_time_axis_and_segments_return_stroke()
    {
        var timeCurve = new CurveDefinition
        {
            Series = [new CurveSeries { Name = "压力", Role = SeriesRole.Y }]
        };
        var xyCurve = new CurveDefinition
        {
            Series =
            [
                new CurveSeries { Name = "位移", Role = SeriesRole.X },
                new CurveSeries { Name = "压力", Role = SeriesRole.Y }
            ]
        };
        Assert.Equal(CurveKind.TimeSeries, CurveDataQualityAnalyzer.Classify(timeCurve));
        Assert.Equal(CurveKind.XyProcess, CurveDataQualityAnalyzer.Classify(xyCurve));

        var duplicate = CurveDataQualityAnalyzer.Analyze(
            [1f, 2f, 3f, 4f],
            timestampsMs: [0, 10, 10, 30]);
        Assert.True(duplicate.IsUsable == false);
        Assert.Contains(duplicate.Anomalies, anomaly => anomaly.Kind == CurveDataAnomalyKind.DuplicateTimestamp);

        var backwards = CurveDataQualityAnalyzer.Analyze(
            [1f, 2f, 3f],
            timestampsMs: [0, 20, 10]);
        Assert.Contains(backwards.Anomalies, anomaly => anomaly.Kind == CurveDataAnomalyKind.BackwardsTimestamp);

        var lengthMismatch = CurveDataQualityAnalyzer.AnalyzeXy(
            [0f, 1f, 2f, 3f],
            [0f, 1f, 2f]);
        Assert.False(lengthMismatch.IsUsable);
        Assert.Contains(lengthMismatch.Anomalies, anomaly => anomaly.Kind == CurveDataAnomalyKind.LengthMismatch);

        // 位移回程：X 非单调是正常压装回程，不按 X 排序，按 Y 压力平台分段。
        float[] x = [0f, 5f, 10f, 10f, 8f, 3f];
        float[] y = [0f, 5f, 10f, 10f, 4f, 0f];
        var xy = CurveDataQualityAnalyzer.AnalyzeXy(x, y);
        Assert.True(xy.IsUsable);
        Assert.True(CurveDataQualityAnalyzer.HasReturnStroke(x));
        var segments = CurveDataQualityAnalyzer.SegmentXy(x, y);
        Assert.Equal(
            [CurveSegmentKind.Loading, CurveSegmentKind.Holding, CurveSegmentKind.Unloading],
            segments.Select(segment => segment.Kind).ToArray());
        Assert.Equal(0, segments[0].StartIndex);
        Assert.Equal(2, segments[0].EndIndex);
        Assert.Equal(3, segments[1].EndIndex);
        Assert.Equal(5, segments[2].EndIndex);
        Assert.Equal(5, segments[^1].EndIndex);
    }

    [Fact]
    public void Full_sample_judgement_catches_single_point_spike_and_invalid_data_keeps_raw_waveform_with_skipped_criteria()
    {
        var spikeCurve = new CurveDefinition
        {
            Id = 1,
            Code = "CURVE_SPIKE",
            Name = "压装曲线",
            PointCount = 5,
            Series = [new CurveSeries { Id = 11, Name = "压力", Role = SeriesRole.Y }],
            Criteria = [new CurveCriterion { SeriesName = "压力", PeakMax = 10 }]
        };
        var spike = ProcessCurve(spikeCurve, (spikeCurve.Series.First(), [1f, 1f, 100f, 1f, 1f]));
        Assert.False(spike.State.ValidationError);
        Assert.True(spike.State.QualityRejected);
        Assert.Equal(Judgement.Ng, spike.Curves[0].Judgement);
        Assert.Contains(spike.Curves[0].Features, feature => feature.Peak == 100);

        // 抽稀即使只保留极少点，也必须保留单点尖峰和首尾点，判定仍使用完整采样。
        var sampled = ChartUtil.SampleIndices([1f, 1f, 100f, 1f, 1f], maxPoints: 2, mustKeep: [2]);
        Assert.Contains(2, sampled);
        Assert.Contains(0, sampled);
        Assert.Contains(4, sampled);
        Assert.Equal(Judgement.Ng, spike.Curves[0].Judgement);

        var nanCurve = new CurveDefinition
        {
            Id = 2,
            Code = "CURVE_NAN",
            Name = "压力曲线",
            PointCount = 5,
            Series = [new CurveSeries { Id = 21, Name = "压力", Role = SeriesRole.Y }],
            Criteria = [new CurveCriterion { SeriesName = "压力", PeakMax = 10 }]
        };
        float[] nanValues = [1f, float.NaN, 3f, 1f, 1f];
        var nan = ProcessCurve(nanCurve, (nanCurve.Series.First(), nanValues));
        Assert.True(nan.State.ValidationError);
        Assert.Equal(Judgement.Ng, nan.Curves[0].Judgement);
        Assert.Empty(nan.Curves[0].Features);
        Assert.Contains(nan.Curves[0].SkippedCriteria, item => item.Contains("Peak"));
        Assert.Contains("NaN", nan.State.ValidationMessage);
        Assert.Contains("跳过", nan.State.ValidationMessage);
        // 原始波形保留（含 NaN），不因无效而丢弃或替换。
        Assert.True(float.IsNaN(nan.Curves[0].Payload.Series[0].Values[1]));
    }

    [Fact]
    public void XY_return_stroke_is_valid_and_keeps_original_sample_order()
    {
        var curve = new CurveDefinition
        {
            Id = 3,
            Code = "CURVE_XY",
            Name = "位移压力曲线",
            PointCount = 6,
            Series =
            [
                new CurveSeries { Id = 31, Name = "位移", Role = SeriesRole.X },
                new CurveSeries { Id = 32, Name = "压力", Role = SeriesRole.Y }
            ],
            Criteria = [new CurveCriterion { SeriesName = "压力", PeakMax = 20 }]
        };
        float[] x = [0f, 5f, 10f, 10f, 8f, 3f];
        float[] y = [0f, 5f, 10f, 10f, 4f, 0f];
        var result = ProcessCurve(curve, (curve.Series.ElementAt(0), x), (curve.Series.ElementAt(1), y));
        Assert.False(result.State.ValidationError);
        Assert.False(result.State.QualityRejected);
        Assert.Equal(Judgement.Ok, result.Curves[0].Judgement);
        Assert.Equal(CurveKind.XyProcess, result.Curves[0].Kind);
        Assert.Equal(x, result.Curves[0].Payload.Series[0].Values);
        Assert.Equal(3, result.Curves[0].Segments.Count);
    }

    [Fact]
    public async Task Baseline_versions_observe_false_positive_changes_require_approval_and_recalculate_history()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var snapshot = harness.Snapshot;
        var curveStation = snapshot.Stations.First(station => station.Curves.Any(item => item.Series.Count > 0));
        var curve = curveStation.Curves.First(item => item.Series.Count > 0);
        var series = curve.Series.First();
        var recipeCode = snapshot.ActiveRecipe?.Code ?? "";
        var fake = new FakeRuntimeStore();
        var cache = harness.Scope.ServiceProvider.GetRequiredService<ICurveBaselineCache>();
        var factory = harness.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var service = new CurveTemplateService(fake, harness.ConfigRepository, cache, factory);
        var from = new DateTime(2026, 12, 1);
        var to = new DateTime(2026, 12, 31, 23, 59, 59);
        var recordId = 1L;

        void AddSample(DateTime time, string pallet, Judgement judgement, double peak)
        {
            fake.Saved.Add(new CollectSaveRequest
            {
                MonthKey = time.ToString("yyyyMM"),
                Record = new CollectRecord
                {
                    Id = recordId++,
                    SerialNo = pallet,
                    PalletCode = pallet,
                    StationId = 10,
                    StationCode = "ST010",
                    TriggerTime = time,
                    Judgement = judgement,
                    RecipeCode = recipeCode
                },
                Curves =
                [
                    new CurvePayloadWrite
                    {
                        Record = new CurveRecord
                        {
                            Id = recordId,
                            CurveDefinitionId = curve.Id,
                            CurveCode = curve.Code,
                            CurveName = curve.Name,
                            PointCount = 5
                        },
                        Payload = new CurvePayload { PointCount = 5, Series = [] },
                        Features =
                        [
                            new CurveFeature
                            {
                                SeriesName = series.Name,
                                Role = series.Role,
                                PointCount = 5,
                                Peak = peak
                            }
                        ]
                    }
                ]
            });
        }

        for (var i = 0; i < 30; i++)
        {
            AddSample(from.AddMinutes(i), $"P{i:000}", Judgement.Ok, 10 + i * 0.001);
        }

        AddSample(from.AddHours(2), "NG1", Judgement.Ng, 50);

        var v1 = await service.CreateCandidateAsync(curve.Id, series.Name, from, to, "alice");
        Assert.Equal(1, v1.Version);
        Assert.Equal(CurveBaselineStatus.Observing, v1.Status);
        Assert.Equal(30, v1.SourceSampleCount);
        Assert.Equal(recipeCode, v1.RecipeCode);
        Assert.Equal(curveStation.Code, v1.StationCode);
        Assert.Equal(series.Name, v1.SeriesName);
        Assert.Equal(30, v1.ObservationQualifiedChecked);
        Assert.Equal(1, v1.ObservationAbnormalChecked);
        Assert.Contains("1", v1.SourceSampleIdsJson);
        Assert.Null(cache.Current);

        await service.ApproveAsync(v1.Id, "bob");
        var approvedV1 = (await service.ListVersionsAsync(curve.Id, series.Name)).Single();
        Assert.Equal(CurveBaselineStatus.Approved, approvedV1.Status);
        Assert.NotNull(approvedV1.ApprovedAt);
        Assert.Equal("bob", approvedV1.ApprovedBy);
        Assert.NotNull(cache.Current);
        Assert.NotEmpty(cache.Current!.Templates);

        // 新基线观察：第二批合格样本峰值整体上移，旧基线误报增加，新基线应减少误报。
        for (var i = 0; i < 30; i++)
        {
            AddSample(from.AddHours(3).AddMinutes(i), $"Q{i:000}", Judgement.Ok, 20 + i * 0.001);
        }

        var v2 = await service.CreateCandidateAsync(curve.Id, series.Name, from, to, "alice");
        Assert.Equal(2, v2.Version);
        Assert.True(v2.ObservationOldFalsePositive > v2.ObservationNewFalsePositive,
            $"旧误报 {v2.ObservationOldFalsePositive} 应大于新误报 {v2.ObservationNewFalsePositive}");
        Assert.True(v2.ObservationChangedQualified > 0);

        var report = await service.RecalculateHistoryAsync(v2.Id, from, to);
        Assert.NotNull(report);
        Assert.True(report!.Checked >= 61);
        Assert.NotEmpty(report.Items);
        Assert.All(report.Items, item => Assert.True(item.OriginalJudgement is Judgement.Ok or Judgement.Ng));
        Assert.Contains(report.Items, item => item.OriginalJudgement == Judgement.Ng && item.NewBaselineVerdict == CurveTemplateVerdict.Abnormal);

        await service.ApproveAsync(v2.Id, "carol");
        var versions = await service.ListVersionsAsync(curve.Id, series.Name);
        Assert.Equal(CurveBaselineStatus.Approved, versions.Single(version => version.Id == v2.Id).Status);
        Assert.Equal(CurveBaselineStatus.Superseded, versions.Single(version => version.Id == v1.Id).Status);
    }
}
