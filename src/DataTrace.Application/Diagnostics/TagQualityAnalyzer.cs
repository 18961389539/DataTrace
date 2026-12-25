using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Diagnostics;

/// <summary>分析参数。阈值都集中在这里，方便现场按节拍/量程微调，也方便单测。</summary>
public sealed record TagQualityOptions
{
    /// <summary>最少样本数：低于此数只记"样本不足"，不报故障。</summary>
    public int MinSamples { get; init; } = 20;

    /// <summary>最少生产周期数：停机/打样阶段不报过程类异常。</summary>
    public int MinProductionCycles { get; init; } = 15;

    /// <summary>"长期不变"的判定窗口（最近 N 个有效样本）。</summary>
    public int StuckWindow { get; init; } = 12;

    /// <summary>长期不变的绝对容差；相对量程更小时取量程的 1e-6。</summary>
    public double StuckAbsTolerance { get; init; } = 1e-9;

    /// <summary>倍率跳变：最新值 / 历史中心 超过该倍数才考虑候选倍率。</summary>
    public double ScaleJumpRatio { get; init; } = 5.0;

    /// <summary>滑动窗口跳变：|Δ| 超过窗口标准差的该倍数。</summary>
    public double JumpSigma { get; init; } = 6.0;

    /// <summary>滑动窗口长度（样本数）。</summary>
    public int JumpWindow { get; init; } = 20;

    /// <summary>频繁无效值比例阈值。</summary>
    public double InvalidRatioThreshold { get; init; } = 0.15;

    /// <summary>贴近上限：最近窗口内落在上限该比例以内的样本占比。</summary>
    public double NearLimitBandRatio { get; init; } = 0.05;

    /// <summary>贴近上限的样本占比阈值。</summary>
    public double NearLimitSampleRatio { get; init; } = 0.7;

    /// <summary>周期性丢失：应采周期里缺失比例阈值。</summary>
    public double PeriodicLossRatio { get; init; } = 0.1;

    /// <summary>点位重复：数值完全一致（或相对差 < 1e-9）的样本占比阈值。</summary>
    public double DuplicateValueRatio { get; init; } = 0.98;

    /// <summary>浮点字序异常：非有限值占比阈值。</summary>
    public double FloatNonFiniteRatio { get; init; } = 0.2;

    /// <summary>历史分布用 P5~P95 作为"正常范围"，抗离群点。</summary>
    public double HistoryLowPercentile { get; init; } = 5;

    public double HistoryHighPercentile { get; init; } = 95;

    public static TagQualityOptions Default { get; } = new();
}

/// <summary>
/// 点位数据质量纯检测器：输入历史样本 + 配置 + 抑制上下文，输出诊断结论。
/// 不查库、不发请求，方便单测覆盖 10 类异常与误报抑制。
/// </summary>
public static class TagQualityAnalyzer
{
    /// <summary>对单个点位跑完全部检测器，返回可能的多条结论。</summary>
    public static IReadOnlyList<TagQualityFinding> Analyze(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> samples,
        TagAnalysisContext context,
        TagQualityOptions? options = null,
        DateTime? detectedAt = null)
    {
        options ??= TagQualityOptions.Default;
        var at = detectedAt ?? DateTime.Now;
        var findings = new List<TagQualityFinding>();
        if (samples.Count == 0)
        {
            return findings;
        }

        // 按时间升序，后面的窗口/趋势都依赖顺序。
        var ordered = samples
            .OrderBy(item => item.Time)
            .ToList();

        var numeric = ordered
            .Where(item => item.NumericValue is { } v && double.IsFinite(v))
            .Select(item => item.NumericValue!.Value)
            .ToList();

        // ---- 数据本身可信度类：样本门槛更低，"传感器全挂/类型错/文件没写"在产量低时更要报 ----
        TryFrequentInvalid(tag, station, ordered, context, options, at, findings);
        TryTypeMismatch(tag, station, ordered, numeric, context, options, at, findings);
        TryFloatWordOrder(tag, station, ordered, numeric, context, options, at, findings);
        TryFileStale(tag, station, ordered, numeric, context, options, at, findings);

        // ---- 过程波动类：要求设备在跑、样本够、非状态码/身份字段 ----
        if (!context.CanReportProcessAnomaly(options.MinSamples) || numeric.Count < options.MinSamples)
        {
            return findings;
        }

        var stats = ComputeStats(numeric, options);

        TryStuckValue(tag, station, ordered, numeric, context, options, at, stats, findings);
        TryScaleJump(tag, station, ordered, numeric, context, options, at, stats, findings);
        TryValueJump(tag, station, ordered, numeric, context, options, at, stats, findings);
        TryNearLimit(tag, station, ordered, numeric, context, options, at, findings);
        TryPeriodicLoss(tag, station, ordered, context, options, at, findings);

        return findings;
    }

