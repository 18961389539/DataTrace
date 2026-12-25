using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Snapshots;

namespace DataTrace.Tests;

public class JudgmentSnapshotTests
{
    private static JudgmentPointSnapshot Point(int tagId, string name = "压力", double? upper = 20) => new()
    {
        TagId = tagId,
        StationId = 10,
        StationCode = "ST010",
        Name = name,
        Address = "D100",
        Unit = "kN",
        Decimals = 2,
        Scale = 0.01,
        MinRange = 0,
        MaxRange = 50,
        ParticipatesInQuality = true,
        ParticipatesInSpc = true,
        ParticipatesInAlarm = true,
        Source = Domain.Enums.TagDataSource.Plc,
        UpperLimit = upper,
        LowerLimit = 0
    };

    [Fact]
    public void Snapshot_contains_all_frozen_fields_and_is_tamper_evident()
    {
        var collectedAt = new DateTimeOffset(2026, 10, 8, 2, 3, 4, TimeSpan.Zero);
        var parameters = new Dictionary<string, string> { ["spc.rules.controlSigma"] = "3", ["limits.boundary"] = "closed" };
        var snapshot = JudgmentSnapshot.Create(
            "MODEL-A", "型号A", "A100", "config:3;revision:9;recipe:MODEL-A", 3, 9,
            [Point(2), Point(1, "温度", 80)],
            parameters,
            collectedAt,
            softwareVersion: "1.1.0+test",
            curveTemplateVersion: "curve-baseline-v1:abc",
            algorithmVersion: EvaluationVersions.Evaluator,
            spcRuleVersion: EvaluationVersions.SpcRules);

        Assert.Equal(EvaluationVersions.SnapshotSchema, snapshot.SchemaVersion);
        Assert.Equal("MODEL-A", snapshot.RecipeCode);
        Assert.Equal("config:3;revision:9;recipe:MODEL-A", snapshot.RecipeVersion);
        Assert.Equal(3, snapshot.ConfigVersion);
        Assert.Equal(9, snapshot.ConfigurationRevisionId);
        Assert.Equal(["1", "2"], snapshot.Points.Select(p => p.TagId.ToString()).ToArray());
        Assert.Equal("1.1.0+test", snapshot.SoftwareVersion);
        Assert.Equal("curve-baseline-v1:abc", snapshot.CurveTemplateVersion);
        Assert.Equal(EvaluationVersions.SpcRules, snapshot.SpcRuleVersion);
        Assert.Equal(collectedAt, snapshot.CollectedAtUtc);
        Assert.Equal(64, snapshot.ContentHash.Length);
        Assert.True(snapshot.TryValidate(out var error));
        Assert.Null(error);

        var json = snapshot.ToCanonicalJson();
        var restored = JudgmentSnapshot.FromJson(json);
        Assert.NotNull(restored);
        Assert.True(restored!.TryValidate(out var jsonError));
        Assert.Null(jsonError);
        Assert.Equal(snapshot.ContentHash, restored.ContentHash);

        // 内容被改但指纹未更新：校验必须失败
        var tampered = restored with { Points = [restored.Points[0] with { UpperLimit = 999 }] };
        Assert.False(tampered.TryValidate(out var tamperError));
        Assert.Contains("指纹", tamperError);
    }

    [Fact]
    public void Snapshot_create_rejects_missing_required_metadata()
    {
        var at = new DateTimeOffset(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);
        Assert.Throws<Domain.ValueObjects.ValueObjectException>(() => JudgmentSnapshot.Create(
            "A", "A", null, "", 1, null, [Point(1)], new Dictionary<string, string>(), at, "1.0"));
        Assert.Throws<Domain.ValueObjects.ValueObjectException>(() => JudgmentSnapshot.Create(
            "A", "A", null, "v1", 1, null, [Point(1), Point(1)], new Dictionary<string, string>(), at, "1.0"));
    }

