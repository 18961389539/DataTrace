using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Tests;

/// <summary>
/// 点位工程能力核心测试：单位换算、三级小数精度、无效值识别、多点标定、计算点位表达式白名单与依赖图，
/// 以及正式采集/试读解码链的数据质量、条件采集与计算点位口径。
/// </summary>
public class TagEngineeringCoreTests
{
    // ---------- 单位换算 ----------

    [Theory]
    [InlineData("mm", "μm", 1000d)]
    [InlineData("μm", "mm", 0.001d)]
    [InlineData("N", "kN", 0.001d)]
    [InlineData("kN", "N", 1000d)]
    [InlineData("Pa", "kPa", 0.001d)]
    [InlineData("kPa", "Pa", 1000d)]
    public void Unit_conversion_factors_match_dimension(string from, string to, double factor)
    {
        Assert.True(UnitConverter.TryConvert(12.5, from, to, out var converted, out var error));
        Assert.Null(error);
        Assert.Equal(12.5 * factor, converted, 9);
    }

    [Fact]
    public void Unit_conversion_rejects_cross_dimension_and_unknown_units()
    {
        Assert.False(UnitConverter.TryConvert(1, "mm", "N", out _, out var crossError));
        Assert.Contains("不属于同一量纲", crossError);
        Assert.False(UnitConverter.TryGetFactor("mm", "℃", out _, out var unknownError));
        Assert.Contains("暂不支持", unknownError);
    }

    [Fact]
    public void Unit_conversion_scales_limits_scale_offset_and_target_together()
    {
        var tag = new TagDefinition
        {
            Source = TagDataSource.Plc,
            Unit = "Pa",
            Scale = 2,
            Offset = 100,
            LowerLimit = 1000,
            UpperLimit = 5000,
            WarningLowerLimit = 1200,
            WarningUpperLimit = 4800,
            TargetValue = 3000
        };

        Assert.True(UnitConverter.TryConvertTag(tag, "kPa", out var summary, out var error));
        Assert.Null(error);
        Assert.NotNull(summary);
        Assert.True(summary!.ScaleAdjusted);
        Assert.Equal("kPa", tag.Unit);
        Assert.Equal(0.002, tag.Scale, 9);
        Assert.Equal(0.1, tag.Offset, 9);
        Assert.Equal(1, tag.LowerLimit!.Value, 9);
        Assert.Equal(5, tag.UpperLimit!.Value, 9);
        Assert.Equal(1.2, tag.WarningLowerLimit!.Value, 9);
        Assert.Equal(4.8, tag.WarningUpperLimit!.Value, 9);
        Assert.Equal(3, tag.TargetValue!.Value, 9);
        Assert.Contains("倍率与偏移", summary.ConvertedFields);
    }

    // ---------- 小数精度 ----------

    [Fact]
    public void Decimal_precision_applies_raw_storage_and_display_separately()
    {
        Assert.Equal(12.35, DecimalPrecision.Apply(12.3456, 2));
        Assert.Equal(12.3456, DecimalPrecision.Apply(12.3456, null));
        Assert.Equal(double.PositiveInfinity, DecimalPrecision.Apply(double.PositiveInfinity, 2));
        Assert.Equal("12.30", DecimalPrecision.Format(12.3, 2));
        Assert.Equal("12.3", DecimalPrecision.Format(12.3, null));
        Assert.Equal("12.30 N", DecimalPrecision.FormatWithUnit(12.3, 2, "N"));
        Assert.True(DecimalPrecision.IsValid(null));
        Assert.True(DecimalPrecision.IsValid(12));
        Assert.False(DecimalPrecision.IsValid(13));
        Assert.False(DecimalPrecision.IsValid(-1));
    }

    // ---------- 无效值识别 ----------

    [Theory]
    [InlineData("-9999, 9999, 65000~65535", -9999d, true)]
    [InlineData("-9999, 9999, 65000~65535", 65001d, true)]
    [InlineData("-9999, 9999, 65000~65535", 10d, false)]
    [InlineData("0..5", 3.5d, true)]
    public void Invalid_value_rules_match_values_and_ranges(string spec, double value, bool expected)
    {
        Assert.Equal(expected, InvalidValueRules.IsInvalid(value, null, spec));
        Assert.Null(InvalidValueRules.ValidateSpec(spec));
    }