    /// <summary>
    /// 点位重复（配置层）：同工站同地址的 PLC 点位。数值相关性那一层由
    /// <see cref="AnalyzePairwiseDuplicates"/> 处理，需要同站多样本，单点检测给不出。
    /// </summary>
    public static IReadOnlyList<TagQualityFinding> AnalyzeConfigDuplicates(
        IReadOnlyList<(TagDefinition Tag, Station Station)> tags,
        DateTime detectedAt)
    {
        var findings = new List<TagQualityFinding>();
        var groups = tags
            .Where(item => item.Tag.Enabled && item.Tag.Source == TagDataSource.Plc)
            .Where(item => !string.IsNullOrWhiteSpace(item.Tag.Address))
            .GroupBy(item => $"{item.Station.Id}|{NormalizeAddress(item.Tag.Address)}", StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1);

        foreach (var group in groups)
        {
            var members = group.ToList();
            for (var i = 1; i < members.Count; i++)
            {
                var tag = members[i].Tag;
                var station = members[i].Station;
                var other = members[0].Tag;
                findings.Add(new TagQualityFinding(
                    FindingId: $"dup-addr-{station.Id}-{tag.Id}",
                    Kind: TagAnomalyKind.DuplicateTag,
                    StationId: station.Id,
                    StationCode: station.Code,
                    StationName: station.Name,
                    TagId: tag.Id,
                    TagName: tag.Name,
                    Title: "发现疑似重复配置",
                    Hint: TagAnomalyKind.DuplicateTag.RecommendedHint(),
                    Evidence: $"地址 {tag.Address} 与点位「{other.Name}」相同",
                    DetectedAt: detectedAt,
                    SampleCount: 0,
                    Confidence: 0.9,
                    IsSuppressed: false,
                    SuppressReason: null));
            }
        }

        return findings;
    }

    /// <summary>
    /// 点位重复（数值层）：同工站两点位在重叠样本上几乎总是同值。
    /// 要求两边都够样本，避免"只有一个点有数据"被误判。
    /// </summary>
    public static IReadOnlyList<TagQualityFinding> AnalyzePairwiseDuplicates(
        Station station,
        IReadOnlyList<(TagDefinition Tag, IReadOnlyList<TagQualitySample> Samples)> tagSamples,
        TagQualityOptions? options,
        DateTime detectedAt)
    {
        options ??= TagQualityOptions.Default;
        var findings = new List<TagQualityFinding>();
        var candidates = tagSamples
            .Where(item => item.Tag.Enabled
                           && item.Tag.Source != TagDataSource.Computed
                           && item.Samples.Count >= options.MinSamples)
            .ToList();

        for (var i = 0; i < candidates.Count; i++)
        {
            for (var j = i + 1; j < candidates.Count; j++)
            {
                var left = candidates[i];
                var right = candidates[j];
                var map = right.Samples
                    .Where(s => s.NumericValue is not null)
                    .GroupBy(s => s.PalletCode, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.First().NumericValue!.Value, StringComparer.Ordinal);

                var pairs = new List<(double A, double B)>();
                foreach (var sample in left.Samples)
                {
                    if (sample.NumericValue is { } a
                        && map.TryGetValue(sample.PalletCode, out var b))
                    {
                        pairs.Add((a, b));
                    }
                }

                if (pairs.Count < options.MinSamples)
                {
                    continue;
                }

                var same = pairs.Count(pair => Math.Abs(pair.A - pair.B) <= options.StuckAbsTolerance
                                               || (Math.Abs(pair.A) > 1e-12
                                                   && Math.Abs(pair.A - pair.B) / Math.Abs(pair.A) < 1e-9));
                var ratio = (double)same / pairs.Count;
                if (ratio < options.DuplicateValueRatio)
                {
                    continue;
                }

                var tag = left.Tag;
                findings.Add(new TagQualityFinding(
                    FindingId: $"dup-val-{station.Id}-{tag.Id}-{right.Tag.Id}",
                    Kind: TagAnomalyKind.DuplicateTag,
                    StationId: station.Id,
                    StationCode: station.Code,
                    StationName: station.Name,
                    TagId: tag.Id,
                    TagName: tag.Name,
                    Title: "发现疑似重复配置",
                    Hint: TagAnomalyKind.DuplicateTag.RecommendedHint(),
                    Evidence: $"与点位「{right.Tag.Name}」在 {pairs.Count} 个重叠样本上有 {same} 次同值（{ratio:P0}）",
                    DetectedAt: detectedAt,
                    SampleCount: pairs.Count,
                    Confidence: Math.Min(0.95, 0.5 + ratio / 2),
                    IsSuppressed: false,
                    SuppressReason: null));
            }
        }

        return findings;
    }