    [Fact]
    public void Session_snapshot_v5_embeds_judgment_and_thaws_for_later_stations()
    {
        var recipe = new Recipe { Id = 1, Code = "MODEL-A", Name = "型号A", Model = "A100", Enabled = true };
        var tag = new TagDefinition
        {
            Id = 11,
            StationId = 10,
            Name = "压力",
            Address = "D100",
            DataType = Domain.Enums.PlcDataType.Float,
            Length = 2,
            Scale = 0.01,
            Unit = "kN",
            Purpose = Domain.Enums.TagPurpose.QualityMeasurement,
            Source = Domain.Enums.TagDataSource.Plc,
            LowerLimit = 0,
            UpperLimit = 20,
            IsRequired = true,
            Enabled = true
        };
        var station = new Station
        {
            Id = 10,
            Code = "ST010",
            Name = "压装",
            Enabled = true,
            Tags = [tag],
            Curves = []
        };
        var config = new AppConfigurationSnapshot
        {
            Version = 3,
            ConfigurationRevisionId = 9,
            ConfigurationOperator = "engineer-li",
            ActiveRecipe = recipe,
            Recipes = [recipe],
            Stations = [station],
            PlcConnections = []
        };
        var collectedAt = new DateTimeOffset(2026, 10, 8, 1, 2, 3, TimeSpan.Zero);

        var json = SessionRecipe.Snapshot(config, null, collectedAt);
        using (var document = JsonDocument.Parse(json))
        {
            var root = document.RootElement;
            Assert.Equal(6, root.GetProperty("schemaVersion").GetInt32());
            var judgment = root.GetProperty("judgment");
            Assert.Equal(EvaluationVersions.SnapshotSchema, judgment.GetProperty("schemaVersion").GetString());
            Assert.Equal("MODEL-A", judgment.GetProperty("recipeCode").GetString());
            Assert.Equal("型号A", judgment.GetProperty("recipeName").GetString());
            Assert.Equal("config:3;revision:9;recipe:MODEL-A", judgment.GetProperty("recipeVersion").GetString());
            Assert.Equal("engineer-li", judgment.GetProperty("operator").GetString());
            Assert.Equal(collectedAt, judgment.GetProperty("generatedAtUtc").GetDateTimeOffset());
            Assert.Equal(EvaluationVersions.Evaluator, judgment.GetProperty("algorithmVersion").GetString());
            Assert.Equal(EvaluationVersions.SpcRules, judgment.GetProperty("spcRuleVersion").GetString());
            Assert.Equal("none", judgment.GetProperty("curveTemplateVersion").GetString());
            Assert.Equal(collectedAt, judgment.GetProperty("collectedAtUtc").GetDateTimeOffset());
            Assert.False(string.IsNullOrWhiteSpace(judgment.GetProperty("softwareVersion").GetString()));
            var point = judgment.GetProperty("points")[0];
            Assert.Equal("kN", point.GetProperty("unit").GetString());
            Assert.Equal(2, point.GetProperty("decimals").GetInt32());
            Assert.Equal(20, point.GetProperty("upperLimit").GetDouble());
            Assert.Equal((int)Domain.Enums.TagEvaluationMode.NumericRange, point.GetProperty("evaluationMode").GetInt32());
            Assert.True(point.GetProperty("participatesInQuality").GetBoolean());
            Assert.True(point.GetProperty("participatesInSpc").GetBoolean());
            Assert.Equal((int)Domain.Enums.TagDataSource.Plc, point.GetProperty("source").GetInt32());
            Assert.Equal(64, judgment.GetProperty("contentHash").GetString()!.Length);
            Assert.True(judgment.GetProperty("calculationParameters").TryGetProperty("spc.rules.version", out _));
        }

        var frozen = SessionRecipe.SelectFrozen(config, firstStation: false, frozenCode: "MODEL-A", snapshotJson: json);
        Assert.Equal(SessionRecipe.SelectionKind.Frozen, frozen.Kind);
        Assert.Null(frozen.Error);
        Assert.NotNull(frozen.FrozenLimits);
        Assert.Equal(20, frozen.FrozenLimits![11].Upper);
        Assert.NotNull(frozen.FrozenConfiguration);
        Assert.Null(frozen.FrozenBaseline);
    }

