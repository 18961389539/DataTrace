using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Snapshots;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Plc.Codec;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>任务 08：旧产品位显式迁移、点位明细快照、限值来源、历史样本重算与旧快照兼容。</summary>
public class MeasurementTraceabilityAcceptanceTests
{
    private static Station BuildStation()
    {
        var station = new Station
        {
            Id = 10,
            Code = "ST010",
            Name = "测试工站",
            PositionCount = 2,
            IsFirstStation = true,
            Tags =
            [
                new TagDefinition { Id = 1, Name = "负倍率", PositionIndex = 1, Address = "D100", DataType = PlcDataType.Float, Scale = -2, Offset = 10, LowerLimit = 5, UpperLimit = 7, Unit = "mm" },
                new TagDefinition { Id = 2, Name = "显示相同A", PositionIndex = 1, Address = "D102", DataType = PlcDataType.Float, Scale = 2, Offset = 0, LowerLimit = 3, UpperLimit = 5, Unit = "mm" },
                new TagDefinition { Id = 3, Name = "显示相同B", PositionIndex = 1, Address = "D104", DataType = PlcDataType.Float, Scale = 1, Offset = 0, LowerLimit = 3, UpperLimit = 5, Unit = "mm" },
                new TagDefinition { Id = 4, Name = "边界", PositionIndex = 1, Address = "D106", DataType = PlcDataType.Float, Scale = 1, Offset = 0, LowerLimit = 4, UpperLimit = 4, Unit = "mm" },
                new TagDefinition { Id = 5, Name = "缺测", PositionIndex = 1, Address = "D108", DataType = PlcDataType.Float, Scale = 1, Offset = 0, LowerLimit = 0, UpperLimit = 10, IsRequired = true, Unit = "mm" },
                new TagDefinition { Id = 6, Name = "无效", PositionIndex = 1, Address = "D110", DataType = PlcDataType.Float, Scale = 1, Offset = 0, LowerLimit = 0, UpperLimit = 10, Unit = "mm" },
                new TagDefinition { Id = 7, Name = "第二产品位点位", PositionIndex = 2, Address = "D112", DataType = PlcDataType.Float, Scale = 1, Offset = 0, LowerLimit = 0, UpperLimit = 10, IsRequired = true, Unit = "mm" }
            ]
        };
        return station;
    }

