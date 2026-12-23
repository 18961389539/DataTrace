using System.Globalization;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Quality;

/// <summary>
/// 纯统计分组分析器：输入当前窗口与上一周期的样本，输出统计关联线索、维度覆盖和摘要。
/// 不访问数据库、不调用 PLC、不修改任何记录。
/// </summary>
public static class DefectCauseAnalyzer
{
    public static DefectCauseAnalysisReport Analyze(
        DefectAnalysisDataset dataset,
        DefectCauseAnalysisOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        options ??= new DefectCauseAnalysisOptions();
        options = Normalize(options);
        var warnings = dataset.Warnings.ToList();
        var samples = dataset.Samples;
        var total = samples.Count;
        var totalDefects = samples.Count(sample => sample.IsDefect);
        var overallRate = total == 0 ? 0 : (double)totalDefects / total;

        var priorTotal = dataset.PriorSamples.Count;
        var priorDefects = dataset.PriorSamples.Count(sample => sample.IsDefect);
        double? priorRate = priorTotal == 0 ? null : (double)priorDefects / priorTotal;

        var currentStats = Accumulate(samples);
        var priorStats = Accumulate(dataset.PriorSamples);
        var findings = BuildFindings(currentStats, priorStats, total, totalDefects, options, warnings);
        var coverage = BuildCoverage(samples, currentStats, findings, options);
        var actions = findings
            .Select(finding => finding.SuggestedAction)
            .Where(action => !string.IsNullOrWhiteSpace(action))
            .Distinct(StringComparer.Ordinal)
            .Take(5)
            .ToList();
        var summary = BuildSummary(
            total, totalDefects, overallRate,
            priorTotal == 0 ? null : priorTotal,
            priorTotal == 0 ? null : priorDefects,
            priorRate,
            findings,
            dataset.VerifiedRootCauses.Count);

        return new DefectCauseAnalysisReport
        {
            GeneratedAt = DateTime.Now,
            From = dataset.From,
            To = dataset.To,
            PriorFrom = dataset.PriorFrom,
            PriorTo = dataset.PriorTo,
            SampleSize = total,
            DefectCount = totalDefects,
            DefectRate = overallRate,
            PriorSampleSize = priorTotal == 0 ? null : priorTotal,
            PriorDefectCount = priorTotal == 0 ? null : priorDefects,
            PriorDefectRate = priorRate,
            Findings = findings,
            VerifiedRootCauses = dataset.VerifiedRootCauses
                .OrderByDescending(item => item.ClosedAt ?? DateTime.MinValue)
                .ThenBy(item => item.IncidentNumber, StringComparer.Ordinal)
                .ToList(),
            DimensionCoverage = coverage,
            Summary = summary,
            RecommendedActions = actions,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
            RecordLimitReached = dataset.RecordLimitReached
        };
    }

    public static DefectCauseAnalysisOptions Normalize(DefectCauseAnalysisOptions options)
        => options with
        {
            MinGroupSampleSize = Math.Max(1, options.MinGroupSampleSize),
            MinControlSampleSize = Math.Max(1, options.MinControlSampleSize),
            MaxFindings = Math.Max(1, options.MaxFindings),
            MaxRawLinksPerFinding = Math.Max(1, options.MaxRawLinksPerFinding),
            MaxRecords = Math.Max(100, options.MaxRecords),
            MaxWindowDays = Math.Max(1, options.MaxWindowDays),
            MinBaselineSampleSize = Math.Max(2, options.MinBaselineSampleSize),
            HighAbsoluteDelta = Math.Max(0, options.HighAbsoluteDelta),
            MediumAbsoluteDelta = Math.Max(0, options.MediumAbsoluteDelta),
            HighRateRatio = Math.Max(1, options.HighRateRatio),
            MediumRateRatio = Math.Max(1, options.MediumRateRatio),
            ParameterBaselineSigma = Math.Max(0.1, options.ParameterBaselineSigma),
            CurveBaselineSigma = Math.Max(0.1, options.CurveBaselineSigma)
        };