    [Fact]
    public void Snapshot_preserves_rules_after_recipe_modified_or_deleted()
    {
        var recipe = new Recipe { Id = 1, Code = "MODEL-A", Name = "型号A", Model = "A100", Enabled = true };
        var tag = new TagDefinition
        {
            Id = 11,
            StationId = 10,
            Name = "压力",
            Address = "D100",
            DataType = Domain.Enums.PlcDataType.Float,
            Length = 2,
            Scale = 0.01,
            Unit = "kN",
            Purpose = Domain.Enums.TagPurpose.QualityMeasurement,
            EvaluationMode = Domain.Enums.TagEvaluationMode.NumericRange,
            Source = Domain.Enums.TagDataSource.Plc,
            LowerLimit = 5,
            UpperLimit = 25,
            IsRequired = true,
            Enabled = true
        };
        var curve = new CurveDefinition
        {
            Id = 100,
            StationId = 10,
            Code = "PRESS-CURVE",
            Name = "压装力曲线",
            PointCount = 200,
            Enabled = true,
            Series = [new CurveSeries { Name = "Force", Role = Domain.Enums.SeriesRole.Y, Unit = "kN" }],
            Criteria = [new CurveCriterion { SeriesName = "Force", Enabled = true, PeakMin = 10, PeakMax = 30 }]
        };
        var station = new Station
        {
            Id = 10,
            Code = "ST010",
            Name = "压装",
            Enabled = true,
            Tags = [tag],
            Curves = [curve]
        };
        var originalConfig = new AppConfigurationSnapshot
        {
            Version = 3,
            ConfigurationRevisionId = 9,
            ConfigurationOperator = "op-zhang",
            ActiveRecipe = recipe,
            Recipes = [recipe],
            Stations = [station],
            PlcConnections = []
        };
        var json = SessionRecipe.Snapshot(originalConfig, null, new DateTimeOffset(2026, 10, 8, 1, 2, 3, TimeSpan.Zero));

        // 修改并删除当前配方
        var mutatedTag = new TagDefinition
        {
            Id = 11,
            StationId = 10,
            Name = "压力",
            Address = "D100",
            DataType = Domain.Enums.PlcDataType.Float,
            Length = 2,
            Scale = 0.01,
            Unit = "kN",
            Purpose = Domain.Enums.TagPurpose.QualityMeasurement,
            EvaluationMode = Domain.Enums.TagEvaluationMode.NumericRange,
            Source = Domain.Enums.TagDataSource.Plc,
            LowerLimit = 99,
            UpperLimit = 199,
            IsRequired = true,
            Enabled = true
        };
        var deletedRecipeConfig = new AppConfigurationSnapshot
        {
            Version = 4,
            ConfigurationRevisionId = 10,
            ActiveRecipe = null,
            Recipes = [],
            Stations = [new Station { Id = 10, Code = "ST010", Name = "压装", Enabled = true, Tags = [mutatedTag], Curves = [] }],
            PlcConnections = []
        };

        // 后续工站判定仍使用原冻结限值，不受当前配置修改/删除影响
        var frozen = SessionRecipe.SelectFrozen(deletedRecipeConfig, firstStation: false, frozenCode: "MODEL-A", snapshotJson: json);
        Assert.Equal(SessionRecipe.SelectionKind.Frozen, frozen.Kind);
        Assert.Equal(5, frozen.FrozenLimits![11].Lower);
        Assert.Equal(25, frozen.FrozenLimits![11].Upper);

        // 历史记录解析仍完整显示原配方、点位、曲线判定规则与操作人
        var parsed = JudgmentSnapshot.ParseSessionSnapshot(json);
        Assert.Equal(SnapshotParseStatus.Valid, parsed.Status);
        Assert.NotNull(parsed.Snapshot);
        Assert.Equal("MODEL-A", parsed.Snapshot!.RecipeCode);
        Assert.Equal("型号A", parsed.Snapshot.RecipeName);
        Assert.Equal("op-zhang", parsed.Snapshot.Operator);
        Assert.Equal(3, parsed.Snapshot.ConfigVersion);
        Assert.Equal(9, parsed.Snapshot.ConfigurationRevisionId);
        Assert.Single(parsed.Snapshot.Points);
        Assert.Equal(25, parsed.Snapshot.Points[0].UpperLimit);
        Assert.Equal(Domain.Enums.TagEvaluationMode.NumericRange, parsed.Snapshot.Points[0].EvaluationMode);
        Assert.Single(parsed.Snapshot.Curves!);
        Assert.Equal("PRESS-CURVE", parsed.Snapshot.Curves![0].Code);
        Assert.Equal(30, parsed.Snapshot.Curves[0].Criteria[0].PeakMax);
    }

