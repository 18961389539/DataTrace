using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

public sealed class CollectAssessment
{
    public required List<TagValue> TagValues { get; init; }
    public required List<ProductRecord> Products { get; init; }
    public required List<CurvePayloadWrite> Curves { get; init; }
    public bool ValidationError { get; init; }
    public bool QualityRejected { get; init; }
    public string? ValidationMessage { get; init; }

    /// <summary>本次判定的规则解释集合（质量限值、曲线判据等），落库到 CollectRecord.ExplanationJson。</summary>
    public IReadOnlyList<RuleExplanation> Explanations { get; init; } = [];
}

/// <summary>字段解码阶段的产物：空位占用、点位原值、曲线原始序列。尚未应用限值或判据。</summary>
public sealed class DecodedStationSample
{
    /// <summary>按工站位索引 0..PositionCount；0 恒为占用，其余来自 occ_i 字。</summary>
    public required bool[] Occupied { get; init; }

    public required IReadOnlyDictionary<int, DecodedTagSample> Tags { get; init; }

    public required IReadOnlyDictionary<(int CurveId, int SeriesId), DecodedCurveSeries> Curves { get; init; }
}

/// <summary>单个点位的解码结果。</summary>
/// <param name="Numeric">数值型点位解码值（字符串/文件文本点位为 null）。</param>
/// <param name="Text">字符串点位或文件文本字段。</param>
/// <param name="HasWords">PLC 来源点位是否读到了字（必填校验口径与改造前一致）。</param>
/// <param name="FromFile">是否来自文件源。</param>
public sealed record DecodedTagSample(
    double? Numeric,
    string? Text,
    bool HasWords,
    bool FromFile,
    double? RawNumeric = null,
    bool Invalid = false,
    string? QualityReason = null,
    string? DecodeError = null);

/// <summary>单条曲线序列的解码结果。</summary>
/// <param name="Values">点值数组；长度不足时未解出的尾部保持 0（与改造前一致）。</param>
/// <param name="Truncated">读取字长不足，由曲线处理阶段记入校验错误。</param>
public sealed record DecodedCurveSeries(float[] Values, bool Truncated);

/// <summary>质量判定阶段产出的可继续累加状态，供曲线处理阶段追加判定并最终组装成 <see cref="CollectAssessment"/>。</summary>
public sealed class QualityEvaluationState
{
    internal QualityEvaluationState(int positionCount)
    {
        Positions = new PositionSlot[positionCount + 1];
    }

    public List<TagValue> TagValues { get; } = [];

    public List<CurvePayloadWrite> Curves { get; } = [];

    public List<RuleExplanation> Explanations { get; } = [];

    public bool ValidationError { get; set; }

    public bool QualityRejected { get; set; }

    public string? ValidationMessage { get; set; }

    internal PositionSlot[] Positions { get; }

    internal sealed class PositionSlot(int index, bool occupied)
    {
        public int PositionIndex { get; } = index;

        public bool Occupied { get; } = occupied;

        public List<Judgement> Judgements { get; } = [];

        public string? NgReason { get; set; }
    }
}