    [Fact]
    public void Quality_evaluation_records_raw_scale_offset_converted_limit_source_and_rule()
    {
        var station = BuildStation();
        var recipe = new Recipe
        {
            Id = 20,
            Code = "R1",
            Name = "型号R1",
            Enabled = true,
            Limits = [new RecipeLimit { TagId = 1, LowerLimit = 5, UpperLimit = 6 }]
        };
        var decoded = new DecodedStationSample
        {
            Occupied = [true, true, false],
            Curves = new Dictionary<(int, int), DecodedCurveSeries>(),
            Tags = new Dictionary<int, DecodedTagSample>
            {
                [1] = new(6, null, true, false, 2), // raw 2 * -2 + 10 = 6
                [2] = new(4, null, true, false, 2), // raw 2 * 2 = 4
                [3] = new(4, null, true, false, 4), // raw 4 * 1 = 4，显示值与 tag2 相同但原值不同
                [4] = new(4, null, true, false, 4), // 边界相等 -> OK
                [5] = new(null, null, false, false, null), // 缺测
                [6] = new(double.NaN, null, true, false, double.NaN) // 无效数据
            }
        };
        var frozen = new Dictionary<int, TagLimits>
        {
            [2] = new TagLimits(3, 5, null, null, null)
        };
        var state = QualityEvaluator.Evaluate(station, decoded, recipe, frozen);

        var neg = state.TagValues.Single(x => x.TagId == 1);
        Assert.Equal(2, neg.RawValue);
        Assert.Equal(-2, neg.Scale);
        Assert.Equal(10, neg.Offset);
        Assert.Equal(6, neg.ConvertedValue);
        Assert.Equal(LimitSources.RecipeOverride, neg.LimitSource);
        Assert.Equal("InSpec", neg.MatchedRule);
        Assert.Equal(RuleExplanation.DefaultRuleVersion, neg.RuleVersion);
        Assert.False(neg.IsOutOfLimit);

        var sameA = state.TagValues.Single(x => x.TagId == 2);
        var sameB = state.TagValues.Single(x => x.TagId == 3);
        Assert.Equal(sameA.NumericValue, sameB.NumericValue);
        Assert.NotEqual(sameA.RawValue, sameB.RawValue);
        Assert.Equal(LimitSources.FrozenSnapshot, sameA.LimitSource);
        Assert.Equal(LimitSources.TagDefault, sameB.LimitSource);

        var boundary = state.TagValues.Single(x => x.TagId == 4);
        Assert.Equal(4, boundary.NumericValue);
        Assert.False(boundary.IsOutOfLimit);
        Assert.Equal("InSpec", boundary.MatchedRule);

        var missing = state.TagValues.Single(x => x.TagId == 5);
        Assert.True(missing.IsOutOfLimit);
        Assert.Null(missing.NumericValue);
        Assert.Equal("Required", missing.MatchedRule);
        Assert.True(state.ValidationError);

        var invalid = state.TagValues.Single(x => x.TagId == 6);
        Assert.True(invalid.IsOutOfLimit);
        Assert.Equal("NonFinite", invalid.MatchedRule);
        Assert.False(state.QualityRejected);
        Assert.True(state.ValidationError);

        // 第二产品位空位：不产生点位行，区别于有料但缺测。
        Assert.DoesNotContain(state.TagValues, x => x.PositionIndex == 2);
        Assert.False(state.Positions[2].Occupied);
    }

    [Fact]
    public void Value_codec_keeps_raw_value_separate_from_converted_value()
    {
        var raw = ValueCodec.DecodeRawNumeric(ValueCodec.EncodeFloat(2f, FloatWordOrder.ABCD), PlcDataType.Float, FloatWordOrder.ABCD);
        Assert.Equal(2d, raw);
        Assert.Equal(-3d, ValueCodec.ApplyConversion(raw, -2, 1));
    }