    [Fact]
    public void Snapshot_records_explicit_no_recipe_rule_when_no_recipe_selected()
    {
        var tag = new TagDefinition
        {
            Id = 11,
            StationId = 10,
            Name = "温度",
            Address = "D100",
            DataType = Domain.Enums.PlcDataType.Float,
            Purpose = Domain.Enums.TagPurpose.QualityMeasurement,
            EvaluationMode = Domain.Enums.TagEvaluationMode.NumericRange,
            LowerLimit = 10,
            UpperLimit = 50,
            Enabled = true
        };
        var config = new AppConfigurationSnapshot
        {
            Version = 2,
            ConfigurationRevisionId = 5,
            ConfigurationOperator = "op-wang",
            ActiveRecipe = null,
            Recipes = [],
            Stations = [new Station { Id = 10, Code = "ST010", Name = "加热", Enabled = true, Tags = [tag], Curves = [] }],
            PlcConnections = []
        };

        var json = SessionRecipe.Snapshot(config, null, new DateTimeOffset(2026, 10, 8, 2, 0, 0, TimeSpan.Zero));
        var parsed = JudgmentSnapshot.ParseSessionSnapshot(json);

        Assert.Equal(SnapshotParseStatus.Valid, parsed.Status);
        Assert.NotNull(parsed.Snapshot);
        Assert.True(parsed.Snapshot!.IsNoRecipe);
        Assert.Equal(Recipe.NoRecipeDisplayName, parsed.Snapshot.RecipeName);
        Assert.Equal(Recipe.NoRecipeDisplayName, parsed.Snapshot.EffectiveRecipeDisplay);
        Assert.Contains("recipe:none", parsed.Snapshot.RecipeVersion);
    }

    [Fact]
    public void Snapshot_corrupted_or_missing_enters_abnormal_state_without_fallback()
    {
        var recipe = new Recipe { Id = 1, Code = "MODEL-A", Name = "型号A", Enabled = true };
        var config = new AppConfigurationSnapshot
        {
            Version = 1,
            ConfigurationRevisionId = 1,
            ActiveRecipe = recipe,
            Recipes = [recipe],
            Stations = [],
            PlcConnections = []
        };

        // 损坏 JSON
        var corruptedSelection = SessionRecipe.SelectFrozen(config, firstStation: false, frozenCode: "MODEL-A", snapshotJson: "{broken-json");
        Assert.Equal(SessionRecipe.SelectionKind.Corrupted, corruptedSelection.Kind);
        Assert.Null(corruptedSelection.FrozenLimits);
        Assert.Null(corruptedSelection.Recipe);

        var corruptedParsed = JudgmentSnapshot.ParseSessionSnapshot("{broken-json");
        Assert.Equal(SnapshotParseStatus.Corrupted, corruptedParsed.Status);
        Assert.Null(corruptedParsed.Snapshot);

        // 缺失快照也不允许静默回退到当前配方
        var missingSelection = SessionRecipe.SelectFrozen(config, firstStation: false, frozenCode: "MODEL-A", snapshotJson: null);
        Assert.Equal(SessionRecipe.SelectionKind.Corrupted, missingSelection.Kind);
        Assert.Null(missingSelection.Recipe);

        var missingParsed = JudgmentSnapshot.ParseSessionSnapshot(null);
        Assert.Equal(SnapshotParseStatus.Missing, missingParsed.Status);
        Assert.Null(missingParsed.Snapshot);
    }
}