    [Fact]
    public void Invalid_value_rules_detect_non_finite_and_bad_specs()
    {
        Assert.True(InvalidValueRules.IsInvalid(double.NaN, null, ""));
        Assert.True(InvalidValueRules.IsInvalid(null, double.PositiveInfinity, ""));
        Assert.NotNull(InvalidValueRules.ValidateSpec("10~1"));
        Assert.NotNull(InvalidValueRules.ValidateSpec("abc"));
        Assert.Contains("65000~65535", InvalidValueRules.Describe("65000~65535, 9999"));
    }

    // ---------- 多点标定 ----------

    [Fact]
    public void Piecewise_linear_calibration_interpolates_between_points()
    {
        var config = new TagCalibrationConfig(TagCalibrationMode.PiecewiseLinear,
            [new(0, 0), new(100, 10), new(200, 40)]);

        Assert.True(TagCalibration.TryApply(config, 50, out var mid, out _));
        Assert.Equal(5, mid, 9);
        Assert.True(TagCalibration.TryApply(config, 150, out var second, out _));
        Assert.Equal(25, second, 9);
        // 两端按首/末段外推
        Assert.True(TagCalibration.TryApply(config, -100, out var left, out _));
        Assert.Equal(-10, left, 9);
        Assert.True(TagCalibration.TryApply(config, 300, out var right, out _));
        Assert.Equal(70, right, 9);
    }

    [Fact]
    public void Linear_fit_and_quadratic_fit_use_least_squares()
    {
        var linear = new TagCalibrationConfig(TagCalibrationMode.LinearFit,
            [new(0, 3), new(10, 23), new(20, 43)]);
        Assert.True(TagCalibration.TryApply(linear, 5, out var y, out _));
        Assert.Equal(13, y, 9);

        var quadratic = new TagCalibrationConfig(TagCalibrationMode.QuadraticFit,
            [new(0, 1), new(10, 101), new(20, 401)]);
        Assert.True(TagCalibration.TryApply(quadratic, 15, out var q, out _));
        Assert.Equal(226, q, 6);
    }

    [Fact]
    public void Calibration_json_roundtrip_and_validation()
    {
        var json = TagCalibration.ToJson(TagCalibrationMode.QuadraticFit,
            [new(0, 0), new(1, 2), new(2, 8)]);
        Assert.Null(TagCalibration.ValidateJson(json));
        Assert.True(TagCalibration.TryParse(json, out var config, out var error));
        Assert.Null(error);
        Assert.Equal(TagCalibrationMode.QuadraticFit, config!.Mode);
        Assert.Equal(3, config.Points.Count);
        Assert.NotNull(TagCalibration.ValidateJson("{\"mode\":2,\"points\":[{\"raw\":0,\"eng\":0},{\"raw\":1,\"eng\":1}]}"));
        Assert.NotNull(TagCalibration.ValidateJson("not json"));
        Assert.Null(TagCalibration.ValidateJson(null));
    }

    // ---------- 表达式白名单与除零保护 ----------

    [Fact]
    public void Expression_engine_evaluates_operators_and_whitelisted_functions()
    {
        var variables = new Dictionary<string, double?>
        {
            ["T1"] = 20,
            ["T2"] = 22,
            ["T3"] = 24,
            ["T4"] = 26,
            ["入口压力"] = 12,
            ["出口压力"] = 5
        };
        Assert.Equal(7, Evaluate("入口压力 - 出口压力", variables));
        Assert.Equal(23, Evaluate("AVG(T1, T2, T3, T4)", variables));
        Assert.Equal(26, Evaluate("MAX(T1, T2, T3, T4)", variables));
        Assert.Equal(20, Evaluate("MIN(T1, T2, T3, T4)", variables));
        Assert.Equal(92, Evaluate("SUM(T1, T2, T3, T4)", variables));
        Assert.Equal(4, Evaluate("ABS(-4)", variables));
        Assert.Equal(4, Evaluate("SQRT(16)", variables));
        Assert.Equal(9, Evaluate("POW(3, 2)", variables));
        Assert.Equal(2.35, Evaluate("ROUND(2.345, 2)", variables));
        Assert.Equal(14, Evaluate("2 + 3 * 4", variables));
        Assert.Equal(1, Evaluate("入口压力 > 出口压力 && T1 < T4", variables));
    }

