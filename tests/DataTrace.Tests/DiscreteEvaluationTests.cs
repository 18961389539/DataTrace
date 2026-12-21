using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Tests;

/// <summary>
/// 离散结果与状态码映射判定：等于/不等于/允许集/禁止集/状态码映射/仅记录七种模式，
/// 以及身份/诊断用途"只解释不判定"的语义。示例状态码表来自视觉检测设备需求。
/// </summary>
public class DiscreteEvaluationTests
{
    /// <summary>用户示例的视觉检测设备状态码表（0 未检测 … 999 设备故障）。</summary>
    private static string ExampleMapJson =>
        """
        [
          {"code":"0","displayName":"未检测","verdict":2,"color":"gray"},
          {"code":"1","displayName":"检测合格","verdict":0,"color":"green"},
          {"code":"2","displayName":"尺寸不合格","verdict":1,"color":"red"},
          {"code":"3","displayName":"外观不合格","verdict":1,"color":"red"},
          {"code":"4","displayName":"无产品","verdict":3,"color":"orange"},
          {"code":"999","displayName":"设备故障","verdict":3,"color":"red"}
        ]
        """;

    private static TagDefinition VisionTag(
        TagEvaluationMode mode,
        TagPurpose purpose = TagPurpose.DiscreteResult,
        string? matchValue = null,
        string? matchSetJson = null,
        string? statusCodeMapJson = null,
        bool isRequired = true)
        => new()
        {
            Id = 41,
            StationId = 10,
            Name = "视觉结果",
            Address = "D200",
            DataType = PlcDataType.Int16,
            Source = TagDataSource.Plc,
            Purpose = purpose,
            EvaluationMode = mode,
            MatchValue = matchValue,
            MatchSetJson = matchSetJson,
            StatusCodeMapJson = statusCodeMapJson,
            IsRequired = isRequired,
            Enabled = true
        };

    [Theory]
    [InlineData("0", "未检测", StatusVerdict.Pending, true, false)]
    [InlineData("1", "检测合格", StatusVerdict.Ok, false, false)]
    [InlineData("2", "尺寸不合格", StatusVerdict.Ng, false, true)]
    [InlineData("3", "外观不合格", StatusVerdict.Ng, false, true)]
    [InlineData("4", "无产品", StatusVerdict.Abnormal, true, false)]
    [InlineData("999", "设备故障", StatusVerdict.Abnormal, true, false)]
    public void Status_code_map_judges_like_the_device_status_table(
        string code,
        string displayName,
        StatusVerdict verdict,
        bool validationError,
        bool qualityRejected)
    {
        var tag = VisionTag(TagEvaluationMode.StatusCodeMap, statusCodeMapJson: ExampleMapJson);

        var result = DiscreteEvaluator.Evaluate(tag, double.Parse(code, System.Globalization.CultureInfo.InvariantCulture), null);

        Assert.Equal(displayName, result.DisplayName);
        Assert.Equal(verdict, result.Verdict);
        Assert.Equal(validationError, result.ValidationError);
        Assert.Equal(qualityRejected, result.QualityRejected);
        // 只有 OK 放行；NG/待处理/异常都必须拦下（OutOrSpec → Judgement.Ng）。
        Assert.Equal(verdict == StatusVerdict.Ok ? Judgement.Ok : Judgement.Ng, result.Judgement);
    }

    [Fact]
    public void Unmapped_status_code_is_a_config_gap_and_blocks_the_record()
    {
        var tag = VisionTag(TagEvaluationMode.StatusCodeMap, statusCodeMapJson: ExampleMapJson);

        var result = DiscreteEvaluator.Evaluate(tag, 7, null);

        Assert.Equal(StatusVerdict.Unknown, result.Verdict);
        Assert.Equal(LimitStatus.OutOfSpec, result.Status);
        Assert.True(result.ValidationError);
        Assert.False(result.QualityRejected);
        Assert.Contains("未在映射表中定义", result.Message);
    }