    /// <summary>
    /// 倍率试算：历史中心 / 当前值 ≈ 应有倍率，再吸到 10 的幂上。
    /// 例：当前 1528、历史 14~17 → 候选 0.01，换算 15.28。
    /// </summary>
    public static IReadOnlyList<ScaleCandidate> TrialScale(
        double currentScale,
        double currentValue,
        double historicalMin,
        double historicalMax,
        string? unit)
    {
        var unitText = string.IsNullOrWhiteSpace(unit) ? "" : unit;
        var center = historicalMin + (historicalMax - historicalMin) / 2;
        if (!double.IsFinite(currentValue) || !double.IsFinite(center) || Math.Abs(currentValue) < 1e-15)
        {
            return [];
        }

        var rawGuess = Math.Abs(currentValue) < 1e-15
            ? currentScale
            : currentScale * (center / currentValue);

        var candidates = new List<ScaleCandidate>();
        foreach (var scale in EnumerateScaleCandidates(rawGuess))
        {
            var converted = currentValue * scale; // offset=0 的试算口径；有偏置时界面另有说明
            var lands = converted >= historicalMin && converted <= historicalMax;
            var reason = Math.Abs(scale - currentScale) < 1e-15
                ? "当前倍率"
                : lands
                    ? "换算后落入历史正常范围"
                    : "换算后仍偏离历史范围，仅供参考";
            candidates.Add(new ScaleCandidate(scale, converted, unitText, lands, reason));
        }

        return candidates;
    }

    // ---------------- 内部检测器 ----------------

    private static void TryFrequentInvalid(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        List<TagQualityFinding> findings)
    {
        if (context.IsIdentityOrDiagnostic || ordered.Count == 0)
        {
            return;
        }

        // 无效值这一类不要求"设备在跑"：传感器全挂时产量也在掉，但无效标记本身已经是证据。
        if (!context.HasEnoughSamples(Math.Max(5, options.MinSamples / 2)))
        {
            return;
        }

        var invalid = ordered.Count(s => s.Quality is Domain.Enums.DataQuality.Invalid or Domain.Enums.DataQuality.Timeout or Domain.Enums.DataQuality.Stale);
        var ratio = (double)invalid / ordered.Count;
        if (ratio < options.InvalidRatioThreshold)
        {
            return;
        }

        findings.Add(Make(
            tag, station, TagAnomalyKind.FrequentInvalid, at, ordered.Count,
            Title: "频繁无效值",
            Evidence: $"最近 {ordered.Count} 个样本中 {invalid} 个无效/超时/过期（{ratio:P0}）",
            Confidence: Math.Min(0.95, ratio),
            CurrentValue: ordered[^1].NumericValue,
            SuppressWhen: false,
            SuppressReason: null));
    }

    private static void TryStuckValue(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        (double Min, double Max, double Median, double StdDev) stats,
        List<TagQualityFinding> findings)
    {
        // 离散/状态码天然恒定，身份字段也是 —— 一律不报"长期不变"。
        if (context.IsStatusLike || context.IsIdentityOrDiagnostic)
        {
            return;
        }

        var window = numeric.TakeLast(Math.Min(options.StuckWindow, numeric.Count)).ToList();
        if (window.Count < Math.Min(4, options.StuckWindow))
        {
            return;
        }

        var span = window.Max() - window.Min();
        var tolerance = Math.Max(options.StuckAbsTolerance, Math.Abs(stats.Max - stats.Min) * 1e-6);
        if (span > tolerance)
        {
            return;
        }

        // 文件源点位"长期不变"更可能是文件没写，交给 FileStale，避免两条重复报。
        if (tag.Source == TagDataSource.JsonFile)
        {
            return;
        }

        findings.Add(Make(
            tag, station, TagAnomalyKind.StuckValue, at, window.Count,
            Title: "数据长期不变",
            Evidence: $"最近 {window.Count} 个生产周期数值均为 {window[^1].ToString("0.####")}（变化量 {span:0.######}）",
            Confidence: 0.75,
            CurrentValue: window[^1],
            SuppressWhen: false,
            SuppressReason: null));
    }