    [Fact]
    public void Expression_engine_enforces_function_and_character_whitelist()
    {
        var variables = new Dictionary<string, double?> { ["T1"] = 3 };
        var badFunction = TagExpressionEngine.Evaluate("System(Math.Abs(T1))", variables, out _);
        Assert.False(badFunction.Ok);
        Assert.Contains("不允许的字符", badFunction.Error);

        var unknownFunction = TagExpressionEngine.Evaluate("EVAL(T1)", variables, out _);
        Assert.False(unknownFunction.Ok);
        Assert.Contains("不允许的函数", unknownFunction.Error);

        var unknownVariable = TagExpressionEngine.Evaluate("T1 + T2", variables, out _);
        Assert.False(unknownVariable.Ok);
        Assert.Contains("不存在或不允许", unknownVariable.Error);

        var badChars = TagExpressionEngine.Evaluate("T1; DROP TABLE", variables, out _);
        Assert.False(badChars.Ok);
    }

    [Fact]
    public void Expression_engine_protects_divide_by_zero_and_non_finite()
    {
        var variables = new Dictionary<string, double?> { ["A"] = 10, ["B"] = 0 };
        var div = TagExpressionEngine.Evaluate("A / B", variables, out _);
        Assert.False(div.Ok);
        Assert.Contains("除零保护", div.Error);

        var overflow = TagExpressionEngine.Evaluate("POW(10, 400)", variables, out _);
        Assert.False(overflow.Ok);
        Assert.Contains("不是有限数值", overflow.Error);

        var sqrtNegative = TagExpressionEngine.Evaluate("SQRT(-1)", variables, out _);
        Assert.False(sqrtNegative.Ok);
        Assert.Contains("不能为负数", sqrtNegative.Error);

        var missing = TagExpressionEngine.Evaluate("A + C", new Dictionary<string, double?> { ["A"] = 1, ["C"] = null }, out _);
        Assert.False(missing.Ok);
        Assert.Contains("未读到有效数值", missing.Error);
    }

    // ---------- 计算点位依赖图 ----------

    private static TagDefinition Tag(int id, string name, TagDataSource source = TagDataSource.Plc, string? expression = null, bool enabled = true)
        => new()
        {
            Id = id,
            StationId = 1,
            Name = name,
            Address = source == TagDataSource.Plc ? $"D{id * 10}" : "",
            DataType = source == TagDataSource.Computed ? PlcDataType.Double : PlcDataType.Float,
            Source = source,
            Expression = expression,
            Enabled = enabled,
            PositionIndex = 1
        };