    [Fact]
    public void Diagnostic_purpose_maps_status_codes_but_never_judges_quality()
    {
        var tag = VisionTag(
            TagEvaluationMode.StatusCodeMap,
            purpose: TagPurpose.Diagnostic,
            statusCodeMapJson: ExampleMapJson);

        var ok = DiscreteEvaluator.Evaluate(tag, 1, null);
        Assert.Equal("检测合格", ok.DisplayName);
        Assert.Equal(StatusVerdict.Ok, ok.Verdict);
        Assert.Equal(LimitStatus.None, ok.Status);
        Assert.False(ok.QualityRejected);
        Assert.False(ok.ValidationError);
        Assert.Equal(Judgement.None, ok.Judgement);
        Assert.Contains("不参与产品质量判定", ok.Message);

        // 连映射表没盖住的码值也只提示，不判废。
        var unknown = DiscreteEvaluator.Evaluate(tag, 7, null);
        Assert.Equal(LimitStatus.None, unknown.Status);
        Assert.False(unknown.ValidationError);
    }

    [Theory]
    [InlineData(TagEvaluationMode.Equals, "1", "1", true)]
    [InlineData(TagEvaluationMode.Equals, "1", "2", false)]
    [InlineData(TagEvaluationMode.NotEquals, "1", "2", true)]
    [InlineData(TagEvaluationMode.NotEquals, "1", "1", false)]
    public void Single_value_modes_judge_by_equality(TagEvaluationMode mode, string matchValue, string actual, bool expectOk)
    {
        var tag = VisionTag(mode, matchValue: matchValue);

        var result = DiscreteEvaluator.Evaluate(tag, double.Parse(actual, System.Globalization.CultureInfo.InvariantCulture), null);

        Assert.Equal(expectOk ? LimitStatus.InSpec : LimitStatus.OutOfSpec, result.Status);
        Assert.Equal(expectOk ? Judgement.Ok : Judgement.Ng, result.Judgement);
        Assert.Equal(expectOk, !result.QualityRejected);
    }

    [Theory]
    [InlineData(TagEvaluationMode.AllowedSet, "1", true)]
    [InlineData(TagEvaluationMode.AllowedSet, "2", false)]
    [InlineData(TagEvaluationMode.ForbiddenSet, "2", true)]
    [InlineData(TagEvaluationMode.ForbiddenSet, "1", false)]
    public void Set_modes_judge_by_membership(TagEvaluationMode mode, string actual, bool expectOk)
    {
        // 允许集 {1,3} / 禁止集 {1,3}：1 命中、2 不命中。
        var tag = VisionTag(mode, matchSetJson: """["1","3"]""");

        var result = DiscreteEvaluator.Evaluate(tag, double.Parse(actual, System.Globalization.CultureInfo.InvariantCulture), null);

        Assert.Equal(expectOk ? LimitStatus.InSpec : LimitStatus.OutOfSpec, result.Status);
    }

    [Fact]
    public void Comparison_modes_normalize_numeric_and_text_codes()
    {
        // 数值 1 与文本 "1" 应命中同一行（PLC 数值点位与字符串点位都能配同一张映射表）。
        var tag = VisionTag(TagEvaluationMode.Equals, matchValue: "1");

        Assert.Equal(LimitStatus.InSpec, DiscreteEvaluator.Evaluate(tag, 1, null).Status);
        Assert.Equal(LimitStatus.InSpec, DiscreteEvaluator.Evaluate(tag, 1.0, null).Status);
        Assert.Equal(LimitStatus.InSpec, DiscreteEvaluator.Evaluate(tag, null, " 1 ").Status);
    }

    [Fact]
    public void String_codes_work_in_status_map_mode()
    {
        var tag = VisionTag(
            TagEvaluationMode.StatusCodeMap,
            statusCodeMapJson: """[{"code":"ERR_LOCK","displayName":"门锁异常","verdict":3,"color":"orange"}]""");

        var result = DiscreteEvaluator.Evaluate(tag, null, "ERR_LOCK");

        Assert.Equal("门锁异常", result.DisplayName);
        Assert.Equal(StatusVerdict.Abnormal, result.Verdict);
        Assert.True(result.ValidationError);
    }