    private static Dictionary<(DefectAnalysisDimension Dimension, string Value), GroupStat> Accumulate(
        IReadOnlyList<DefectSample> samples)
    {
        var stats = new Dictionary<(DefectAnalysisDimension Dimension, string Value), GroupStat>();
        foreach (var sample in samples)
        {
            if (sample.Memberships.Count == 0)
            {
                continue;
            }

            var seen = new HashSet<(DefectAnalysisDimension Dimension, string Value)>();
            foreach (var membership in sample.Memberships)
            {
                if (string.IsNullOrWhiteSpace(membership.Value))
                {
                    continue;
                }

                var key = (membership.Dimension, membership.Value);
                if (!seen.Add(key))
                {
                    continue;
                }

                if (!stats.TryGetValue(key, out var stat))
                {
                    stat = new GroupStat(membership.Dimension, membership.Value, membership.Label);
                    stats[key] = stat;
                }

                stat.SampleCount++;
                if (sample.IsDefect)
                {
                    stat.DefectCount++;
                    if (stat.DefectLinks.Count < 200)
                    {
                        stat.DefectLinks.Add(sample.RawRecord);
                    }
                }
            }
        }

        return stats;
    }

    private static List<DefectFinding> BuildFindings(
        Dictionary<(DefectAnalysisDimension Dimension, string Value), GroupStat> currentStats,
        Dictionary<(DefectAnalysisDimension Dimension, string Value), GroupStat> priorStats,
        int total,
        int totalDefects,
        DefectCauseAnalysisOptions options,
        List<string> warnings)
    {
        var findings = new List<DefectFinding>();
        foreach (var ((dimension, value), stat) in currentStats)
        {
            var controlSampleSize = total - stat.SampleCount;
            var controlDefects = totalDefects - stat.DefectCount;
            if (stat.SampleCount < options.MinGroupSampleSize
                || controlSampleSize < options.MinControlSampleSize
                || stat.DefectCount == 0)
            {
                continue;
            }

            var currentRate = (double)stat.DefectCount / stat.SampleCount;
            var controlRate = (double)controlDefects / controlSampleSize;
            var delta = currentRate - controlRate;
            if (delta <= 1e-12)
            {
                continue;
            }

            double? rateRatio = controlRate > 0 ? currentRate / controlRate : null;
            var z = TwoProportionZ(stat.DefectCount, stat.SampleCount, controlDefects, controlSampleSize);

            var isHigh = delta >= options.HighAbsoluteDelta
                         && z >= options.HighZScore
                         && (rateRatio is null || rateRatio >= options.HighRateRatio || delta >= 0.10);
            var isMedium = delta >= options.MediumAbsoluteDelta
                           && z >= options.MediumZScore
                           && (rateRatio is null || rateRatio >= options.MediumRateRatio || delta >= 0.05);
            var priority = isHigh
                ? DefectRiskPriority.High
                : isMedium
                    ? DefectRiskPriority.Medium
                    : DefectRiskPriority.Low;

            int? priorSampleSize = null;
            int? priorDefectCount = null;
            double? priorRate = null;
            double? priorDelta = null;
            var priorSpike = false;
            if (priorStats.TryGetValue((dimension, value), out var prior)
                && prior.SampleCount >= options.MinGroupSampleSize)
            {
                priorSampleSize = prior.SampleCount;
                priorDefectCount = prior.DefectCount;
                priorRate = (double)prior.DefectCount / prior.SampleCount;
                priorDelta = currentRate - priorRate.Value;
                if (priorDelta > 0)
                {
                    var priorZ = TwoProportionZ(stat.DefectCount, stat.SampleCount, prior.DefectCount, prior.SampleCount);
                    var priorRatio = priorRate.Value > 0 ? currentRate / priorRate.Value : (double?)null;
                    priorSpike = priorDelta >= options.HighAbsoluteDelta
                                 && priorZ >= options.HighZScore
                                 && (priorRatio is null || priorRatio >= options.HighRateRatio || priorDelta >= 0.10);
                }
            }

            var trendRaised = false;
            if (priority == DefectRiskPriority.Low && priorSpike)
            {
                priority = DefectRiskPriority.Medium;
                trendRaised = true;
            }

            var label = string.IsNullOrWhiteSpace(stat.Label) ? value : stat.Label;
            var rationale = BuildRationale(
                stat, controlDefects, controlSampleSize, currentRate, controlRate, delta, rateRatio, z,
                priority, trendRaised, priorSampleSize, priorDefectCount, priorRate, priorDelta, options);

            var rawLinks = stat.DefectLinks
                .OrderByDescending(link => link.TriggerTime)
                .ThenByDescending(link => link.RecordId)
                .Take(options.MaxRawLinksPerFinding)
                .ToList();

            findings.Add(new DefectFinding
            {
                Id = $"{dimension}:{value}",
                Dimension = dimension,
                DimensionName = dimension.Name(),
                GroupValue = value,
                GroupLabel = label,
                SampleSize = stat.SampleCount,
                DefectCount = stat.DefectCount,
                CurrentRate = currentRate,
                ControlSampleSize = controlSampleSize,
                ControlDefectCount = controlDefects,
                ControlRate = controlRate,
                AbsoluteDelta = delta,
                RateRatio = rateRatio,
                ZScore = z,
                Priority = priority,
                PriorityRationale = rationale,
                SuggestedAction = SuggestedAction(dimension, label),
                PriorSampleSize = priorSampleSize,
                PriorDefectCount = priorDefectCount,
                PriorRate = priorRate,
                RawRecords = rawLinks
            });
        }

        var ordered = findings
            .OrderByDescending(finding => finding.Priority)
            .ThenByDescending(finding => finding.ZScore)
            .ThenByDescending(finding => finding.AbsoluteDelta)
            .ThenByDescending(finding => finding.SampleSize)
            .ThenBy(finding => finding.Dimension)
            .ThenBy(finding => finding.GroupLabel, StringComparer.Ordinal)
            .ToList();
        if (ordered.Count > options.MaxFindings)
        {
            ordered = ordered.Take(options.MaxFindings).ToList();
            warnings.Add($"候选线索超过 {options.MaxFindings} 条，仅显示优先级最高的前 {options.MaxFindings} 条。");
        }

        return ordered;
    }

