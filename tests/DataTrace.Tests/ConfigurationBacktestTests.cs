using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>
/// 配置修改历史数据回测：上下限/倍率偏移/标定/状态码映射/型号配方/曲线判据/计算表达式复算，
/// 指标统计、无法回测标记、原配置一致性追溯、筛选、报告导出与只读性。
/// </summary>
public sealed class ConfigurationBacktestTests : IDisposable
{
    private readonly TempWorkspace _temp = new();
    private ConfigDbContext? _configDb;

    private static readonly DateTime T0 = new(2026, 11, 10, 8, 0, 0, DateTimeKind.Local);

    public void Dispose()
    {
        _configDb?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private async Task<ConfigDbContext> DbAsync()
        => _configDb ??= await TestDatabase.CreateConfigAsync(_temp.Path("config.db"));

    private async Task<ConfigurationBacktestService> CreateServiceAsync(IRuntimeAnalytics? analytics = null)
    {
        var db = await DbAsync();
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db), analytics);
        return new ConfigurationBacktestService(repo, analytics);
    }

    // ---------- 测试数据构造 ----------

    private static AppConfigurationSnapshot Snapshot(params Station[] stations)
        => new()
        {
            Version = 1,
            Stations = stations.ToList(),
            Recipes = [],
            ActiveRecipe = null
        };

    private static Station StationWith(int id, string code, params TagDefinition[] tags)
    {
        var station = new Station
        {
            Id = id,
            Code = code,
            Name = $"{code} 工站",
            Sequence = id,
            Enabled = true
        };
        foreach (var tag in tags)
        {
            tag.StationId = id;
            station.Tags.Add(tag);
        }

        return station;
    }

    private static TagDefinition Tag(
        int id,
        string name,
        double? lower = null,
        double? upper = null,
        TagEvaluationMode mode = TagEvaluationMode.NumericRange,
        TagPurpose purpose = TagPurpose.QualityMeasurement,
        PlcDataType dataType = PlcDataType.Float,
        TagDataSource source = TagDataSource.Plc,
        string? expression = null,
        string? statusMap = null,
        double scale = 1,
        double offset = 0)
        => new()
        {
            Id = id,
            Name = name,
            DataType = dataType,
            Source = source,
            Expression = expression,
            EvaluationMode = mode,
            Purpose = purpose,
            StatusCodeMapJson = statusMap,
            Scale = scale,
            Offset = offset,
            LowerLimit = lower,
            UpperLimit = upper,
            IsRequired = true,
            Enabled = true
        };

    private static CollectRecord Record(
        long id,
        DateTime time,
        int stationId,
        string stationCode,
        string recipeCode,
        Judgement judgement,
        params TagValue[] values)
        => new()
        {
            Id = id,
            SerialNo = $"SN-{id:000}",
            PalletCode = $"P-{id:000}",
            StationId = stationId,
            StationCode = stationCode,
            TriggerTime = time,
            CompleteTime = time.AddSeconds(1),
            ResultCode = judgement == Judgement.Ng ? ResultCodes.QualityRejected : ResultCodes.Success,
            Judgement = judgement,
            RecipeCode = recipeCode,
            TagValues = values.ToList(),
            Products = [new ProductRecord { PositionIndex = 0, Occupied = true, Judgement = judgement }]
        };

    private static TagValue Value(
        int tagId,
        string name,
        double? raw,
        double? engineering,
        double? scale = 1,
        double? offset = 0,
        PlcDataType dataType = PlcDataType.Float,
        DataQuality quality = DataQuality.Normal,
        string? limitSource = LimitSources.TagDefault)
        => new()
        {
            TagId = tagId,
            TagName = name,
            NumericValue = engineering,
            ConvertedValue = engineering,
            RawValue = raw,
            Scale = scale,
            Offset = offset,
            DataType = dataType,
            Quality = quality,
            LimitSource = limitSource,
            MatchedRule = ""
        };

    private static ConfigurationBacktestResult Run(
        ConfigurationBacktestService service,
        AppConfigurationSnapshot baseSnapshot,
        AppConfigurationSnapshot candidateSnapshot,
        IReadOnlyList<CollectRecord> samples,
        DateTime? from = null,
        DateTime? to = null,
        string? recipeCode = null,
        int? workOrderId = null,
        bool useCapturedRevision = false)
        => service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidateSnapshot,
            Samples = samples,
            From = from,
            To = to,
            RecipeCode = recipeCode,
            WorkOrderId = workOrderId,
            UseRecordCapturedRevision = useCapturedRevision,
            MaxRecords = 10000
        }).GetAwaiter().GetResult();

    // ---------- 1. 上下限修改：指标、变化记录、只读与报告 ----------

    [Fact]
    public async Task Limit_change_produces_expected_metrics_changed_records_export_and_keeps_original_data()
    {
        var service = await CreateServiceAsync();
        var baseSnapshot = Snapshot(StationWith(1, "OP10", Tag(101, "压力", 0, 20)));
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("tag:101:UpperLimit", "19")]);

        var records = new List<CollectRecord>
        {
            Record(1, T0, 1, "OP10", "R-A", Judgement.Ok, Value(101, "压力", 19.5, 19.5)),
            Record(2, T0.AddMinutes(1), 1, "OP10", "R-A", Judgement.Ok, Value(101, "压力", 18.0, 18.0)),
            Record(3, T0.AddMinutes(2), 1, "OP10", "R-A", Judgement.Ok, Value(101, "压力", 19.2, 19.2)),
            Record(4, T0.AddMinutes(3), 1, "OP10", "R-A", Judgement.Ng, Value(101, "压力", 21.0, 21.0))
        };

        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = records,
            UseRecordCapturedRevision = false
        });

        Assert.Equal(4, result.Metrics.SampleCount);
        Assert.Equal(4, result.Metrics.EvaluatedCount);
        Assert.Equal(0, result.Metrics.UnbacktestableCount);
        Assert.Equal(3, result.Metrics.OriginalPassCount);
        Assert.Equal(1, result.Metrics.OriginalFailCount);
        Assert.Equal(1, result.Metrics.NewPassCount);
        Assert.Equal(3, result.Metrics.NewFailCount);
        Assert.Equal(0.75, result.Metrics.OriginalPassRate, 3);
        Assert.Equal(0.25, result.Metrics.NewPassRate, 3);
        Assert.Equal(2, result.Metrics.NewDefects);
        Assert.Equal(0, result.Metrics.FixedDefects);
        Assert.Equal(2, result.Metrics.VerdictChangedCount);
        Assert.Equal(0.5, result.Metrics.VerdictChangedRate, 3);
        Assert.Equal(0, result.Metrics.OriginalMismatchCount);
        Assert.Equal(1.0, result.Metrics.OriginalConsistencyRate, 3);

        Assert.Equal(2, result.ChangedRecords.Count);
        Assert.All(result.ChangedRecords, r => Assert.Equal(ConfigurationBacktestOutcome.OkToNg, r.Outcome));
        var changed = result.ChangedRecords.Single(r => r.RecordId == 1);
        Assert.Equal(ConfigurationBacktestVerdict.Ok, changed.OriginalVerdict);
        Assert.Equal(ConfigurationBacktestVerdict.Ng, changed.NewVerdict);
        Assert.True(changed.OriginalMatchesActual);
        Assert.Contains("压力", changed.ChangeReason);
        var tagDetail = Assert.Single(changed.Tags);
        Assert.Equal("压力", tagDetail.TagName);
        Assert.Contains("20", tagDetail.OldLimits);
        Assert.Contains("19", tagDetail.NewLimits);
        Assert.Equal(ConfigurationBacktestVerdictTokens.Ok, tagDetail.OldVerdict);
        Assert.Equal(ConfigurationBacktestVerdictTokens.Ng, tagDetail.NewVerdict);

        Assert.Contains(result.Changes, c => c.Category == "Limits" && c.Field == "UpperLimit" && c.Before == "20" && c.After == "19" && c.Supported);

        // 原有历史记录不被改写。
        Assert.Equal(Judgement.Ok, records[0].Judgement);
        Assert.Equal(19.5, records[0].TagValues.Single().NumericValue);
        Assert.Equal(19.5, records[0].TagValues.Single().RawValue);
        Assert.False(result.HistoricalRecordsModified);
        Assert.True(result.RequiresIndependentConfirmation);
        Assert.Contains("不会修改", result.Disclaimer);

        // 报告导出包含汇总与逐条变化记录。
        var html = ConfigurationBacktestReportBuilder.BuildHtml(result);
        Assert.Contains("判定变化比例", html);
        Assert.Contains("新增不良", html);
        Assert.Contains("SN-001", html);
        Assert.Contains("配置修改历史数据回测报告", html);
        Assert.Contains("独立确认", html);
        var csv = ConfigurationBacktestReportBuilder.BuildCsv(result);
        Assert.Contains("【判定变化记录】", csv);
        Assert.Contains("SN-001", csv);
        Assert.Contains("判定变化比例", csv);
    }

    // ---------- 2. 倍率/偏移/标定修改 与 原始值缺失 ----------

    [Fact]
    public async Task Scale_offset_calibration_changes_recompute_engineering_and_missing_raw_is_marked_unbacktestable()
    {
        var service = await CreateServiceAsync();
        var baseSnapshot = Snapshot(
            StationWith(
                1,
                "OP10",
                Tag(102, "位移", 0, 25, scale: 2, offset: 1),
                Tag(103, "压力", 0, 25)));

        // 位移：倍率 2→3、偏移 1→0。raw=10 时旧工程值 21（合格），新 30（超上限 25）。
        var scaleCandidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [
                new ConfigurationBacktestOverride("tag:102:Scale", "3"),
                new ConfigurationBacktestOverride("tag:102:Offset", "0")
            ]);
        var displacementRecords = new List<CollectRecord>
        {
            Record(10, T0, 1, "OP10", "R-A", Judgement.Ok, Value(102, "位移", 10, 21, scale: 2, offset: 1)),
            Record(11, T0.AddMinutes(1), 1, "OP10", "R-A", Judgement.Ok, Value(102, "位移", 7, 15, scale: 2, offset: 1))
        };
        var scaleResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = scaleCandidate,
            Samples = displacementRecords,
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, scaleResult.Metrics.NewDefects);
        Assert.Equal(1, scaleResult.Metrics.VerdictChangedCount);
        var changed = Assert.Single(scaleResult.ChangedRecords);
        Assert.Equal(10, changed.RecordId);
        Assert.Contains("21", changed.Tags.Single().OldValue);
        Assert.Contains("30", changed.Tags.Single().NewValue);
        Assert.Contains(scaleResult.Changes, c => c.Category == "ScaleOffset" && c.Field == "Scale" && c.Supported);

        // 标定：base 线性 0~25；标定分段 raw=10 → eng=30，超上限。
        var calibrationJson = TagCalibration.ToJson(
            TagCalibrationMode.PiecewiseLinear,
            [new CalibrationPoint(0, 0), new CalibrationPoint(10, 30), new CalibrationPoint(20, 50)]);
        var calibrationCandidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("tag:103:CalibrationJson", calibrationJson)]);
        var calibrationRecords = new List<CollectRecord>
        {
            Record(20, T0, 1, "OP10", "R-A", Judgement.Ok, Value(103, "压力", 10, 10))
        };
        var calibrationResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = calibrationCandidate,
            Samples = calibrationRecords,
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, calibrationResult.Metrics.NewDefects);
        Assert.Contains("30", Assert.Single(calibrationResult.ChangedRecords).Tags.Single().NewValue);
        Assert.Contains(calibrationResult.Changes, c => c.Category == "Calibration" && c.Field == "CalibrationJson");

        // 原始值缺失 + 换算配置变化 → 无法回测（历史原始值缺失），不混入合格/不合格。
        var missingRaw = Record(30, T0, 1, "OP10", "R-A", Judgement.Ok, Value(102, "位移", null, 21, scale: null, offset: null));
        var missingResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = scaleCandidate,
            Samples = [missingRaw],
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, missingResult.Metrics.SampleCount);
        Assert.Equal(0, missingResult.Metrics.EvaluatedCount);
        Assert.Equal(1, missingResult.Metrics.UnbacktestableCount);
        Assert.Equal(1, missingResult.Metrics.UnbacktestableReasons[ConfigurationBacktestUnbacktestableReason.MissingRawValue]);
        var unable = Assert.Single(missingResult.UnbacktestableRecords);
        Assert.Contains(ConfigurationBacktestUnbacktestableReason.MissingRawValue, unable.UnbacktestableReasons);
        Assert.Contains("历史原始值缺失", unable.ChangeReason);
        Assert.Contains("原始值", string.Join("；", unable.UnbacktestableDetails));
        Assert.Null(unable.OriginalMatchesActual);
    }

    // ---------- 3. 状态码映射修改 ----------

    [Fact]
    public async Task Status_code_map_change_reclassifies_discrete_code_and_traces_details()
    {
        var service = await CreateServiceAsync();
        var oldMap = StatusCodeMap.Serialize(
        [
            new StatusCodeEntry("1", "视觉合格", StatusVerdict.Ok, "green"),
            new StatusCodeEntry("2", "视觉不良", StatusVerdict.Ng, "red")
        ]);
        var newMap = StatusCodeMap.Serialize(
        [
            new StatusCodeEntry("1", "视觉不良", StatusVerdict.Ng, "red"),
            new StatusCodeEntry("2", "视觉不良", StatusVerdict.Ng, "red")
        ]);
        var tags = new[]
        {
            Tag(201, "视觉结果", mode: TagEvaluationMode.StatusCodeMap, purpose: TagPurpose.DiscreteResult,
                dataType: PlcDataType.Int32, statusMap: oldMap)
        };
        var baseSnapshot = Snapshot(StationWith(1, "OP20", tags));
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("tag:201:StatusCodeMapJson", newMap!)]);

        TagValue CodeValue(long id, double code, StatusVerdict verdict)
        {
            var value = Value(201, "视觉结果", code, code, dataType: PlcDataType.Int32);
            value.MatchedRule = DiscreteEvaluator.RuleStatusCodeMap;
            value.VerdictSnapshot = verdict.ToString();
            value.IsOutOfLimit = verdict == StatusVerdict.Ng;
            return value;
        }

        var records = new List<CollectRecord>
        {
            Record(1, T0, 1, "OP20", "R-A", Judgement.Ok, CodeValue(1, 1, StatusVerdict.Ok)),
            Record(2, T0.AddMinutes(1), 1, "OP20", "R-A", Judgement.Ng, CodeValue(2, 2, StatusVerdict.Ng))
        };
        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = records,
            UseRecordCapturedRevision = false
        });

        Assert.Equal(1, result.Metrics.NewDefects);
        Assert.Equal(1, result.Metrics.VerdictChangedCount);
        var changed = Assert.Single(result.ChangedRecords);
        Assert.Equal(1, changed.RecordId);
        Assert.Equal(ConfigurationBacktestOutcome.OkToNg, changed.Outcome);
        Assert.Equal(ConfigurationBacktestVerdictTokens.Ok, changed.Tags.Single().OldVerdict);
        Assert.Equal(ConfigurationBacktestVerdictTokens.Ng, changed.Tags.Single().NewVerdict);
        Assert.Contains(result.Changes, c => c.Category == "StatusCodeMap" && c.Field == "StatusCodeMapJson");
        Assert.Equal(0, result.Metrics.OriginalMismatchCount);
    }

    // ---------- 4. 型号配方修改 ----------

    [Fact]
    public async Task Recipe_limit_change_only_affects_matching_model_and_filters_by_recipe_and_workorder()
    {
        var service = await CreateServiceAsync();
        var recipeA = new Recipe
        {
            Id = 1,
            Code = "R-A",
            Name = "A100",
            Enabled = true,
            Limits = [new RecipeLimit { Id = 11, RecipeId = 1, TagId = 301, UpperLimit = 20 }]
        };
        var recipeB = new Recipe { Id = 2, Code = "R-B", Name = "B200", Enabled = true };
        var baseSnapshot = new AppConfigurationSnapshot
        {
            Version = 1,
            Stations = [StationWith(1, "OP10", Tag(301, "压力", 0, 20))],
            Recipes = [recipeA, recipeB],
            ActiveRecipe = recipeA
        };
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("recipe:1:301:UpperLimit", "18")]);

        var records = new List<CollectRecord>
        {
            Record(1, T0, 1, "OP10", "R-A", Judgement.Ok, Value(301, "压力", 19, 19)),
            Record(2, T0.AddMinutes(1), 1, "OP10", "R-B", Judgement.Ok, Value(301, "压力", 19, 19))
        };
        records[0].WorkOrderId = 5;
        records[1].WorkOrderId = 6;

        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = records,
            WorkOrderId = 5,
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, result.Metrics.SampleCount);
        var changed = Assert.Single(result.ChangedRecords);
        Assert.Equal(1, changed.RecordId);
        Assert.Equal("R-A", changed.RecipeCode);
        Assert.Equal(ConfigurationBacktestOutcome.OkToNg, changed.Outcome);
        Assert.Contains(result.Changes, c => c.Category == "Recipe" && c.Field == "UpperLimit" && c.Before == "20" && c.After == "18");

        // 型号筛选：R-B 不受影响。
        var recipeBResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = records,
            RecipeCode = "R-B",
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, recipeBResult.Metrics.SampleCount);
        Assert.Equal(0, recipeBResult.Metrics.VerdictChangedCount);
        Assert.Equal(0, recipeBResult.Metrics.NewDefects);

        // 时间范围筛选。
        var timeFiltered = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = records,
            From = T0.AddSeconds(-1),
            To = T0.AddSeconds(1),
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, timeFiltered.Metrics.SampleCount);
        Assert.Equal(1, timeFiltered.ChangedRecords.Single().RecordId);
    }

    // ---------- 5. 曲线判据修改 ----------

    [Fact]
    public async Task Curve_criterion_change_recomputes_waveform_verdict_and_missing_curve_data_is_unbacktestable()
    {
        var service = await CreateServiceAsync();
        var station = StationWith(1, "OP30");
        var curve = new CurveDefinition
        {
            Id = 401,
            StationId = 1,
            Code = "CURVE1",
            Name = "压力曲线",
            PointCount = 100,
            PositionIndex = 0,
            Enabled = true,
            Series =
            [
                new CurveSeries { Id = 1, CurveDefinitionId = 401, Name = "位移", Role = SeriesRole.X },
                new CurveSeries { Id = 2, CurveDefinitionId = 401, Name = "压力", Role = SeriesRole.Y }
            ],
            Criteria =
            [
                new CurveCriterion { Id = 501, CurveDefinitionId = 401, SeriesName = "", Enabled = true, PeakMax = 50 }
            ]
        };
        station.Curves.Add(curve);
        var baseSnapshot = Snapshot(station);
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("curve:401:501:PeakMax", "70")]);

        var record = Record(1, T0, 1, "OP30", "R-A", Judgement.Ng);
        record.Curves.Add(new CurveRecord
        {
            CurveDefinitionId = 401,
            CurveCode = "CURVE1",
            CurveName = "压力曲线",
            PositionIndex = 0,
            PointCount = 100,
            Features =
            [
                new CurveFeature { SeriesName = "压力", Role = SeriesRole.Y, Peak = 60, PointCount = 100 }
            ]
        });

        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = [record],
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, result.Metrics.FixedDefects);
        Assert.Equal(1, result.Metrics.VerdictChangedCount);
        var changed = Assert.Single(result.ChangedRecords);
        Assert.Equal(ConfigurationBacktestOutcome.NgToOk, changed.Outcome);
        var curveResult = Assert.Single(changed.Curves);
        Assert.Equal("CURVE1", curveResult.CurveCode);
        Assert.Equal(ConfigurationBacktestVerdictTokens.Ng, curveResult.OldVerdict);
        Assert.Equal(ConfigurationBacktestVerdictTokens.Ok, curveResult.NewVerdict);
        Assert.Contains("峰值", curveResult.OldReason);
        Assert.Contains(result.Changes, c => c.Category == "CurveCriteria" && c.Field == "PeakMax" && c.Before == "50" && c.After == "70");

        var missingCurve = Record(2, T0.AddMinutes(1), 1, "OP30", "R-A", Judgement.Ok);
        var missingResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = [missingCurve],
            UseRecordCapturedRevision = false
        });
        var unable = Assert.Single(missingResult.UnbacktestableRecords);
        Assert.Contains(ConfigurationBacktestUnbacktestableReason.MissingCurveData, unable.UnbacktestableReasons);
        Assert.Contains("历史曲线数据缺失", unable.ChangeReason);
        Assert.Contains("CURVE1", string.Join("；", unable.UnbacktestableDetails));
    }

    // ---------- 6. 计算点位表达式修改 与 依赖点位缺失 ----------

    [Fact]
    public async Task Computed_expression_change_recalculates_dependencies_and_missing_dependency_is_unbacktestable()
    {
        var service = await CreateServiceAsync();
        var computed = Tag(
            603,
            "差值",
            upper: 25,
            source: TagDataSource.Computed,
            expression: "A + B",
            purpose: TagPurpose.QualityMeasurement);
        var baseSnapshot = Snapshot(
            StationWith(
                1,
                "OP10",
                Tag(601, "A", upper: 100),
                Tag(602, "B", upper: 100),
                computed));
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("tag:603:Expression", "A - B")]);
        Assert.Contains(candidate.Stations[0].Tags, t => t.Id == 603 && t.Expression == "A - B");

        var record = Record(
            1,
            T0,
            1,
            "OP10",
            "R-A",
            Judgement.Ng,
            Value(601, "A", 20, 20),
            Value(602, "B", 10, 10),
            Value(603, "差值", 30, 30));
        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = [record],
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, result.Metrics.FixedDefects);
        var changed = Assert.Single(result.ChangedRecords);
        Assert.Equal(ConfigurationBacktestOutcome.NgToOk, changed.Outcome);
        Assert.Contains(changed.Tags, t => t.TagName == "差值" && t.OldVerdict == ConfigurationBacktestVerdictTokens.Ng && t.NewVerdict == ConfigurationBacktestVerdictTokens.Ok);
        Assert.Contains(result.Changes, c => c.Category == "ComputedExpression" && c.Field == "Expression" && c.Before == "A + B" && c.After == "A - B");

        // 历史记录缺少依赖点位 B（但保留了计算点位的历史行）→ 依赖点位缺失，无法回测。
        var missingDependency = Record(
            2,
            T0.AddMinutes(1),
            1,
            "OP10",
            "R-A",
            Judgement.Ng,
            Value(601, "A", 20, 20),
            Value(603, "差值", null, null, quality: DataQuality.Invalid));
        var missingResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = [missingDependency],
            UseRecordCapturedRevision = false
        });
        var unable = Assert.Single(missingResult.UnbacktestableRecords);
        Assert.Contains(ConfigurationBacktestUnbacktestableReason.MissingDependency, unable.UnbacktestableReasons);
        Assert.Contains("依赖点位缺失", unable.ChangeReason);
        Assert.Contains("B", string.Join("；", unable.UnbacktestableDetails));
    }

    // ---------- 7. 新增点位缺历史数据无法回测 + 原配置与实际差异可追查 ----------

    [Fact]
    public async Task Added_point_marks_missing_historical_tag_data_and_original_mismatch_is_traceable()
    {
        var service = await CreateServiceAsync();
        var baseStation = StationWith(1, "OP10", Tag(701, "压力", 0, 20));
        var baseSnapshot = Snapshot(baseStation);
        var candidateStation = StationWith(1, "OP10", Tag(701, "压力", 0, 20), Tag(702, "新增测量", 0, 10));
        var candidateSnapshot = Snapshot(candidateStation);

        // 记录 1：候选新增点位 702 无历史数据 → 无法回测。
        var recordMissingNewTag = Record(1, T0, 1, "OP10", "R-A", Judgement.Ok, Value(701, "压力", 15, 15));
        var addedResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidateSnapshot,
            Samples = [recordMissingNewTag],
            UseRecordCapturedRevision = false
        });
        var unable = Assert.Single(addedResult.UnbacktestableRecords);
        Assert.Contains(ConfigurationBacktestUnbacktestableReason.MissingHistoricalTagData, unable.UnbacktestableReasons);
        Assert.Contains("新增测量", string.Join("；", unable.UnbacktestableDetails));
        Assert.Contains(addedResult.Changes, c => c.Category == "PointStructure" && c.ChangeKind == "Added");

        // 记录 2：实际 NG 由流程异常导致（结果码 8），原配置复算为合格 → 差异逐条可追查。
        var processAbnormal = Record(2, T0.AddMinutes(1), 1, "OP10", "R-A", Judgement.Ng, Value(701, "压力", 15, 15));
        processAbnormal.ResultCode = ResultCodes.ProcessAbnormal;
        var mismatchResult = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = baseSnapshot,
            Samples = [processAbnormal],
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, mismatchResult.Metrics.OriginalMismatchCount);
        Assert.Equal(0.0, mismatchResult.Metrics.OriginalConsistencyRate, 3);
        var mismatch = Assert.Single(mismatchResult.OriginalMismatchRecords);
        Assert.False(mismatch.OriginalMatchesActual);
        Assert.Contains("流程异常", mismatch.ActualMismatchReason);
        Assert.Equal(ConfigurationBacktestVerdict.Ok, mismatch.OriginalVerdict);
        // 同一配置新配置复算也为合格，说明差异只来自历史实际判定的非质量原因。
        Assert.Equal(ConfigurationBacktestVerdict.Ok, mismatch.NewVerdict);
    }

    // ---------- 8. 原配置优先按记录采集时绑定的修订还原 ----------

    [Fact]
    public async Task Record_captured_revision_is_used_for_original_verdict_when_available()
    {
        var db = await DbAsync();
        var historicalTag = Tag(801, "压力", 0, 18);
        var historicalSnapshot = new AppConfigurationSnapshot
        {
            Version = 7,
            ConfigurationRevisionId = 77,
            Stations = [StationWith(1, "OP10", historicalTag)]
        };
        db.ConfigurationRevisions.Add(new ConfigurationRevision
        {
            Id = 77,
            ConfigVersion = 7,
            CreatedAt = T0.AddDays(-1),
            UserName = "engineer",
            Reason = "历史版本",
            Action = "UpdateStation",
            EntityType = "Station",
            Status = ConfigurationVersionState.Published,
            SnapshotJson = ConfigurationSnapshotJson.Serialize(historicalSnapshot)
        });
        await db.SaveChangesAsync();

        var service = await CreateServiceAsync();
        var baseSnapshot = new AppConfigurationSnapshot
        {
            Version = 8,
            Stations = [StationWith(1, "OP10", Tag(801, "压力", 0, 20))]
        };
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("tag:801:UpperLimit", "19")]);
        var record = Record(1, T0, 1, "OP10", "R-A", Judgement.Ng, Value(801, "压力", 18.5, 18.5));
        record.ConfigurationRevisionId = 77;

        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            Samples = [record],
            UseRecordCapturedRevision = true
        });

        Assert.Equal(1, result.RecordsUsingCapturedRevision);
        Assert.Equal(0, result.RecordsUsingBaseSnapshot);
        var changed = Assert.Single(result.ChangedRecords);
        Assert.Equal(ConfigurationBacktestVerdict.Ng, changed.OriginalVerdict);
        Assert.Equal(ConfigurationBacktestVerdict.Ok, changed.NewVerdict);
        Assert.Equal(ConfigurationBacktestOutcome.NgToOk, changed.Outcome);
        Assert.True(changed.OriginalMatchesActual);
        Assert.Equal(77, changed.OriginalConfigurationRevisionId);
        Assert.Equal(0, result.Metrics.OriginalMismatchCount);
    }

    // ---------- 9. 快速调整参数列表覆盖全部支持类型并有校验 ----------

    [Fact]
    public void Candidate_builder_lists_and_applies_all_supported_parameter_types()
    {
        var station = StationWith(
            1,
            "OP10",
            Tag(901, "压力", 0, 20),
            Tag(902, "差值", upper: 10, source: TagDataSource.Computed, expression: "压力 * 2"),
            Tag(903, "视觉", mode: TagEvaluationMode.StatusCodeMap, purpose: TagPurpose.DiscreteResult,
                dataType: PlcDataType.Int32, statusMap: "[]"));
        station.Curves.Add(new CurveDefinition
        {
            Id = 910,
            StationId = 1,
            Code = "C1",
            Name = "曲线",
            Enabled = true,
            Criteria = [new CurveCriterion { Id = 911, CurveDefinitionId = 910, Enabled = true, PeakMax = 50 }]
        });
        var recipe = new Recipe
        {
            Id = 920,
            Code = "R-A",
            Name = "A100",
            Enabled = true,
            Limits = [new RecipeLimit { Id = 921, RecipeId = 920, TagId = 901, UpperLimit = 20 }]
        };
        var snapshot = new AppConfigurationSnapshot
        {
            Version = 1,
            Stations = [station],
            Recipes = [recipe],
            ActiveRecipe = recipe
        };

        var parameters = ConfigurationBacktestCandidateBuilder.ListParameters(snapshot);
        Assert.Contains(parameters, p => p.Key == "tag:901:UpperLimit" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryLimit);
        Assert.Contains(parameters, p => p.Key == "tag:901:Scale" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryConversion);
        Assert.Contains(parameters, p => p.Key == "tag:901:CalibrationJson" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryCalibration);
        Assert.Contains(parameters, p => p.Key == "tag:903:StatusCodeMapJson" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryStatusCodeMap);
        Assert.Contains(parameters, p => p.Key == "tag:902:Expression" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryExpression);
        Assert.Contains(parameters, p => p.Key == "recipe:920:901:UpperLimit" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryRecipeLimit);
        Assert.Contains(parameters, p => p.Key == "curve:910:911:PeakMax" && p.Category == ConfigurationBacktestCandidateBuilder.CategoryCurveCriterion);

        var calibrationJson = TagCalibration.ToJson(
            TagCalibrationMode.LinearFit,
            [new CalibrationPoint(0, 0), new CalibrationPoint(10, 20)]);
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(snapshot,
        [
            new ConfigurationBacktestOverride("tag:901:UpperLimit", "19"),
            new ConfigurationBacktestOverride("tag:901:Scale", "2"),
            new ConfigurationBacktestOverride("tag:901:Offset", "0.5"),
            new ConfigurationBacktestOverride("tag:901:CalibrationJson", calibrationJson),
            new ConfigurationBacktestOverride("tag:903:StatusCodeMapJson", "[{\"code\":\"1\",\"displayName\":\"OK\",\"verdict\":0,\"color\":\"green\"}]"),
            new ConfigurationBacktestOverride("tag:902:Expression", "压力 / 2"),
            new ConfigurationBacktestOverride("recipe:920:901:UpperLimit", "18"),
            new ConfigurationBacktestOverride("curve:910:911:PeakMax", "70")
        ]);

        var candidateTag = candidate.Stations[0].Tags.Single(t => t.Id == 901);
        Assert.Equal(19, candidateTag.UpperLimit);
        Assert.Equal(2, candidateTag.Scale);
        Assert.Equal(0.5, candidateTag.Offset);
        Assert.Equal(calibrationJson, candidateTag.CalibrationJson);
        Assert.Equal("压力 / 2", candidate.Stations[0].Tags.Single(t => t.Id == 902).Expression);
        Assert.Equal(18, candidate.Recipes.Single(r => r.Id == 920).Limits.Single(l => l.TagId == 901).UpperLimit);
        Assert.Equal(70, candidate.Stations[0].Curves.Single(c => c.Id == 910).Criteria.Single(c => c.Id == 911).PeakMax);
        Assert.Equal(20, snapshot.Stations[0].Tags.Single(t => t.Id == 901).UpperLimit); // 原快照不被修改

        Assert.Throws<ArgumentException>(() =>
            ConfigurationBacktestCandidateBuilder.ApplyOverrides(snapshot,
                [new ConfigurationBacktestOverride("tag:901:UpperLimit", "不是数字")]));
        Assert.Throws<ArgumentException>(() =>
            ConfigurationBacktestCandidateBuilder.ApplyOverrides(snapshot,
                [new ConfigurationBacktestOverride("tag:901:CalibrationJson", "{\"mode\":0,\"points\":[{\"raw\":0,\"eng\":1}]}")]));
        Assert.Throws<ArgumentException>(() =>
            ConfigurationBacktestCandidateBuilder.ApplyOverrides(snapshot,
                [new ConfigurationBacktestOverride("tag:902:Expression", "UnknownTag + 1")]));
    }

    // ---------- 10. 运行库跨月/筛选只读查询 ----------

    [Fact]
    public async Task Runtime_query_reads_tags_curves_features_across_month_db_with_filters()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("runtime");
        var factory = new RuntimeDbFactory(root);
        var configDb = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));

        await using (var db = factory.Open("202611"))
        {
            var session = new PalletSession
            {
                SerialNo = "SN-Q1",
                PalletCode = "P-Q1",
                StartTime = new DateTime(2026, 11, 10, 8, 0, 0),
                Status = SessionStatus.Closed,
                Judgement = Judgement.Ok
            };
            db.PalletSessions.Add(session);
            await db.SaveChangesAsync();

            var recordA = new CollectRecord
            {
                PalletSessionId = session.Id,
                SerialNo = "SN-Q1",
                PalletCode = "P-Q1",
                StationId = 1,
                StationCode = "OP10",
                TriggerTime = new DateTime(2026, 11, 10, 8, 0, 0),
                CompleteTime = new DateTime(2026, 11, 10, 8, 0, 1),
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                RecipeCode = "R-A",
                WorkOrderId = 5,
                WorkOrderCodeSnapshot = "WO-005"
            };
            recordA.TagValues.Add(new TagValue
            {
                TagId = 901,
                TagName = "压力",
                DataType = PlcDataType.Float,
                RawValue = 19.5,
                ConvertedValue = 19.5,
                NumericValue = 19.5,
                Scale = 1,
                Offset = 0,
                LimitSource = LimitSources.TagDefault,
                Quality = DataQuality.Normal
            });
            var curveRecord = new CurveRecord
            {
                CurveDefinitionId = 910,
                CurveCode = "C1",
                CurveName = "曲线",
                PointCount = 100,
                PositionIndex = 0
            };
            curveRecord.Features.Add(new CurveFeature
            {
                SeriesName = "压力",
                Role = SeriesRole.Y,
                Peak = 10,
                PointCount = 100
            });
            recordA.Curves.Add(curveRecord);

            var recordB = new CollectRecord
            {
                PalletSessionId = session.Id,
                SerialNo = "SN-Q2",
                PalletCode = "P-Q2",
                StationId = 2,
                StationCode = "OP20",
                TriggerTime = new DateTime(2026, 11, 11, 8, 0, 0),
                CompleteTime = new DateTime(2026, 11, 11, 8, 0, 1),
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                RecipeCode = "R-B",
                WorkOrderId = 6,
                WorkOrderCodeSnapshot = "WO-006"
            };
            db.CollectRecords.AddRange(recordA, recordB);
            await db.SaveChangesAsync();
        }

        var queries = new RuntimeQueryService(factory);
        var curves = new CurveFileStore(workspace.Path("curves"));
        var sessions = new ActiveSessionStore(configDb);
        var store = new RuntimeStore(factory, curves, sessions, queries);

        var all = await store.QueryForConfigBacktestAsync(new ConfigurationBacktestQuery(
            new DateTime(2026, 11, 1), new DateTime(2026, 11, 30, 23, 59, 59)));
        Assert.Equal(2, all.Count);
        Assert.All(all, row => Assert.Equal("202611", row.MonthKey));
        var loadedA = all.Single(r => r.Record.SerialNo == "SN-Q1").Record;
        Assert.Single(loadedA.TagValues);
        Assert.Equal(19.5, loadedA.TagValues.Single().RawValue);
        Assert.Equal(10, loadedA.Curves.Single().Features.Single().Peak);

        var byRecipe = await store.QueryForConfigBacktestAsync(new ConfigurationBacktestQuery(
            new DateTime(2026, 11, 1), new DateTime(2026, 11, 30, 23, 59, 59), RecipeCode: "R-A"));
        Assert.Equal("SN-Q1", Assert.Single(byRecipe).Record.SerialNo);

        var byStation = await store.QueryForConfigBacktestAsync(new ConfigurationBacktestQuery(
            new DateTime(2026, 11, 1), new DateTime(2026, 11, 30, 23, 59, 59), StationId: 2));
        Assert.Equal("SN-Q2", Assert.Single(byStation).Record.SerialNo);

        var byWorkOrder = await store.QueryForConfigBacktestAsync(new ConfigurationBacktestQuery(
            new DateTime(2026, 11, 1), new DateTime(2026, 11, 30, 23, 59, 59), WorkOrderId: 5));
        Assert.Equal("SN-Q1", Assert.Single(byWorkOrder).Record.SerialNo);

        var byTime = await store.QueryForConfigBacktestAsync(new ConfigurationBacktestQuery(
            new DateTime(2026, 11, 11, 0, 0, 0), new DateTime(2026, 11, 11, 23, 59, 59)));
        Assert.Equal("SN-Q2", Assert.Single(byTime).Record.SerialNo);

        // 端到端：服务通过运行库查询 + 候选限值修改完成回测。
        var configRepo = new ConfigRepository(configDb, TestDatabase.FactoryFor(configDb), store);
        var service = new ConfigurationBacktestService(configRepo, store);
        var baseSnapshot = Snapshot(StationWith(1, "OP10", Tag(901, "压力", 0, 20)));
        var candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(
            baseSnapshot,
            [new ConfigurationBacktestOverride("tag:901:UpperLimit", "19")]);
        var result = await service.RunAsync(new ConfigurationBacktestRequest
        {
            BaseSnapshot = baseSnapshot,
            CandidateSnapshot = candidate,
            From = new DateTime(2026, 11, 1),
            To = new DateTime(2026, 11, 30, 23, 59, 59),
            RecipeCode = "R-A",
            UseRecordCapturedRevision = false
        });
        Assert.Equal(1, result.Metrics.SampleCount);
        Assert.Equal(1, result.Metrics.NewDefects);
        Assert.Equal("SN-Q1", Assert.Single(result.ChangedRecords).SerialNo);
        await configDb.DisposeAsync();
    }
}
