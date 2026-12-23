using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Globalization;

namespace DataTrace.Tests;

public sealed class DefectCauseAnalysisTests
{
    private static readonly DateTime T0 = new(2027, 1, 10, 8, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Page_help_route_exposes_short_topics_guide_and_title_mapping()
    {
        Assert.Equal(PageTitles.DefectCauseAnalysis, PageTitles.ByRoute("quality/defect-analysis"));
        var topics = HelpTexts.ForPage("quality/defect-analysis");
        Assert.Equal(3, topics.Count);
        Assert.Contains(topics, topic => topic.Title == "统计关联");
        Assert.Contains(topics, topic => topic.Title == "比较基准");
        var guide = HelpTexts.GuideForPage("quality/defect-analysis");
        Assert.True(guide.Count >= 4);
        Assert.True(guide.Sum(section => section.Title.Length + section.Paragraphs.Sum(paragraph => paragraph.Length)) >= 500);
        Assert.All(guide, section => Assert.All(section.Paragraphs, paragraph => Assert.False(string.IsNullOrWhiteSpace(paragraph))));
    }

    [Fact]
    public void Analyzer_compares_batch_against_rest_with_sample_sizes_rates_priority_and_raw_links()
    {
        var factory = new SampleFactory();
        var memberships = new[] { DefectAnalysisDimension.ComponentBatch };
        for (var index = 0; index < 80; index++)
        {
            factory.Add(index < 10, (DefectAnalysisDimension.ComponentBatch, "batch:B024", "B024"));
        }

        for (var index = 0; index < 720; index++)
        {
            factory.Add(index < 12, (DefectAnalysisDimension.ComponentBatch, "batch:B099", "B099"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples
        });

        var finding = Assert.Single(report.Findings);
        Assert.Equal(DefectAnalysisDimension.ComponentBatch, finding.Dimension);
        Assert.Equal("零部件批次", finding.DimensionName);
        Assert.Equal("B024", finding.GroupLabel);
        Assert.Equal(DefectRiskPriority.High, finding.Priority);
        Assert.Equal(80, finding.SampleSize);
        Assert.Equal(10, finding.DefectCount);
        Assert.Equal(720, finding.ControlSampleSize);
        Assert.Equal(12, finding.ControlDefectCount);
        Assert.Equal(10d / 80, finding.CurrentRate, 6);
        Assert.Equal(12d / 720, finding.ControlRate, 6);
        Assert.Equal(finding.CurrentRate - finding.ControlRate, finding.AbsoluteDelta, 6);
        Assert.NotNull(finding.RateRatio);
        Assert.Equal(7.5, finding.RateRatio!.Value, 3);
        Assert.True(finding.ZScore > 2.58);
        Assert.True(finding.IsStatisticallySignificant);
        Assert.Contains("统计关联", finding.EvidenceType);
        Assert.Contains("统计关联", finding.PriorityRationale);
        Assert.Contains("尚不能证明因果", finding.PriorityRationale);
        Assert.Contains("来料", finding.SuggestedAction);
        Assert.Equal(10, finding.RawRecords.Count);
        Assert.All(finding.RawRecords, link => Assert.Equal("/query/202701/" + link.RecordId, link.Url));
        Assert.Equal(10, finding.RawRecords.Select(link => link.RecordId).Distinct().Count());

        Assert.Equal(800, report.SampleSize);
        Assert.Equal(22, report.DefectCount);
        Assert.Equal(22d / 800, report.DefectRate, 6);
        Assert.Equal(1, report.HighPriorityCount);
        Assert.Contains("零部件批次 B024", report.Summary);
        Assert.Contains("来料", report.Summary);
        Assert.NotEmpty(report.RecommendedActions);
        Assert.Equal(11, report.DimensionCoverage.Count);
        var batchCoverage = report.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.ComponentBatch);
        Assert.Equal("已分析", batchCoverage.Status);
        Assert.Equal(1, batchCoverage.FindingCount);
        var curveCoverage = report.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.CurveFeature);
        Assert.Equal("无可用数据", curveCoverage.Status);
        Assert.False(string.IsNullOrWhiteSpace(curveCoverage.Note));
        Assert.Contains("不等同于已验证根因", DefectCauseAnalysisReport.AssociationDisclaimer);
    }