    private static void TryScaleJump(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        (double Min, double Max, double Median, double StdDev) stats,
        List<TagQualityFinding> findings)
    {
        if (context.IsStatusLike || context.IsIdentityOrDiagnostic)
        {
            return;
        }

        if (numeric.Count < options.MinSamples)
        {
            return;
        }

        // 变点：左右两段中位数差最大的切分点。历史范围取变点左侧主体，
        // 避免把已经放大的那一段算进"正常范围"（否则候选倍率会被拉歪）。
        var change = FindChangePoint(numeric);
        var history = numeric.Take(change).ToList();
        var recent = numeric.Skip(change).ToList();
        if (history.Count < 5 || recent.Count < 3)
        {
            return;
        }

        // 历史范围用 P5~P95 抗离群；再用中位数中心做倍率猜测。
        var histStats = ComputeStats(history, options);
        var recentMedian = Median(recent);
        if (Math.Abs(histStats.Median) < 1e-15 && Math.Abs(recentMedian) < 1e-15)
        {
            return;
        }

        var ratio = Math.Abs(histStats.Median) < 1e-15
            ? double.PositiveInfinity
            : Math.Abs(recentMedian / histStats.Median);
        if (ratio < options.ScaleJumpRatio && ratio > 1.0 / options.ScaleJumpRatio)
        {
            return;
        }

        // 只有"整段偏移 + 与历史范围脱节"才给倍率候选；贴近 0 的点位用绝对差兜底。
        var outside = recentMedian > histStats.Max * options.ScaleJumpRatio
                      || (histStats.Min > 0 && recentMedian < histStats.Min / options.ScaleJumpRatio)
                      || recentMedian < histStats.Min * options.ScaleJumpRatio;

        if (!outside && ratio < options.ScaleJumpRatio)
        {
            return;
        }

        var currentScale = ordered[^1].Scale ?? tag.Scale;
        var currentValue = ordered[^1].NumericValue ?? recentMedian;
        // 倍率猜测用历史中位 / 当前值：例 15.5/1528 ≈ 0.01，再吸到 10 的幂。
        var candidates = TrialScale(currentScale, currentValue, histStats.Min, histStats.Max, tag.Unit);
        var best = candidates.FirstOrDefault(c => c.LandsInHistoricalRange && Math.Abs(c.Scale - currentScale) > 1e-15)
                   ?? candidates.FirstOrDefault(c => c.LandsInHistoricalRange);

        findings.Add(new TagQualityFinding(
            FindingId: $"scale-{station.Id}-{tag.Id}",
            Kind: TagAnomalyKind.ScaleJump,
            StationId: station.Id,
            StationCode: station.Code,
            StationName: station.Name,
            TagId: tag.Id,
            TagName: tag.Name,
            Title: "发现疑似倍率配置错误",
            Hint: TagAnomalyKind.ScaleJump.RecommendedHint(),
            Evidence: $"近期中位 {recentMedian:0.####}，历史正常范围 {histStats.Min:0.####}～{histStats.Max:0.####}（约 {ratio:0.##}×）",
            DetectedAt: at,
            SampleCount: numeric.Count,
            Confidence: Math.Min(0.95, 0.55 + Math.Min(2, Math.Log10(Math.Max(1, ratio))) * 0.15),
            IsSuppressed: false,
            SuppressReason: null,
            CurrentValue: currentValue,
            Unit: tag.Unit,
            HistoricalMin: histStats.Min,
            HistoricalMax: histStats.Max,
            CurrentScale: currentScale,
            CandidateScale: best?.Scale,
            CandidateValue: best?.ConvertedValue,
            ScaleCandidates: candidates));
    }