    private static string BuildRationale(
        GroupStat stat,
        int controlDefects,
        int controlSampleSize,
        double currentRate,
        double controlRate,
        double delta,
        double? rateRatio,
        double z,
        DefectRiskPriority priority,
        bool trendRaised,
        int? priorSampleSize,
        int? priorDefectCount,
        double? priorRate,
        double? priorDelta,
        DefectCauseAnalysisOptions options)
    {
        var ratioText = rateRatio is { } ratio
            ? $"约为对照组的 {ratio.ToString("0.0", CultureInfo.InvariantCulture)} 倍"
            : "对照组无不良";
        var parts = new List<string>
        {
            $"当前组不良率 {Percent(currentRate)}（{stat.DefectCount}/{stat.SampleCount}），同期其余样本 {Percent(controlRate)}（{controlDefects}/{controlSampleSize}），"
            + $"差值 {PercentPoints(delta)} 个百分点，{ratioText}，z={z.ToString("0.00", CultureInfo.InvariantCulture)}"
        };

        if (priorRate is { } previousRate && priorSampleSize is { } previousSize && priorDefectCount is { } previousDefects)
        {
            var priorText = $"上期同组 {Percent(previousRate)}（{previousDefects}/{previousSize}）";
            if (priorDelta is { } change && change > 0)
            {
                priorText += $"，较上期上升 {PercentPoints(change)} 个百分点";
            }
            else if (priorDelta is { } decrease && decrease < 0)
            {
                priorText += $"，较上期下降 {PercentPoints(-decrease)} 个百分点";
            }

            parts.Add(priorText);
        }

        var levelText = priority switch
        {
            DefectRiskPriority.High => $"达到高优先级阈值（z≥{options.HighZScore:0.0#}、差值≥{PercentPoints(options.HighAbsoluteDelta)} 个百分点）",
            DefectRiskPriority.Medium when trendRaised => "较上期同组显著上升，列为中优先级趋势线索",
            DefectRiskPriority.Medium => $"达到中优先级阈值（z≥{options.MediumZScore:0.0#}、差值≥{PercentPoints(options.MediumAbsoluteDelta)} 个百分点）",
            _ => "差异未达到中/高优先级标准，列为低优先级线索"
        };
        parts.Add(levelText);
        parts.Add("属于统计关联，尚不能证明因果关系");
        return string.Join("；", parts) + "。";
    }