    [Fact]
    public void Calculation_graph_orders_dependencies_and_evaluates_examples()
    {
        var tags = new List<TagDefinition>
        {
            Tag(1, "入口压力"),
            Tag(2, "出口压力"),
            Tag(3, "压差", TagDataSource.Computed, "入口压力 - 出口压力"),
            Tag(4, "T1"), Tag(5, "T2"), Tag(6, "T3"), Tag(7, "T4"),
            Tag(8, "平均温度", TagDataSource.Computed, "AVG(T1, T2, T3, T4)"),
            Tag(9, "H1"), Tag(10, "H2"), Tag(11, "H3"),
            Tag(12, "厚度差", TagDataSource.Computed, "MAX(H1, H2, H3) - MIN(H1, H2, H3)"),
            Tag(13, "输出功率"), Tag(14, "输入功率"),
            Tag(15, "效率", TagDataSource.Computed, "输出功率 / 输入功率 * 100"),
            Tag(16, "压力变化量"), Tag(17, "位移变化量"),
            Tag(18, "压装刚度", TagDataSource.Computed, "压力变化量 / 位移变化量"),
            Tag(19, "压差放大", TagDataSource.Computed, "压差 * 2")
        };

        var plan = CalculatedTagGraph.Build(tags);
        Assert.True(plan.IsValid, string.Join("；", plan.Issues.Select(i => i.Message)));
        var order = plan.OrderedComputedTags.Select(t => t.Name).ToList();
        Assert.True(order.IndexOf("压差") < order.IndexOf("压差放大"));
        Assert.Equal(6, order.Count);

        var values = new Dictionary<string, double?>
        {
            ["入口压力"] = 12,
            ["出口压力"] = 5,
            ["T1"] = 20,
            ["T2"] = 22,
            ["T3"] = 24,
            ["T4"] = 26,
            ["H1"] = 12.5,
            ["H2"] = 12.1,
            ["H3"] = 12.3,
            ["输出功率"] = 80,
            ["输入功率"] = 100,
            ["压力变化量"] = 15,
            ["位移变化量"] = 0.5
        };
        var results = CalculatedTagGraph.EvaluateAll(tags, values);
        Assert.Equal(7, results[3].Value!.Value, 9);
        Assert.Equal(23, results[8].Value!.Value, 9);
        Assert.Equal(0.4, results[12].Value!.Value, 9);
        Assert.Equal(80, results[15].Value!.Value, 9);
        Assert.Equal(30, results[18].Value!.Value, 9);
        Assert.Equal(14, results[19].Value!.Value, 9);
    }

    [Fact]
    public void Calculation_graph_detects_cycles_self_reference_and_unknown_names()
    {
        var cycle = new List<TagDefinition>
        {
            Tag(1, "A", TagDataSource.Computed, "B + 1"),
            Tag(2, "B", TagDataSource.Computed, "A + 1")
        };
        var cyclePlan = CalculatedTagGraph.Build(cycle);
        Assert.False(cyclePlan.IsValid);
        Assert.Contains(cyclePlan.Issues, i => i.Message.Contains("循环依赖") && i.Message.Contains("A") && i.Message.Contains("B"));
        Assert.Empty(cyclePlan.OrderedComputedTags);

        var self = CalculatedTagGraph.Build([Tag(3, "自引用", TagDataSource.Computed, "自引用 + 1")]);
        Assert.Contains(self.Issues, i => i.Message.Contains("循环依赖"));

        var unknown = CalculatedTagGraph.Build([Tag(4, "结果", TagDataSource.Computed, "不存在点位 + 1")]);
        Assert.Contains(unknown.Issues, i => i.Message.Contains("不存在或不允许"));

        var badCondition = Tag(5, "压力");
        badCondition.ConditionExpression = "压力 > 0 &&";
        Assert.Contains(CalculatedTagGraph.Build([badCondition]).Issues, i => i.Message.Contains("条件采集表达式错误"));
    }

    [Fact]
    public void Calculation_graph_reports_divide_by_zero_as_evaluation_failure_not_exception()
    {
        var tags = new List<TagDefinition>
        {
            Tag(1, "出口压力"),
            Tag(2, "压差", TagDataSource.Computed, "入口压力 / 出口压力")
        };
        tags[0].Name = "入口压力";
        var results = CalculatedTagGraph.EvaluateAll(tags, new Dictionary<string, double?> { ["入口压力"] = 10, ["出口压力"] = 0 });
        Assert.False(results[2].Ok);
        Assert.Contains("除零保护", results[2].Error);
        Assert.Null(results[2].Value);
    }

    // ---------- 采集判定与试读解码接入 ----------