    /// <summary>
    /// 找中位数变点：返回左侧样本数（至少 MinJump=5、右侧至少 3）。
    /// 没有明显变点时返回 2/3 处，保持旧行为大致稳定。
    /// </summary>
    private static int FindChangePoint(IReadOnlyList<double> numeric)
    {
        const int minLeft = 5;
        const int minRight = 3;
        if (numeric.Count < minLeft + minRight)
        {
            return numeric.Count / 2;
        }

        var bestIndex = numeric.Count * 2 / 3;
        var bestScore = double.MinValue;
        for (var i = minLeft; i <= numeric.Count - minRight; i++)
        {
            var left = numeric.Take(i).ToList();
            var right = numeric.Skip(i).ToList();
            var leftMed = Median(left);
            var rightMed = Median(right);
            var leftMad = Median(left.Select(v => Math.Abs(v - leftMed)).ToList());
            var rightMad = Median(right.Select(v => Math.Abs(v - rightMed)).ToList());
            var scale = Math.Max(1e-9, Math.Max(leftMad, rightMad));
            var score = Math.Abs(rightMed - leftMed) / scale;
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private static void TryValueJump(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        (double Min, double Max, double Median, double StdDev) stats,
        List<TagQualityFinding> findings)
    {
        if (context.IsStatusLike || context.IsIdentityOrDiagnostic)
        {
            return;
        }

        if (numeric.Count < options.JumpWindow || stats.StdDev < 1e-15)
        {
            return;
        }

        // 在滑动窗口里找 |Δ| 最大的相邻点对。
        var maxZ = 0.0;
        var jumpIndex = -1;
        for (var i = options.JumpWindow; i < numeric.Count; i++)
        {
            var window = numeric.Skip(i - options.JumpWindow).Take(options.JumpWindow).ToList();
            var mean = window.Average();
            var std = StdDev(window, mean);
            if (std < 1e-15)
            {
                continue;
            }

            var delta = Math.Abs(numeric[i] - numeric[i - 1]);
            var z = delta / std;
            if (z > maxZ)
            {
                maxZ = z;
                jumpIndex = i;
            }
        }

        if (jumpIndex < 0 || maxZ < options.JumpSigma)
        {
            return;
        }

        findings.Add(Make(
            tag, station, TagAnomalyKind.ValueJump, at, numeric.Count,
            Title: "数据跳变",
            Evidence: $"第 {jumpIndex + 1} 个样本突变（|Δ|≈{Math.Abs(numeric[jumpIndex] - numeric[jumpIndex - 1]):0.####}，约 {maxZ:0.0}σ）",
            Confidence: Math.Min(0.9, maxZ / (options.JumpSigma * 2)),
            CurrentValue: numeric[jumpIndex],
            SuppressWhen: false,
            SuppressReason: null));
    }

    private static void TryNearLimit(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        List<TagQualityFinding> findings)
    {
        if (context.IsStatusLike || context.IsIdentityOrDiagnostic)
        {
            return;
        }

        var window = ordered.TakeLast(Math.Min(options.JumpWindow, ordered.Count)).ToList();
        if (window.Count < 5)
        {
            return;
        }

        // 优先用采集当时的上限快照（型号切换后仍能解释历史），没有再回落配置值。
        var upper = window.Select(s => s.UpperLimit).LastOrDefault(v => v is not null) ?? tag.UpperLimit;
        var lower = window.Select(s => s.LowerLimit).LastOrDefault(v => v is not null) ?? tag.LowerLimit;
        if (upper is null && lower is null)
        {
            return;
        }

        var values = window
            .Where(s => s.NumericValue is { } v && double.IsFinite(v))
            .Select(s => s.NumericValue!.Value)
            .ToList();
        if (values.Count < 5)
        {
            return;
        }

        int nearCount;
        string side;
        if (upper is { } u)
        {
            var band = Math.Abs(u) * options.NearLimitBandRatio;
            if (band < 1e-12)
            {
                band = options.StuckAbsTolerance;
            }

            nearCount = values.Count(v => v >= u - band && v <= u);
            side = "上限";
            if (nearCount < values.Count * options.NearLimitSampleRatio)
            {
                // 再看下限
                if (lower is not { } l)
                {
                    return;
                }

                var lowBand = Math.Abs(l) * options.NearLimitBandRatio;
                if (lowBand < 1e-12)
                {
                    lowBand = options.StuckAbsTolerance;
                }

                nearCount = values.Count(v => v >= l && v <= l + lowBand);
                side = "下限";
            }
        }
        else if (lower is { } l2)
        {
            var lowBand = Math.Abs(l2) * options.NearLimitBandRatio;
            if (lowBand < 1e-12)
            {
                lowBand = options.StuckAbsTolerance;
            }

            nearCount = values.Count(v => v >= l2 && v <= l2 + lowBand);
            side = "下限";
        }
        else
        {
            return;
        }

        var ratio = (double)nearCount / values.Count;
        if (ratio < options.NearLimitSampleRatio)
        {
            return;
        }

        findings.Add(Make(
            tag, station, TagAnomalyKind.NearLimit, at, values.Count,
            Title: $"数值长期贴近{side}",
            Evidence: $"最近 {values.Count} 件中有 {nearCount} 件贴着规格{side}（{ratio:P0}）",
            Confidence: Math.Min(0.85, ratio),
            CurrentValue: values[^1],
            SuppressWhen: false,
            SuppressReason: null));
    }

    private static void TryTypeMismatch(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        List<TagQualityFinding> findings)
    {
        // 类型对照用 RawValue（解码原值），不看换算后的工程值。
        var raws = ordered
            .Where(s => s.RawValue is { } r && double.IsFinite(r))
            .Select(s => s.RawValue!.Value)
            .ToList();
        if (raws.Count < Math.Min(5, options.MinSamples))
        {
            return;
        }

        string? evidence = null;
        var confidence = 0.6;

        switch (tag.DataType)
        {
            case PlcDataType.Int16:
                if (raws.Any(r => r < short.MinValue || r > short.MaxValue || Math.Abs(r - Math.Truncate(r)) > 1e-9))
                {
                    evidence = "原始值超出 Int16 范围或带小数，疑似类型配成了 Float/Int32";
                    confidence = 0.75;
                }

                break;
            case PlcDataType.Int32:
                if (raws.Any(r => r < int.MinValue || r > int.MaxValue || Math.Abs(r - Math.Truncate(r)) > 1e-9))
                {
                    evidence = "原始值超出 Int32 范围或带小数，疑似类型配错";
                    confidence = 0.75;
                }

                break;
            case PlcDataType.Bool:
                if (raws.Any(r => r is not (0 or 1)))
                {
                    evidence = "Bool 点位出现 0/1 以外的原始值，疑似类型应为 Int16";
                    confidence = 0.7;
                }

                break;
            case PlcDataType.Float:
            case PlcDataType.Double:
                // 浮点却长期是整数且绝对值很大：很像把 Int 当 Float 解。
                var integerish = raws.Count(r => Math.Abs(r - Math.Truncate(r)) < 1e-9 && Math.Abs(r) > 1e4);
                if (integerish >= raws.Count * 0.8)
                {
                    evidence = "浮点点位原始值长期为大整数，疑似应按 Int 类型解码";
                    confidence = 0.65;
                }

                break;
        }

        if (evidence is null)
        {
            return;
        }

        findings.Add(Make(
            tag, station, TagAnomalyKind.TypeMismatch, at, raws.Count,
            Title: "数值明显异常",
            Evidence: evidence,
            Confidence: confidence,
            CurrentValue: numeric.Count > 0 ? numeric[^1] : null,
            SuppressWhen: false,
            SuppressReason: null));
    }

    private static void TryFloatWordOrder(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        List<TagQualityFinding> findings)
    {
        if (tag.DataType is not (PlcDataType.Float or PlcDataType.Double))
        {
            return;
        }

        // 非有限值（NaN/Inf）本身就是字序/解码异常的强信号，不看 numeric（它已滤掉非有限）。
        var nonFinite = ordered.Count(s => s.NumericValue is { } v && !double.IsFinite(v));
        var total = Math.Max(1, ordered.Count);
        var nonFiniteRatio = (double)nonFinite / total;
        if (ordered.Count >= 5 && nonFiniteRatio >= options.FloatNonFiniteRatio)
        {
            findings.Add(Make(
                tag, station, TagAnomalyKind.FloatWordOrder, at, ordered.Count,
                Title: "浮点数异常",
                Evidence: $"非有限浮点值占比 {nonFiniteRatio:P0}，疑似 PLC 字序/字节序解码错误",
                Confidence: Math.Min(0.9, 0.55 + nonFiniteRatio),
                CurrentValue: numeric.Count > 0 ? numeric[^1] : null,
                SuppressWhen: false,
                SuppressReason: null));
            return;
        }

        var window = numeric.TakeLast(Math.Min(options.JumpWindow * 2, numeric.Count)).ToList();
        if (window.Count < 5)
        {
            return;
        }

        // 量级爆炸：|v| 中位数远超限值量级，也像字序反了。
        var absMedian = Median(window.Select(Math.Abs).ToList());
        var limitScale = Math.Max(
            Math.Abs(tag.UpperLimit ?? 0),
            Math.Abs(tag.LowerLimit ?? 0));
        if (limitScale > 1e-9 && absMedian > limitScale * 1e4 && absMedian > 1e6)
        {
            findings.Add(Make(
                tag, station, TagAnomalyKind.FloatWordOrder, at, window.Count,
                Title: "浮点数异常",
                Evidence: $"|值| 中位 {absMedian:0.###E+0} 远超规格量级 {limitScale:0.####}，疑似 PLC 字序配置错误",
                Confidence: 0.65,
                CurrentValue: numeric[^1],
                SuppressWhen: false,
                SuppressReason: null));
        }
    }

    private static void TryFileStale(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        IReadOnlyList<double> numeric,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        List<TagQualityFinding> findings)
    {
        if (tag.Source != TagDataSource.JsonFile)
        {
            return;
        }

        var window = ordered.TakeLast(Math.Min(options.StuckWindow, ordered.Count)).ToList();
        if (window.Count < 4)
        {
            return;
        }

        // 优先看归档 CRC：内容完全没变，比"值恰好相同"硬得多。
        var crcs = window.Where(s => s.ArchiveCrc32 is not null).Select(s => s.ArchiveCrc32!.Value).ToList();
        if (crcs.Count >= 3 && crcs.Distinct().Count() == 1)
        {
            findings.Add(Make(
                tag, station, TagAnomalyKind.FileStale, at, window.Count,
                Title: "文件数据未更新",
                Evidence: $"最近 {window.Count} 次采集归档内容完全一致（CRC32=0x{crcs[0]:X8}）",
                Confidence: 0.85,
                CurrentValue: window[^1].NumericValue,
                SuppressWhen: false,
                SuppressReason: null));
            return;
        }

        // 没有 CRC 时退回"值长期不变"，但提示改查文件输出。
        if (numeric.Count >= 4)
        {
            var tail = numeric.TakeLast(Math.Min(options.StuckWindow, numeric.Count)).ToList();
            var span = tail.Max() - tail.Min();
            var tolerance = Math.Max(options.StuckAbsTolerance, Math.Abs(tail.Max()) * 1e-9);
            if (span <= tolerance)
            {
                findings.Add(Make(
                    tag, station, TagAnomalyKind.FileStale, at, tail.Count,
                    Title: "文件数据未更新",
                    Evidence: $"文件源点位最近 {tail.Count} 件数值均为 {tail[^1]:0.####}",
                    Confidence: 0.7,
                    CurrentValue: tail[^1],
                    SuppressWhen: false,
                    SuppressReason: null));
            }
        }
    }

    private static void TryPeriodicLoss(
        TagDefinition tag,
        Station station,
        IReadOnlyList<TagQualitySample> ordered,
        TagAnalysisContext context,
        TagQualityOptions options,
        DateTime at,
        List<TagQualityFinding> findings)
    {
        if (context.ProductionCycleCount <= 0 || ordered.Count == 0)
        {
            return;
        }

        // 应采周期数取生产周期数（同型号优先已在上游按型号取样）。
        var expected = context.ProductionCycleCount;
        var present = ordered.Select(s => s.PalletCode).Where(c => !string.IsNullOrEmpty(c)).Distinct().Count();
        if (present == 0)
        {
            present = ordered.Count;
        }

        var missingRatio = 1.0 - (double)present / expected;
        if (expected < options.MinProductionCycles || missingRatio < options.PeriodicLossRatio)
        {
            return;
        }

        findings.Add(Make(
            tag, station, TagAnomalyKind.PeriodicLoss, at, present,
            Title: "周期性丢失",
            Evidence: $"生产周期 {expected} 次，该点位仅采到 {present} 次（缺失 {missingRatio:P0}）",
            Confidence: Math.Min(0.9, missingRatio * 2),
            CurrentValue: ordered[^1].NumericValue,
            // 产量爬坡/换型会导致缺样，样本不够时不压、够了才报。
            SuppressWhen: false,
            SuppressReason: null));
    }

    // ---------------- 工具 ----------------

    private static TagQualityFinding Make(
        TagDefinition tag,
        Station station,
        TagAnomalyKind kind,
        DateTime at,
        int sampleCount,
        string Title,
        string Evidence,
        double Confidence,
        double? CurrentValue,
        bool SuppressWhen,
        string? SuppressReason)
        => new(
            FindingId: $"{kind.ToString().ToLowerInvariant()}-{station.Id}-{tag.Id}",
            Kind: kind,
            StationId: station.Id,
            StationCode: station.Code,
            StationName: station.Name,
            TagId: tag.Id,
            TagName: tag.Name,
            Title: Title,
            Hint: kind.RecommendedHint(),
            Evidence: Evidence,
            DetectedAt: at,
            SampleCount: sampleCount,
            Confidence: Math.Clamp(Confidence, 0, 1),
            IsSuppressed: SuppressWhen,
            SuppressReason: SuppressReason,
            CurrentValue: CurrentValue,
            Unit: tag.Unit,
            CurrentScale: tag.Scale);

    private static (double Min, double Max, double Median, double StdDev) ComputeStats(
        IReadOnlyList<double> values,
        TagQualityOptions options)
    {
        if (values.Count == 0)
        {
            return (0, 0, 0, 0);
        }

        var sorted = values.OrderBy(v => v).ToList();
        var min = Percentile(sorted, options.HistoryLowPercentile);
        var max = Percentile(sorted, options.HistoryHighPercentile);
        var median = Percentile(sorted, 50);
        var std = StdDev(values, values.Average());
        return (min, max, median, std);
    }

    private static double Percentile(IReadOnlyList<double> sortedAscending, double percentile)
    {
        if (sortedAscending.Count == 0)
        {
            return 0;
        }

        if (sortedAscending.Count == 1)
        {
            return sortedAscending[0];
        }

        var rank = (percentile / 100.0) * (sortedAscending.Count - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        if (low == high)
        {
            return sortedAscending[low];
        }

        var weight = rank - low;
        return sortedAscending[low] * (1 - weight) + sortedAscending[high] * weight;
    }

    private static double Median(IReadOnlyList<double> values)
        => Percentile(values.OrderBy(v => v).ToList(), 50);

    private static double StdDev(IReadOnlyList<double> values, double mean)
    {
        if (values.Count < 2)
        {
            return 0;
        }

        var sum = values.Sum(v => (v - mean) * (v - mean));
        return Math.Sqrt(sum / (values.Count - 1));
    }

    private static string NormalizeAddress(string address)
        => address.Trim().Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();

    /// <summary>围绕猜测值给出 10 的幂候选（含当前倍率），按接近程度排序、最多 5 个。</summary>
    private static IEnumerable<double> EnumerateScaleCandidates(double rawGuess)
    {
        var set = new List<double>();
        if (double.IsFinite(rawGuess) && Math.Abs(rawGuess) > 1e-15)
        {
            // 先把"接近 10 的幂"的候选放前面：现场倍率几乎总是 0.01/0.1/1/10 这种。
            var power = Math.Round(Math.Log10(Math.Abs(rawGuess)));
            var snapped = Math.Pow(10, power) * Math.Sign(rawGuess);
            if (Math.Abs(Math.Log10(Math.Abs(snapped / rawGuess))) < 0.5)
            {
                set.Add(snapped);
            }

            set.Add(rawGuess);
            for (var p = power - 2; p <= power + 2; p++)
            {
                var v = Math.Pow(10, p) * Math.Sign(rawGuess);
                if (!set.Contains(v))
                {
                    set.Add(v);
                }
            }
        }

        // 常用倍率兜底，保证界面总有可点的候选。
        foreach (var preset in new[] { 0.001, 0.01, 0.1, 1.0, 10.0, 100.0, 1000.0 })
        {
            if (!set.Contains(preset))
            {
                set.Add(preset);
            }
        }

        var guessLog = Math.Log10(Math.Abs(rawGuess) < 1e-15 ? 1 : Math.Abs(rawGuess));
        return set
            .OrderBy(v => Math.Abs(Math.Log10(Math.Abs(v) < 1e-15 ? 1e-15 : Math.Abs(v)) - guessLog))
            .Take(5);
    }
}