    private static List<DefectDimensionCoverage> BuildCoverage(
        IReadOnlyList<DefectSample> samples,
        Dictionary<(DefectAnalysisDimension Dimension, string Value), GroupStat> currentStats,
        IReadOnlyList<DefectFinding> findings,
        DefectCauseAnalysisOptions options)
    {
        var result = new List<DefectDimensionCoverage>();
        foreach (var dimension in Enum.GetValues<DefectAnalysisDimension>())
        {
            var groups = currentStats.Values.Where(stat => stat.Dimension == dimension).ToList();
            var covered = samples.Count(sample => sample.Memberships.Any(item => item.Dimension == dimension));
            var groupCount = groups.Count;
            var findingCount = findings.Count(item => item.Dimension == dimension);
            string status;
            string note;
            if (covered == 0 || groupCount == 0)
            {
                status = "无可用数据";
                note = dimension.NoDataHint();
            }
            else if (groups.Count == 1 && covered >= samples.Count)
            {
                // 只有一个分组且覆盖全部样本时没有“同期其余样本”可作对照；若只覆盖部分样本，
                // 其余样本仍然构成对照组（例如只有一个工站登记了测试设备）。
                status = "无对照";
                note = $"仅 {groupCount} 个分组，覆盖 {covered}/{samples.Count} 条样本，缺少可比较的对照分组";
            }
            else if (groups.Max(group => group.SampleCount) < options.MinGroupSampleSize)
            {
                status = "样本不足";
                note = $"{groupCount} 个分组，覆盖 {covered}/{samples.Count} 条样本，最大分组未达到最小样本量 {options.MinGroupSampleSize}";
            }
            else
            {
                status = "已分析";
                var controlSampleCount = samples.Count - covered;
                var comparison = controlSampleCount > 0 && groupCount < 2
                    ? $"，其余 {controlSampleCount} 条样本为对照组"
                    : "";
                note = $"{groupCount} 个分组，覆盖 {covered}/{samples.Count} 条样本{comparison}，发现 {findingCount} 条线索";
            }

            result.Add(new DefectDimensionCoverage(
                dimension,
                dimension.Name(),
                covered,
                groupCount,
                findingCount,
                status,
                note));
        }

        return result;
    }

    private static string BuildSummary(
        int total,
        int defects,
        double overallRate,
        int? priorTotal,
        int? priorDefects,
        double? priorRate,
        IReadOnlyList<DefectFinding> findings,
        int verifiedCount)
    {
        if (total == 0)
        {
            return "分析窗口内没有判定为 OK/NG 的采集记录，无法形成不良原因线索；请确认时间范围、工站/型号筛选与采集数据是否已入库。";
        }

        var priorOverall = priorRate is { } rate && priorTotal is { } pn && priorDefects is { } pd
            ? $"；上期同组整体不良率 {Percent(rate)}（{pd}/{pn}）"
            : "";
        if (defects == 0)
        {
            var none = $"分析窗口内共 {total} 条判定记录，未发现不良（0.0%）{priorOverall}；无需按不良聚集排查。";
            if (verifiedCount > 0)
            {
                none += $" 当前窗口关联到 {verifiedCount} 张已关闭质量异常单的已验证根因，请结合下方清单核对。";
            }

            return none;
        }

        var overall = $"分析窗口共 {total} 条判定记录，不良 {defects} 条（{Percent(overallRate)}）{priorOverall}。";
        var high = findings.Where(item => item.Priority == DefectRiskPriority.High).Take(2).ToList();
        var medium = findings.Where(item => item.Priority == DefectRiskPriority.Medium).Take(2).ToList();
        string body;
        if (high.Count > 0)
        {
            body = $"本次不良主要集中在{JoinLabels(high)}。建议优先{JoinActions(high)}。";
        }
        else if (medium.Count > 0)
        {
            var trendRaised = medium
                .Where(item => item.PriorityRationale.Contains("趋势线索", StringComparison.Ordinal))
                .ToList();
            body = trendRaised.Count > 0
                ? $"本次未发现高优先级聚集，但{JoinLabels(trendRaised)}较上期同组明显上升。建议先{JoinActions(trendRaised)}，并补充样本或现场核查确认。"
                : $"本次未发现高优先级聚集，但{JoinLabels(medium)}的不良率相对同期其余样本偏高。建议先{JoinActions(medium)}，并补充样本或现场核查确认。";
        }
        else if (findings.Count > 0)
        {
            var low = findings.Take(2).ToList();
            body = $"仅发现若干低优先级线索（{JoinLabels(low)}），暂未发现高/中优先级聚集；建议扩大时间范围或补充维度数据后再分析。";
        }
        else
        {
            body = "未发现样本量充足且不良率高于同期其余样本的聚集特征；可扩大时间范围，或补充零部件绑定、设备台账、报警、工艺参数与曲线数据后再分析。";
        }

        if (verifiedCount > 0)
        {
            body += $" 当前窗口关联到 {verifiedCount} 张已关闭质量异常单的已验证根因，请结合下方清单核对；统计关联本身仍需验证。";
        }

        return overall + body;
    }

