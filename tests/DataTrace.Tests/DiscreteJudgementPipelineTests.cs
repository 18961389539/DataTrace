using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 离散/状态码判定接入采集链：QualityEvaluator 产出快照（显示名/结论/颜色）、
/// 产品位初判与校验/质量分流；TrialTagDecoder 试读与正式采集同口径。
/// </summary>
public class DiscreteJudgementPipelineTests
{
    private const string ExampleMapJson =
        """
        [
          {"code":"0","displayName":"未检测","verdict":2,"color":"gray"},
          {"code":"1","displayName":"检测合格","verdict":0,"color":"green"},
          {"code":"2","displayName":"尺寸不合格","verdict":1,"color":"red"},
          {"code":"4","displayName":"无产品","verdict":3,"color":"orange"}
        ]
        """;

    private static Station StationWith(TagDefinition tag)
        => new()
        {
            Id = 10,
            Code = "ST010",
            Name = "视觉工站",
            PositionCount = 1,
            Tags = [tag]
        };

    private static TagDefinition VisionTag(
        TagEvaluationMode mode,
        string? mapJson = ExampleMapJson,
        TagPurpose purpose = TagPurpose.DiscreteResult)
        => new()
        {
            Id = 41,
            StationId = 10,
            Name = "视觉结果",
            Address = "D200",
            PositionIndex = 1,
            DataType = PlcDataType.Int16,
            Source = TagDataSource.Plc,
            Purpose = purpose,
            EvaluationMode = mode,
            StatusCodeMapJson = mapJson,
            MatchValue = "1",
            MatchSetJson = """["1"]""",
            IsRequired = true,
            Enabled = true
        };

    private static QualityEvaluationState Evaluate(TagDefinition tag, double? numeric, string? text = null)
    {
        var station = StationWith(tag);
        var decoded = new DecodedStationSample
        {
            Occupied = [true, true],
            Curves = new Dictionary<(int, int), DecodedCurveSeries>(),
            Tags = new Dictionary<int, DecodedTagSample>
            {
                [tag.Id] = new(numeric, text, true, false, numeric)
            }
        };
        return QualityEvaluator.Evaluate(station, decoded, recipe: null, frozenLimits: null);
    }

    [Theory]
    [InlineData(1d, "检测合格", "OK", "green", false, true, false)]
    [InlineData(2d, "尺寸不合格", "NG", "red", true, false, true)]
    [InlineData(4d, "无产品", "Abnormal", "orange", true, false, false)]
    public void Status_map_values_land_snapshots_and_slot_judgements(
        double code,
        string displayName,
        string verdictToken,
        string color,
        bool outOfLimit,
        bool expectOk,
        bool qualityRejected)
    {
        var state = Evaluate(VisionTag(TagEvaluationMode.StatusCodeMap), code);

        var value = Assert.Single(state.TagValues);
        Assert.Equal(displayName, value.TextValue);
        Assert.Equal(code, value.NumericValue);
        Assert.Equal(verdictToken, value.VerdictSnapshot);
        Assert.Equal(color, value.StatusColorSnapshot);
        Assert.Equal(outOfLimit, value.IsOutOfLimit);
        Assert.Equal("StatusCodeMap", value.MatchedRule);
        Assert.NotNull(value.ExplanationJson);

        var slot = state.Positions[1];
        Assert.Equal(expectOk ? Judgement.Ok : Judgement.Ng, Assert.Single(slot.Judgements));
        Assert.Equal(qualityRejected, state.QualityRejected);
        Assert.Equal(!expectOk && !qualityRejected, state.ValidationError);
    }

    [Fact]
    public void Diagnostic_status_map_annotates_but_does_not_vote()
    {
        var state = Evaluate(VisionTag(TagEvaluationMode.StatusCodeMap, purpose: TagPurpose.Diagnostic), 2);

        var value = Assert.Single(state.TagValues);
        Assert.Equal("尺寸不合格", value.TextValue);
        Assert.Equal("NG", value.VerdictSnapshot);
        Assert.False(value.IsOutOfLimit);
        Assert.False(state.QualityRejected);
        Assert.False(state.ValidationError);
        Assert.Empty(state.Positions[1].Judgements);
    }

    [Fact]
    public void Record_only_mode_stores_value_without_judgement()
    {
        var state = Evaluate(VisionTag(TagEvaluationMode.RecordOnly), 2);

        var value = Assert.Single(state.TagValues);
        Assert.Null(value.VerdictSnapshot);
        Assert.False(value.IsOutOfLimit);
        Assert.Null(value.ExplanationJson);
        Assert.Empty(state.Positions[1].Judgements);
    }

    [Fact]
    public void Numeric_range_mode_keeps_the_limit_chain_untouched()
    {
        var tag = VisionTag(TagEvaluationMode.NumericRange);
        tag.LowerLimit = 0;
        tag.UpperLimit = 10;
        var state = Evaluate(tag, 12);

        var value = Assert.Single(state.TagValues);
        Assert.Null(value.VerdictSnapshot);
        Assert.True(value.IsOutOfLimit);
        Assert.Equal("UpperLimit", value.MatchedRule);
        Assert.True(state.QualityRejected);
    }

    [Fact]
    public void Trial_decoder_uses_the_same_status_map_judgement()
    {
        var tag = VisionTag(TagEvaluationMode.StatusCodeMap);
        var connection = new PlcConnection { Id = 1, FloatWordOrder = FloatWordOrder.ABCD, StringHighByteFirst = false };

        // 原始字 2 → 工程值 2 → 映射为「尺寸不合格（NG）」。
        var result = TrialTagDecoder.DecodePlc(tag, connection, [2], recipe: null);

        Assert.False(result.ReadFailed);
        Assert.Equal(LimitStatus.OutOfSpec, result.Status);
        Assert.Contains("尺寸不合格", result.StatusMessage);
        Assert.Contains("状态码映射", result.LimitText);
    }

    [Fact]
    public void Trial_decoder_equals_mode_matches_formal_evaluation()
    {
        var tag = VisionTag(TagEvaluationMode.Equals);
        tag.StatusCodeMapJson = null;
        var connection = new PlcConnection { Id = 1, FloatWordOrder = FloatWordOrder.ABCD, StringHighByteFirst = false };

        var hit = TrialTagDecoder.DecodePlc(tag, connection, [1], recipe: null);
        var miss = TrialTagDecoder.DecodePlc(tag, connection, [3], recipe: null);

        Assert.Equal(LimitStatus.InSpec, hit.Status);
        Assert.Equal(LimitStatus.OutOfSpec, miss.Status);
        Assert.Equal(DiscreteEvaluator.Evaluate(tag, 3, null).Message, miss.StatusMessage);
    }
}
