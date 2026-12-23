using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Collector;

/// <summary>把已经读到的字和文件值判成点位、产品位和曲线特征。不做 IO。</summary>
/// <remarks>
/// 保留原门面供既有调用方（试读外的单元测试等）使用；采集流水线改为分别经
/// <see cref="StationFieldDecoder"/>、<see cref="QualityEvaluator"/>、<see cref="CurveProcessor"/>
/// 三个显式阶段执行，便于按阶段治理超时/阻塞与定位失败。
/// </remarks>
public static class CollectEvaluator
{
    public static CollectAssessment Evaluate(
        Station station,
        PlcConnection connection,
        ReadPlan plan,
        ushort[][] buffers,
        FileSourceRead? source,
        ICurveBaselineCache baselines,
        Recipe? recipe,
        IReadOnlyDictionary<int, TagLimits>? frozenLimits = null,
        CurveBaselineSnapshot? frozenBaseline = null,
        bool baselineIsFrozen = false)
    {
        var decoded = StationFieldDecoder.Decode(station, connection, plan, buffers, source);
        var state = QualityEvaluator.Evaluate(station, decoded, recipe, frozenLimits);
        var baseline = ResolveBaseline(baselines, frozenBaseline, frozenLimits, baselineIsFrozen);
        return CurveProcessor.Process(station, connection, decoded, recipe, baseline, state);
    }

    /// <summary>与改造前 Evaluate 开头一致的基线选择口径：非冻结且限值未冻结时才采用当前基线缓存。</summary>
    internal static CurveBaselineSnapshot? ResolveBaseline(
        ICurveBaselineCache baselines,
        CurveBaselineSnapshot? frozenBaseline,
        IReadOnlyDictionary<int, TagLimits>? frozenLimits,
        bool baselineIsFrozen)
    {
        var baselineSnapshot = frozenBaseline;
        if (!baselineIsFrozen && baselineSnapshot is null && frozenLimits is null)
        {
            var current = baselines.Current;
            if (current?.IsFresh(DateTime.Now) == true)
            {
                baselineSnapshot = current;
            }
        }

        return baselineSnapshot;
    }
}