    [Fact]
    public void Missing_value_only_fails_when_required()
    {
        var required = VisionTag(TagEvaluationMode.Equals, matchValue: "1");
        var missing = DiscreteEvaluator.Evaluate(required, null, null);
        Assert.Equal(LimitStatus.OutOfSpec, missing.Status);
        Assert.True(missing.ValidationError);
        Assert.Equal("必填点位无有效读数", missing.Message);

        var optional = VisionTag(TagEvaluationMode.Equals, matchValue: "1", isRequired: false);
        var skipped = DiscreteEvaluator.Evaluate(optional, null, null);
        Assert.Equal(LimitStatus.None, skipped.Status);
        Assert.False(skipped.ValidationError);
    }

    [Fact]
    public void Unconfigured_rule_does_not_judge()
    {
        var noValue = VisionTag(TagEvaluationMode.Equals);
        Assert.Equal(LimitStatus.None, DiscreteEvaluator.Evaluate(noValue, 1, null).Status);

        var emptySet = VisionTag(TagEvaluationMode.AllowedSet, matchSetJson: """[]""");
        Assert.Equal(LimitStatus.None, DiscreteEvaluator.Evaluate(emptySet, 1, null).Status);
    }

    [Fact]
    public void Record_only_mode_never_judges()
    {
        var tag = VisionTag(TagEvaluationMode.RecordOnly);

        var result = DiscreteEvaluator.Evaluate(tag, 2, null);

        Assert.Equal(LimitStatus.None, result.Status);
        Assert.Equal(Judgement.None, result.Judgement);
        Assert.False(result.QualityRejected);
        Assert.False(result.ValidationError);
    }

    [Fact]
    public void Non_finite_reading_is_invalid_data_not_quality_ng()
    {
        var tag = VisionTag(TagEvaluationMode.StatusCodeMap, statusCodeMapJson: ExampleMapJson);

        var result = DiscreteEvaluator.Evaluate(tag, double.NaN, null);

        Assert.Equal(LimitStatus.OutOfSpec, result.Status);
        Assert.True(result.ValidationError);
        Assert.False(result.QualityRejected);
    }

    [Fact]
    public void Status_code_map_serializes_and_parses_roundtrip()
    {
        var entries = new[]
        {
            new StatusCodeEntry("0", "未检测", StatusVerdict.Pending, "gray"),
            new StatusCodeEntry("1", "检测合格", StatusVerdict.Ok, "green")
        };

        var json = StatusCodeMap.Serialize(entries);
        var parsed = StatusCodeMap.Parse(json);

        Assert.Equal(2, parsed.Count);
        Assert.Equal("未检测", parsed[0].DisplayName);
        Assert.Equal(StatusVerdict.Ok, parsed[1].Verdict);
        Assert.Equal("green", parsed[1].EffectiveColor);
    }

    [Fact]
    public void Empty_or_broken_map_json_parses_as_empty_table()
    {
        Assert.Empty(StatusCodeMap.Parse(null));
        Assert.Empty(StatusCodeMap.Parse("  "));
        Assert.Empty(StatusCodeMap.Parse("{ not valid json"));
        Assert.Null(StatusCodeMap.Serialize([]));
    }

    [Fact]
    public void Set_serialization_deduplicates_and_trims()
    {
        var json = StatusCodeMap.SerializeSet([" 1 ", "1", "2", ""]);
        var parsed = StatusCodeMap.ParseSet(json);

        Assert.Equal(new[] { "1", "2" }, parsed);
    }

    [Theory]
    [InlineData(StatusVerdict.Ok, "OK")]
    [InlineData(StatusVerdict.Ng, "NG")]
    [InlineData(StatusVerdict.Pending, "Pending")]
    [InlineData(StatusVerdict.Abnormal, "Abnormal")]
    [InlineData(StatusVerdict.Unknown, "Unknown")]
    public void Verdict_tokens_roundtrip(StatusVerdict verdict, string token)
    {
        Assert.Equal(token, StatusVerdictRules.TokenOf(verdict));
        Assert.Equal(verdict, StatusVerdictRules.ParseToken(token));
    }
}