    [Fact]
    public void Trial_decoder_applies_precision_invalid_marker_and_calibration()
    {
        var tag = new TagDefinition
        {
            Id = 1,
            Name = "压力",
            DataType = PlcDataType.Int16,
            Source = TagDataSource.Plc,
            Scale = 1,
            Offset = 0,
            RawPrecision = 0,
            StoragePrecision = 2,
            DisplayPrecision = 1,
            Unit = "N",
            InvalidValues = "9999",
            CalibrationJson = TagCalibration.ToJson(TagCalibrationMode.PiecewiseLinear, [new(0, 0), new(100, 10)]),
            LowerLimit = 1,
            UpperLimit = 20
        };
        var connection = new PlcConnection { FloatWordOrder = FloatWordOrder.ABCD };

        var valid = TrialTagDecoder.DecodePlc(tag, connection, [55], recipe: null);
        Assert.Equal(DataQuality.Normal, valid.Quality);
        Assert.Equal(5.5, valid.EngineeringValue!.Value, 6);
        Assert.Equal("5.5 N", valid.Display);

        var invalid = TrialTagDecoder.DecodePlc(tag, connection, [9999], recipe: null);
        Assert.Equal(DataQuality.Invalid, invalid.Quality);
        Assert.Contains("无效值", invalid.QualityReason);
        Assert.Equal(LimitStatus.None, invalid.Status);
        Assert.Contains("数据无效", invalid.Display);

        tag.CalibrationJson = null;
        tag.Scale = 0.1;
        tag.RawPrecision = 1;
        tag.StoragePrecision = 1;
        var rounded = TrialTagDecoder.DecodePlc(tag, connection, [1234], recipe: null);
        Assert.Equal(123.4, rounded.EngineeringValue!.Value, 6);
        Assert.Equal("123.4 N", rounded.Display);
    }

    [Fact]
    public void Trial_decoder_marks_computed_failure_and_uses_display_precision()
    {
        var tag = new TagDefinition
        {
            Id = 1,
            Name = "压差",
            DataType = PlcDataType.Double,
            Source = TagDataSource.Computed,
            Expression = "入口压力 - 出口压力",
            Unit = "bar",
            DisplayPrecision = 2
        };
        var ok = TrialTagDecoder.DecodeComputed(tag, new ComputedTagValue(true, 3.14159, null), null);
        Assert.Equal(DataQuality.Normal, ok.Quality);
        Assert.Equal("3.14 bar", ok.Display);

        var failed = TrialTagDecoder.DecodeComputed(tag, new ComputedTagValue(false, null, "除零保护：除数不能为 0"), null);
        Assert.Equal(DataQuality.Invalid, failed.Quality);
        Assert.Equal(LimitStatus.None, failed.Status);
        Assert.Contains("除零保护", failed.QualityReason);
    }

    [Fact]
    public void Quality_evaluator_marks_invalid_quality_and_validates_condition_acquisition()
    {
        var baseTag = new TagDefinition
        {
            Id = 1,
            StationId = 1,
            Name = "压力",
            Address = "D100",
            DataType = PlcDataType.Int16,
            Source = TagDataSource.Plc,
            PositionIndex = 1,
            Enabled = true,
            IsRequired = true,
            LowerLimit = 0,
            UpperLimit = 10
        };
        var conditionalTag = new TagDefinition
        {
            Id = 2,
            StationId = 1,
            Name = "位移",
            Address = "D102",
            DataType = PlcDataType.Int16,
            Source = TagDataSource.Plc,
            PositionIndex = 1,
            Enabled = true,
            IsRequired = true,
            ConditionExpression = "压力 > 5"
        };
        var computedTag = new TagDefinition
        {
            Id = 3,
            StationId = 1,
            Name = "差值",
            DataType = PlcDataType.Double,
            Source = TagDataSource.Computed,
            Expression = "压力 - 位移",
            PositionIndex = 1,
            Enabled = true
        };
        var station = new Station { Id = 1, Code = "OP10", Name = "测试工站", PositionCount = 1, Tags = [baseTag, conditionalTag, computedTag] };

        // 压力 2 <= 5：位移不记录；差值为 -3，落在规格外也算有效数值。
        var decoded = new DecodedStationSample
        {
            Occupied = [true, true],
            Curves = new Dictionary<(int, int), DecodedCurveSeries>(),
            Tags = new Dictionary<int, DecodedTagSample>
            {
                [1] = new(2, null, true, false, 2),
                [2] = new(8, null, true, false, 8),
                [3] = new(-6, null, true, false, -6)
            }
        };
        var state = QualityEvaluator.Evaluate(station, decoded, recipe: null, frozenLimits: null);
        Assert.DoesNotContain(state.TagValues, v => v.TagId == 2);
        Assert.Contains(state.TagValues, v => v.TagId == 1 && v.Quality == DataQuality.Normal);
        Assert.Contains(state.TagValues, v => v.TagId == 3 && v.Quality == DataQuality.Normal);
        Assert.False(state.ValidationError);

        // 命中无效值：写入质量标记 Invalid，不按产品超限判废，但是校验错误。
        var invalidDecoded = new DecodedStationSample
        {
            Occupied = [true, true],
            Curves = new Dictionary<(int, int), DecodedCurveSeries>(),
            Tags = new Dictionary<int, DecodedTagSample>
            {
                [1] = new(null, null, true, false, 9999, true, "命中无效值规则（9999）", null),
                [2] = new(8, null, true, false, 8),
                [3] = new(8, null, true, false, 8)
            }
        };
        var invalidState = QualityEvaluator.Evaluate(station, invalidDecoded, recipe: null, frozenLimits: null);
        var invalidValue = Assert.Single(invalidState.TagValues, v => v.TagId == 1);
        Assert.Equal(DataQuality.Invalid, invalidValue.Quality);
        Assert.Contains("无效值", invalidValue.QualityReason);
        Assert.Null(invalidValue.NumericValue);
        Assert.False(invalidValue.IsOutOfLimit);
        Assert.True(invalidState.ValidationError);
        Assert.False(invalidState.QualityRejected);
    }