    private static string JoinLabels(IReadOnlyList<DefectFinding> findings)
    {
        var labels = findings.Select(DescribeLabel).ToList();
        return string.Join("、", labels);
    }

    private static string JoinActions(IReadOnlyList<DefectFinding> findings)
    {
        var actions = findings.Select(item => item.SuggestedAction.TrimEnd('。')).Where(item => item.Length > 0).ToList();
        return actions.Count switch
        {
            0 => "结合现场核查确认",
            1 => actions[0],
            _ => $"{actions[0]}，同时{actions[1]}"
        };
    }

    private static string DescribeLabel(DefectFinding finding)
    {
        var label = finding.GroupLabel;
        return finding.Dimension switch
        {
            DefectAnalysisDimension.ComponentBatch => $"零部件批次 {label}",
            DefectAnalysisDimension.Station => $"{label} 工站",
            DefectAnalysisDimension.ProductModel => $"型号 {label}",
            DefectAnalysisDimension.WorkOrder => $"工单 {label}",
            DefectAnalysisDimension.Shift => $"班次 {label}",
            DefectAnalysisDimension.TestEquipment => label,
            DefectAnalysisDimension.CalibrationStatus => $"设备校准状态“{label}”",
            DefectAnalysisDimension.ProcessParameter => $"工艺参数“{label}”",
            DefectAnalysisDimension.ConfigurationRevision => $"配置版本 {label}",
            DefectAnalysisDimension.Alarm => label,
            DefectAnalysisDimension.CurveFeature => $"曲线特征“{label}”",
            _ => label
        };
    }

    private static string SuggestedAction(DefectAnalysisDimension dimension, string label) => dimension switch
    {
        DefectAnalysisDimension.ComponentBatch =>
            $"核对批次 {label} 的来料尺寸与来料检验记录，并评估在制品隔离与追溯范围",
        DefectAnalysisDimension.Station =>
            $"检查 {label} 的工艺参数、夹具/设备状态与近期维护变更",
        DefectAnalysisDimension.TestEquipment =>
            $"复核 {label} 的校准状态、点检记录与近期维修/参数变更",
        DefectAnalysisDimension.CalibrationStatus =>
            $"核查“{label}”涉及测试设备的校准有效期、校准证书与期间核查记录",
        DefectAnalysisDimension.ProcessParameter =>
            $"核对工艺参数“{label}”的设定值、来料波动与设备稳定性",
        DefectAnalysisDimension.ProductModel =>
            $"对比型号 {label} 的设计限值、工艺路线与近期变更",
        DefectAnalysisDimension.Shift =>
            $"对比班次 {label} 的人员、交接班与设备运行状态",
        DefectAnalysisDimension.WorkOrder =>
            $"核对该工单 {label} 的物料批次、工艺执行与首件确认记录",
        DefectAnalysisDimension.ConfigurationRevision =>
            $"对比配置版本 {label} 与相邻版本的限值、参数、计算规则变更",
        DefectAnalysisDimension.Alarm =>
            $"查看“{label}”对应的报警发生时刻、持续时长与处置记录，确认是否存在设备异常",
        DefectAnalysisDimension.CurveFeature =>
            $"复核曲线特征“{label}”对应工位的设备状态、夹具与工艺参数",
        _ => "结合现场核查确认"
    };

    internal static double TwoProportionZ(int defect1, int sample1, int defect2, int sample2)
    {
        if (sample1 <= 0 || sample2 <= 0)
        {
            return 0;
        }

        var p1 = (double)defect1 / sample1;
        var p2 = (double)defect2 / sample2;
        var pooled = (double)(defect1 + defect2) / (sample1 + sample2);
        if (pooled <= 0 || pooled >= 1)
        {
            return 0;
        }

        var se = Math.Sqrt(pooled * (1 - pooled) * (1.0 / sample1 + 1.0 / sample2));
        return se <= 0 ? 0 : (p1 - p2) / se;
    }

    internal static string Percent(double rate)
        => (rate * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string PercentPoints(double delta)
        => (delta * 100).ToString("0.0", CultureInfo.InvariantCulture);

    private sealed class GroupStat(DefectAnalysisDimension dimension, string value, string label)
    {
        public DefectAnalysisDimension Dimension { get; } = dimension;
        public string Value { get; } = value;
        public string Label { get; } = label;
        public int SampleCount { get; set; }
        public int DefectCount { get; set; }
        public List<DefectRawRecordLink> DefectLinks { get; } = [];
    }
}