    [Theory]
    [InlineData(10, 100, 10, 900, DefectRiskPriority.High)]
    [InlineData(4, 100, 18, 900, DefectRiskPriority.Medium)]
    [InlineData(6, 200, 20, 800, DefectRiskPriority.Low)]
    public void Analyzer_classifies_priorities_by_delta_ratio_and_z_score(
        int groupDefects, int groupSize, int controlDefects, int controlSize, DefectRiskPriority expected)
    {
        var factory = new SampleFactory();
        for (var index = 0; index < groupSize; index++)
        {
            factory.Add(index < groupDefects, (DefectAnalysisDimension.ProductModel, "recipe:A01", "A01"));
        }

        for (var index = 0; index < controlSize; index++)
        {
            factory.Add(index < controlDefects, (DefectAnalysisDimension.ProductModel, "recipe:OTHER", "OTHER"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples
        });

        var finding = Assert.Single(report.Findings);
        Assert.Equal("A01", finding.GroupLabel);
        Assert.Equal(expected, finding.Priority);
        Assert.Equal(groupSize, finding.SampleSize);
        Assert.Equal(controlSize, finding.ControlSampleSize);
        Assert.Equal(groupDefects, finding.DefectCount);
        Assert.Equal(controlDefects, finding.ControlDefectCount);
    }

    [Fact]
    public void Analyzer_flags_station_test_equipment_against_records_from_other_stations()
    {
        var factory = new SampleFactory();
        for (var index = 0; index < 100; index++)
        {
            factory.Add(index < 15,
                (DefectAnalysisDimension.Station, "station:ST030", "ST030 压装工站"),
                (DefectAnalysisDimension.TestEquipment, "equipment:EQ-01", "ST030 压装设备"));
        }

        for (var index = 0; index < 100; index++)
        {
            factory.Add(index < 2, (DefectAnalysisDimension.Station, "station:ST010", "ST010 上料"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples
        });

        var equipment = Assert.Single(report.Findings, item => item.Dimension == DefectAnalysisDimension.TestEquipment);
        Assert.Equal("ST030 压装设备", equipment.GroupLabel);
        Assert.Equal(DefectRiskPriority.High, equipment.Priority);
        Assert.Equal(100, equipment.SampleSize);
        Assert.Equal(100, equipment.ControlSampleSize);
        Assert.Equal(0.02, equipment.ControlRate, 6);
        Assert.Contains("ST030 压装设备", report.Summary);
        var coverage = report.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.TestEquipment);
        Assert.Equal("已分析", coverage.Status);
        Assert.Equal(1, coverage.GroupCount);
        Assert.Equal(100, coverage.SampleCount);
    }

    [Fact]
    public void Analyzer_generates_dimension_specific_advice_for_parameters_and_curve_features()
    {
        var factory = new SampleFactory();
        for (var index = 0; index < 20; index++)
        {
            factory.Add(index < 5,
                (DefectAnalysisDimension.ProcessParameter, "param:压力|out:超上限", "压力 超上限"),
                (DefectAnalysisDimension.CurveFeature, "curve:PRESS|压力|Peak:high", "PRESS/压力 Peak 偏高"));
        }

        for (var index = 0; index < 80; index++)
        {
            factory.Add(false, (DefectAnalysisDimension.ProductModel, "recipe:OTHER", "OTHER"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples
        });

        var parameter = Assert.Single(report.Findings, item => item.Dimension == DefectAnalysisDimension.ProcessParameter);
        Assert.Equal("工艺参数", parameter.DimensionName);
        Assert.Contains("工艺参数“压力 超上限”", parameter.SuggestedAction);
        var curve = Assert.Single(report.Findings, item => item.Dimension == DefectAnalysisDimension.CurveFeature);
        Assert.Equal("曲线特征", curve.DimensionName);
        Assert.Contains("曲线特征“PRESS/压力 Peak 偏高”", curve.SuggestedAction);
        Assert.Contains("工艺参数“压力 超上限”", report.Summary);
        Assert.Contains("曲线特征“PRESS/压力 Peak 偏高”", report.Summary);
    }

    [Fact]
    public void Analyzer_skips_groups_below_minimum_sample_size_instead_of_raising_false_high()
    {
        var factory = new SampleFactory();
        for (var index = 0; index < 4; index++)
        {
            factory.Add(true, (DefectAnalysisDimension.Station, "station:ST030", "ST030 压装工站"));
        }

        for (var index = 0; index < 100; index++)
        {
            factory.Add(index < 5, (DefectAnalysisDimension.Station, "station:ST010", "ST010 上料"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples
        });

        Assert.Empty(report.Findings);
        Assert.Contains("未发现", report.Summary);
        var coverage = report.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.Station);
        Assert.Equal("已分析", coverage.Status);
        Assert.Equal(0, coverage.FindingCount);
    }

    [Fact]
    public void Analyzer_handles_zero_control_defects_without_infinite_ratio()
    {
        var factory = new SampleFactory();
        for (var index = 0; index < 20; index++)
        {
            factory.Add(index < 5, (DefectAnalysisDimension.TestEquipment, "equipment:EQ-1", "ST030 压装设备"));
        }

        for (var index = 0; index < 100; index++)
        {
            factory.Add(false, (DefectAnalysisDimension.TestEquipment, "equipment:EQ-2", "ST030 拧紧设备"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples
        });

        var finding = Assert.Single(report.Findings);
        Assert.Equal(DefectRiskPriority.High, finding.Priority);
        Assert.Equal(0.25, finding.CurrentRate, 6);
        Assert.Equal(0, finding.ControlRate, 6);
        Assert.Null(finding.RateRatio);
        Assert.Contains("对照组无不良", finding.PriorityRationale);
    }

    [Fact]
    public void Analyzer_uses_prior_period_same_group_trend_to_raise_low_concurrent_lift_to_medium()
    {
        var current = new SampleFactory();
        for (var index = 0; index < 40; index++)
        {
            current.Add(index < 4, (DefectAnalysisDimension.ProductModel, "recipe:A01", "A01"));
        }

        for (var index = 0; index < 960; index++)
        {
            current.Add(index < 80, (DefectAnalysisDimension.ProductModel, "recipe:OTHER", "OTHER"));
        }

        var prior = new SampleFactory();
        for (var index = 0; index < 100; index++)
        {
            prior.Add(index < 1, (DefectAnalysisDimension.ProductModel, "recipe:A01", "A01"));
        }

        for (var index = 0; index < 900; index++)
        {
            prior.Add(index < 72, (DefectAnalysisDimension.ProductModel, "recipe:OTHER", "OTHER"));
        }

        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            PriorFrom = T0.AddDays(-1),
            PriorTo = T0,
            Samples = current.Samples,
            PriorSamples = prior.Samples
        });

        var finding = Assert.Single(report.Findings);
        Assert.Equal("A01", finding.GroupLabel);
        Assert.Equal(DefectRiskPriority.Medium, finding.Priority);
        Assert.Equal(100, finding.PriorSampleSize);
        Assert.Equal(1, finding.PriorDefectCount);
        Assert.Equal(0.01, finding.PriorRate!.Value, 6);
        Assert.Contains("上期同组", finding.PriorityRationale);
        Assert.Contains("较上期上升", finding.PriorityRationale);
        Assert.Contains("趋势线索", finding.PriorityRationale);
        Assert.Equal(1000, report.PriorSampleSize);
        Assert.Equal(73, report.PriorDefectCount);
        Assert.Equal(0.073, report.PriorDefectRate!.Value, 6);
        Assert.Contains("上期同组整体不良率", report.Summary);
    }

    [Fact]
    public void Analyzer_reports_sample_shortage_dimensions_and_truncates_excess_findings()
    {
        var factory = new SampleFactory();
        for (var group = 0; group < 60; group++)
        {
            for (var item = 0; item < 10; item++)
            {
                factory.Add(group < 10 && item < 5, (DefectAnalysisDimension.Station, $"station:S{group:00}", $"S{group:00}"));
            }
        }

        var options = new DefectCauseAnalysisOptions { MaxFindings = 5 };
        var report = DefectCauseAnalyzer.Analyze(
            new DefectAnalysisDataset { From = T0, To = T0.AddDays(1), Samples = factory.Samples },
            options);

        Assert.Equal(5, report.Findings.Count);
        Assert.Contains(report.Warnings, warning => warning.Contains("前 5 条", StringComparison.Ordinal));
        Assert.All(report.Findings, finding => Assert.Equal(DefectRiskPriority.High, finding.Priority));
        var tiny = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples =
            [
                new SampleFactory().AddWithReturn(true, (DefectAnalysisDimension.Station, "station:S1", "S1")),
                new SampleFactory().AddWithReturn(false, (DefectAnalysisDimension.Station, "station:S2", "S2"))
            ]
        });
        Assert.Equal("样本不足", tiny.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.Station).Status);
    }

    [Fact]
    public void Analyzer_keeps_verified_root_causes_separate_from_statistical_findings()
    {
        var factory = new SampleFactory();
        for (var index = 0; index < 20; index++)
        {
            factory.Add(index < 5, (DefectAnalysisDimension.Station, "station:ST030", "ST030 压装工站"));
        }

        for (var index = 0; index < 100; index++)
        {
            factory.Add(false, (DefectAnalysisDimension.Station, "station:ST010", "ST010 上料"));
        }

        var root = new VerifiedRootCauseRecord(
            7, "QI-2027-001", "压装压力异常", "设备故障", "压力传感器零点漂移，已更换并验证",
            "连续 3 批验证合格", T0.AddHours(2), "ST030", "A01", "202701", 1001);
        var report = DefectCauseAnalyzer.Analyze(new DefectAnalysisDataset
        {
            From = T0,
            To = T0.AddDays(1),
            Samples = factory.Samples,
            VerifiedRootCauses = [root]
        });

        var finding = Assert.Single(report.Findings);
        Assert.Contains("统计关联", finding.EvidenceType);
        Assert.DoesNotContain("已验证", finding.EvidenceType);
        var verified = Assert.Single(report.VerifiedRootCauses);
        Assert.Equal("QI-2027-001", verified.IncidentNumber);
        Assert.Equal("/quality/incidents/7", verified.Url);
        Assert.Contains("已验证根因", report.Summary);
        Assert.Contains("统计关联", report.Summary);
    }

    [Fact]
    public void Builder_maps_all_eleven_dimensions_and_excludes_unjudged_or_out_of_window_records()
    {
        var raw = BuildRawData();
        var request = new DefectCauseAnalysisRequest
        {
            From = T0,
            To = T0.AddDays(1),
            IncludePriorPeriod = false
        };

        var dataset = DefectSampleBuilder.Build(request, new DefectCauseAnalysisOptions(), raw);

        Assert.Equal(7, dataset.Samples.Count);
        Assert.Empty(dataset.PriorSamples);
        var sample = Assert.Single(dataset.Samples, item => item.RecordId == 1);
        Assert.True(sample.IsDefect);
        Assert.Equal("/query/202701/1", sample.RawRecord.Url);
        Assert.Equal(11, sample.Memberships.Select(item => item.Dimension).Distinct().Count());

        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.Station && item.Label == "ST030 压装工站");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.ProductModel && item.Label == "A01");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.ComponentBatch && item.Label == "B024");
        Assert.DoesNotContain(sample.Memberships, item => item.Label.Contains("B-OLD", StringComparison.Ordinal));
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.WorkOrder && item.Label == "WO-001");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.Shift && item.Label == "2027-01-10 08:00 班");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.TestEquipment && item.Label == "ST030 压装设备");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.CalibrationStatus && item.Label == "校准已过期");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.ProcessParameter && item.Label == "压力 超上限");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.ProcessParameter && item.Label == "保压时间 高于正常基线");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.ConfigurationRevision && item.Label == "修订 #7");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.Alarm && item.Label == "报警：连续不合格");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.CurveFeature && item.Label == "PRESS/压力 波形异常偏离");
        Assert.Contains(sample.Memberships, item => item.Dimension == DefectAnalysisDimension.CurveFeature && item.Label == "PRESS/压力 Peak 偏高");

        var okSample = Assert.Single(dataset.Samples, item => item.RecordId == 2);
        Assert.Contains(okSample.Memberships, item => item.Dimension == DefectAnalysisDimension.ComponentBatch && item.Label == "B999");
        Assert.DoesNotContain(okSample.Memberships, item => item.Dimension == DefectAnalysisDimension.Alarm);
        Assert.DoesNotContain(okSample.Memberships, item => item.Label.Contains("高于正常基线", StringComparison.Ordinal));
        Assert.DoesNotContain(okSample.Memberships, item => item.Label.EndsWith("偏高", StringComparison.Ordinal));

        // 请求级筛选同样由 Builder 生效，便于数据源替身与纯逻辑测试保持一致。
        var filteredStation = DefectSampleBuilder.Build(
            request with { StationCode = "ST999" }, new DefectCauseAnalysisOptions(), raw);
        Assert.Empty(filteredStation.Samples);
        var filteredRecipe = DefectSampleBuilder.Build(
            request with { RecipeCode = "A01" }, new DefectCauseAnalysisOptions(), raw);
        Assert.Equal(7, filteredRecipe.Samples.Count);
    }

    [Fact]
    public void Builder_splits_current_and_prior_windows_and_keeps_verified_roots_and_warnings()
    {
        var raw = new DefectAnalysisRawData
        {
            RecordRows =
            [
                new ConfigurationBacktestRecordRow("202701", SimpleRecord(1, T0.AddMinutes(30), Judgement.Ng)),
                new ConfigurationBacktestRecordRow("202701", SimpleRecord(2, T0.AddMinutes(-30), Judgement.Ok)),
                new ConfigurationBacktestRecordRow("202701", SimpleRecord(3, T0.AddHours(-2), Judgement.Ok))
            ],
            VerifiedRootCauses =
            [
                new VerifiedRootCauseRecord(9, "QI-9", "已验证", "来料", "批次尺寸偏小", "已验证", T0, "ST030", "A01")
            ],
            Warnings = ["数据源提示"],
            RecordLimitReached = true
        };
        var request = new DefectCauseAnalysisRequest
        {
            From = T0,
            To = T0.AddHours(1),
            IncludePriorPeriod = true
        };

        var dataset = DefectSampleBuilder.Build(request, new DefectCauseAnalysisOptions(), raw);

        var current = Assert.Single(dataset.Samples);
        Assert.Equal(1, current.RecordId);
        var prior = Assert.Single(dataset.PriorSamples);
        Assert.Equal(2, prior.RecordId);
        Assert.Equal(T0.AddHours(-1), dataset.PriorFrom);
        Assert.Equal(T0, dataset.PriorTo);
        Assert.Single(dataset.VerifiedRootCauses);
        Assert.Contains("数据源提示", dataset.Warnings);
        Assert.True(dataset.RecordLimitReached);
        Assert.Contains(dataset.Warnings, warning => warning.Contains("上限", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_validates_window_and_orchestrates_source_builder_and_analyzer()
    {
        var source = new StubDefectDataSource(BuildRawData());
        var service = new DefectCauseAnalysisService(source, new DefectCauseAnalysisOptions { MaxWindowDays = 90 });

        await Assert.ThrowsAsync<ArgumentException>(() => service.AnalyzeAsync(
            new DefectCauseAnalysisRequest { From = T0, To = T0 }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AnalyzeAsync(
            new DefectCauseAnalysisRequest { From = T0, To = T0.AddDays(91) }));

        var report = await service.AnalyzeAsync(new DefectCauseAnalysisRequest
        {
            From = T0,
            To = T0.AddDays(1),
            StationCode = "ST030",
            RecipeCode = "A01"
        });

        Assert.NotNull(source.LastRequest);
        Assert.Equal("ST030", source.LastRequest!.StationCode);
        Assert.Equal("A01", source.LastRequest.RecipeCode);
        Assert.Equal(7, report.SampleSize);
        Assert.Equal(1, report.DefectCount);
        Assert.Contains("未发现", report.Summary);
    }

    private static CollectRecord SimpleRecord(long id, DateTime at, Judgement judgement)
        => new()
        {
            Id = id,
            PalletSessionId = 50 + id,
            SerialNo = $"SN-{id}",
            StationId = 30,
            StationCode = "ST030",
            RecipeCode = "A01",
            TriggerTime = at,
            CompleteTime = at.AddSeconds(2),
            ResultCode = ResultCodes.Success,
            Judgement = judgement
        };

    private static DefectAnalysisRawData BuildRawData()
    {
        var okRecords = new List<ConfigurationBacktestRecordRow>();
        var pressureOk = new[] { 9d, 10d, 11d, 10d, 10d, 10d };
        var holdOk = new[] { 4.8d, 5.0d, 5.2d, 5.1d, 4.9d, 5.0d };
        var peakOk = new[] { 9d, 11d, 10d, 10.5d, 9.5d, 10d };
        for (var index = 0; index < 6; index++)
        {
            var at = T0.AddMinutes(15 + index);
            var record = SimpleRecord(index + 2, at, Judgement.Ok);
            record.SerialNo = index == 0 ? "P-002" : $"P-10{index}";
            record.WorkOrderId = 5;
            record.WorkOrderCodeSnapshot = "WO-001";
            record.ConfigurationRevisionId = 7;
            record.ShiftCode = "20270110-0800";
            record.TagValues.Add(Measurement("压力", pressureOk[index], 0, 10));
            record.TagValues.Add(Measurement("保压时间", holdOk[index], 1, 8));
            record.Curves.Add(Curve("PRESS", peakOk[index], CurveTemplateVerdict.Normal));
            okRecords.Add(new ConfigurationBacktestRecordRow("202701", record));
        }

        var defect = SimpleRecord(1, T0, Judgement.Ng);
        defect.SerialNo = "P-001";
        defect.WorkOrderId = 5;
        defect.WorkOrderCodeSnapshot = "WO-001";
        defect.ConfigurationRevisionId = 7;
        defect.ShiftCode = "20270110-0800";
        defect.TagValues.Add(new TagValue
        {
            TagName = "压力",
            NumericValue = 12.5,
            LowerLimit = 0,
            UpperLimit = 10,
            IsOutOfLimit = true,
            Quality = DataQuality.Normal
        });
        defect.TagValues.Add(new TagValue
        {
            TagName = "保压时间",
            NumericValue = 7.5,
            LowerLimit = 1,
            UpperLimit = 8,
            IsOutOfLimit = false,
            IsWarning = false,
            Quality = DataQuality.Normal
        });
        defect.Curves.Add(Curve("PRESS", 15, CurveTemplateVerdict.Abnormal));

        var unjudged = SimpleRecord(8, T0.AddMinutes(25), Judgement.None);
        unjudged.WorkOrderCodeSnapshot = "WO-001";
        unjudged.ConfigurationRevisionId = 7;
        unjudged.ShiftCode = "20270110-0800";
        var outside = SimpleRecord(9, T0.AddDays(2), Judgement.Ng);
        outside.WorkOrderCodeSnapshot = "WO-001";
        outside.ConfigurationRevisionId = 7;
        outside.ShiftCode = "20270110-0800";

        var rows = new List<ConfigurationBacktestRecordRow>
        {
            new("202701", defect),
            new("202701", unjudged),
            new("202701", outside)
        };
        rows.AddRange(okRecords);

        return new DefectAnalysisRawData
        {
            RecordRows = rows,
            Stations = [new Station { Id = 30, Code = "ST030", Name = "压装工站", Sequence = 1, Enabled = true }],
            Equipment =
            [
                new TestEquipment
                {
                    Id = 1, Code = "EQ-01", Name = "压装设备", StationCode = "ST030",
                    CalibrationDate = new DateTime(2026, 1, 1),
                    NextCalibrationDueAt = new DateTime(2026, 12, 31),
                    Enabled = true
                }
            ],
            GenealogyBindings =
            [
                new ProductGenealogyBinding { Id = 1, ProductSerialNo = "P-001", ComponentBatchNo = "B024", IsActive = true },
                new ProductGenealogyBinding { Id = 2, ProductSerialNo = "P-001", ComponentBatchNo = "B-OLD", IsActive = false },
                new ProductGenealogyBinding { Id = 3, ProductSerialNo = "P-002", ComponentBatchNo = "B999", IsActive = true }
            ],
            Alarms =
            [
                new AlarmIncident
                {
                    Id = 11, Key = "ng:30", StationId = 30, Message = "连续不合格",
                    RaisedAt = T0.AddMinutes(-1), ClearedAt = T0.AddMinutes(1)
                }
            ]
        };
    }

    private static TagValue Measurement(string name, double value, double lower, double upper)
        => new()
        {
            TagName = name,
            NumericValue = value,
            LowerLimit = lower,
            UpperLimit = upper,
            IsOutOfLimit = value < lower || value > upper,
            Quality = DataQuality.Normal
        };

    private static CurveRecord Curve(string code, double peak, CurveTemplateVerdict verdict)
        => new()
        {
            CurveDefinitionId = 1,
            CurveCode = code,
            CurveName = "压力位移",
            Features =
            [
                new CurveFeature
                {
                    SeriesName = "压力", Peak = peak, Mean = 5, StdDev = 1 + peak / 100, Area = 20,
                    MaxStep = 0.5, Oscillations = 2, DeviationVerdict = verdict
                }
            ]
        };

    private sealed class SampleFactory
    {
        private int _index;

        public List<DefectSample> Samples { get; } = [];

        public void Add(bool defect, params (DefectAnalysisDimension Dimension, string Value, string Label)[] memberships)
        {
            AddWithReturn(defect, memberships);
        }

        public DefectSample AddWithReturn(bool defect, params (DefectAnalysisDimension Dimension, string Value, string Label)[] memberships)
        {
            _index++;
            var judgement = defect ? Judgement.Ng : Judgement.Ok;
            var time = T0.AddSeconds(_index);
            var sample = new DefectSample(
                $"202701:{_index}",
                "202701",
                1000 + _index,
                _index,
                $"P-{_index:0000}",
                30,
                "ST030",
                "A01",
                time,
                time.AddSeconds(1),
                judgement,
                memberships.Select(item => new DefectGroupMembership(item.Dimension, item.Value, item.Label)).ToList(),
                new DefectRawRecordLink("202701", _index, $"P-{_index:0000}", "ST030", time, judgement));
            Samples.Add(sample);
            return sample;
        }
    }

    private sealed class StubDefectDataSource(DefectAnalysisRawData data) : IDefectAnalysisDataSource
    {
        public DefectCauseAnalysisRequest? LastRequest { get; private set; }

        public Task<DefectAnalysisRawData> LoadAsync(
            DefectCauseAnalysisRequest request,
            DefectCauseAnalysisOptions options,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(data);
        }
    }
}