    [Fact]
    public void Field_decoder_evaluates_computed_tags_in_dependency_order_without_read_plan()
    {
        var station = new Station
        {
            Id = 1,
            Code = "OP10",
            TriggerAddress = "D1000",
            TriggerValue = 1,
            PalletCodeAddress = "D1010",
            PalletCodeDataType = PlcDataType.Int16,
            PalletCodeLength = 1,
            PositionCount = 1,
            Tags =
            [
                new TagDefinition { Id = 1, StationId = 1, Name = "入口压力", Address = "D100", DataType = PlcDataType.Int16, PositionIndex = 1, Enabled = true },
                new TagDefinition { Id = 2, StationId = 1, Name = "出口压力", Address = "D102", DataType = PlcDataType.Int16, PositionIndex = 1, Enabled = true },
                new TagDefinition { Id = 3, StationId = 1, Name = "压差", DataType = PlcDataType.Double, Source = TagDataSource.Computed, Expression = "入口压力 - 出口压力", PositionIndex = 1, Enabled = true },
                new TagDefinition { Id = 4, StationId = 1, Name = "压差加倍", DataType = PlcDataType.Double, Source = TagDataSource.Computed, Expression = "压差 * 2", PositionIndex = 1, Enabled = true, StoragePrecision = 1 }
            ]
        };
        var connection = new PlcConnection
        {
            Id = 1,
            FloatWordOrder = FloatWordOrder.ABCD
        };
        var plan = StationAcquisitionPlanner.Compile(station, connection);
        Assert.False(plan.Plan.Items.ContainsKey("tag_3"));
        Assert.False(plan.Plan.Items.ContainsKey("tag_4"));
        Assert.True(plan.Plan.Items.ContainsKey("tag_1"));
        Assert.True(plan.Plan.Items.ContainsKey("tag_2"));

        var buffers = plan.Plan.Blocks.Select(block => new ushort[block.WordCount]).ToArray();
        void SetValue(string key, ushort value)
        {
            var slice = plan.Plan.Items[key][0];
            buffers[slice.BlockIndex][slice.OffsetInBlock] = value;
        }

        SetValue("tag_1", 12);
        SetValue("tag_2", 5);
        var decoded = StationFieldDecoder.Decode(station, connection, plan.Plan, buffers, source: null);
        Assert.Equal(12, decoded.Tags[1].Numeric);
        Assert.Equal(5, decoded.Tags[2].Numeric);
        Assert.Equal(7, decoded.Tags[3].Numeric);
        Assert.Equal(14, decoded.Tags[4].Numeric);
        Assert.True(decoded.Tags[3].HasWords);
    }

    private static double Evaluate(string expression, Dictionary<string, double?> variables)
    {
        var result = TagExpressionEngine.Evaluate(expression, variables, out _);
        Assert.True(result.Ok, result.Error);
        return result.Value;
    }
}