    [Fact]
    public async Task Recipe_recalculation_reports_ok_to_ng_ng_to_ok_and_undetermined_without_touching_history()
    {
        var workspace = new TempWorkspace();
        var path = workspace.Path("config.db");
        await using var db = await TestDatabase.CreateConfigAsync(path);
        db.SystemSettings.Add(new SystemSettings { ScanIntervalMs = 100, RetentionYears = 5, CollectEnabled = false });
        db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
        db.PlcConnections.Add(new PlcConnection
        {
            Name = "PLC",
            Brand = PlcBrand.Simulator,
            Heartbeat = new HeartbeatSettings { Address = "D0", Enabled = true, IntervalMs = 500 },
            Stations =
            [
                new Station
                {
                    Code = "ST010", Name = "工站", Sequence = 10, PositionCount = 1,
                    TriggerAddress = "D1000", PalletCodeAddress = "D1010",
                    Tags = [new TagDefinition { Name = "压力", PositionIndex = 1, Address = "D1100", DataType = PlcDataType.Float, LowerLimit = 0, UpperLimit = 10 }]
                }
            ]
        });
        await db.SaveChangesAsync();
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var oldSnapshot = ConfigurationCandidateFactory.Clone(await repo.GetSnapshotAsync());
        var stationId = oldSnapshot.Stations.Single().Id;
        var tagId = oldSnapshot.Stations.Single().Tags.Single().Id;
        var newSnapshot = ConfigurationCandidateFactory.WithTag(
            oldSnapshot,
            new TagDefinition
            {
                Id = tagId,
                StationId = stationId,
                Name = "压力",
                PositionIndex = 1,
                Address = "D1100",
                DataType = PlcDataType.Float,
                LowerLimit = 0,
                UpperLimit = 5
            });

        CollectRecord Sample(long id, double? value)
        {
            var record = new CollectRecord
            {
                Id = id,
                StationId = stationId,
                StationCode = "ST010",
                PalletCode = $"P{id}",
                SerialNo = $"S{id}",
                TriggerTime = new DateTime(2026, 12, 1, 8, 0, 0),
                TriggerTimeUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                RecipeCode = "R1",
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok
            };
            record.TagValues.Add(new TagValue
            {
                TagId = tagId,
                TagName = "压力",
                PositionIndex = 1,
                NumericValue = value,
                RawValue = value,
                Scale = 1,
                Offset = 0,
                ConvertedValue = value
            });
            return record;
        }

        var samples = new[] { Sample(1, 8), Sample(2, 4), Sample(3, null) };
        var service = new RecipeRecalculationService(repo);
        var result = await service.RecalculateAsync(new RecipeRecalculationRequest(
            DraftId: 77,
            CandidateSnapshot: newSnapshot,
            BaseSnapshot: oldSnapshot,
            CreatedBy: "alice",
            Samples: samples));

        Assert.Equal(3, result.SampleCount);
        Assert.Equal(1, result.OkToNg);
        Assert.Equal(0, result.NgToOk);
        Assert.Equal(1, result.Undetermined);
        Assert.Equal(1, result.UnchangedOk);
        Assert.Contains(result.AffectedPoints, x => x.TagId == tagId && x.NewLimits == "[0, 5]");
        Assert.False(result.HistoricalRecordsModified);
        Assert.False(result.MesMessagesModified);
        Assert.Equal(8, samples[0].TagValues.Single().NumericValue);
        Assert.Equal(Judgement.Ok, samples[0].Judgement);
        var saved = await repo.GetLatestRecipeRecalculationAsync(77);
        Assert.NotNull(saved);
        Assert.Equal(1, saved!.OkToNg);
        Assert.Equal(1, saved.Undetermined);
        Assert.Contains("OK→NG", saved.ResultsJson);
    }

    [Fact]
    public void Old_snapshot_missing_new_fields_is_marked_unrecorded_and_corrupted_snapshot_is_rejected()
    {
        var point = new JudgmentPointSnapshot
        {
            TagId = 1,
            StationId = 10,
            StationCode = "ST010",
            Name = "压力",
            Address = "D1100",
            DataType = PlcDataType.Float,
            Scale = 1,
            Offset = 0,
            Unit = "bar",
            Decimals = 2,
            Purpose = TagPurpose.QualityMeasurement,
            Source = TagDataSource.Plc,
            LimitSource = LimitSources.TagDefault,
            RuleVersion = RuleExplanation.DefaultRuleVersion
        };
        var snapshot = JudgmentSnapshot.Create(
            "R1", "型号", null, "recipe:v1", 1, null, [point],
            EvaluationParameterDefaults.Create(), DateTimeOffset.UtcNow);
        Assert.Empty(snapshot.GetUnrecordedFields());

        // 模拟旧版 JSON：缺少后来新增的限值来源与规则版本字段。
        var json = System.Text.Json.JsonSerializer.Serialize(snapshot);
        json = System.Text.RegularExpressions.Regex.Replace(json, "\"limitSource\"\\s*:\\s*\"[^\"]*\"\\s*,?", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        json = System.Text.RegularExpressions.Regex.Replace(json, "\"ruleVersion\"\\s*:\\s*\"[^\"]*\"\\s*,?", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var old = JudgmentSnapshot.FromJson(json);
        Assert.NotNull(old);
        Assert.Contains("限值来源", old!.GetUnrecordedFields());
        Assert.Contains("规则版本", old.GetUnrecordedFields());
        Assert.True(old.TryValidate(verifyHash: false, out _));

        Assert.Null(JudgmentSnapshot.FromJson("{not-json"));
        var corrupted = snapshot with { ContentHash = "bad" };
        Assert.False(corrupted.TryValidate(out var error));
        Assert.Contains("指纹", error);
    }
}
