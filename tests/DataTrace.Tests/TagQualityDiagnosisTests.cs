using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// 智能点位诊断纯算法测试：10 类异常的正例、误报抑制（停机/状态码/样本不足）与倍率试算。
/// </summary>
public class TagQualityDiagnosisTests
{
    private static Station MakeStation(int id = 1, string code = "ST020")
        => new()
        {
            Id = id,
            Code = code,
            Name = "测试站",
            Enabled = true
        };

    private static TagDefinition MakeTag(
        int id = 10,
        string name = "测试压力",
        PlcDataType dataType = PlcDataType.Float,
        TagDataSource source = TagDataSource.Plc,
        TagEvaluationMode mode = TagEvaluationMode.NumericRange,
        TagPurpose purpose = TagPurpose.QualityMeasurement,
        double scale = 1,
        double? upper = null,
        double? lower = null)
        => new()
        {
            Id = id,
            Name = name,
            Address = $"D{id}",
            DataType = dataType,
            Source = source,
            EvaluationMode = mode,
            Purpose = purpose,
            Scale = scale,
            UpperLimit = upper,
            LowerLimit = lower,
            Unit = "kPa",
            Enabled = true
        };

    private static TagQualitySample Sample(
        DateTime time,
        double? value,
        double? raw = null,
        DataQuality quality = DataQuality.Normal,
        string recipe = "A",
        string pallet = "",
        uint? crc = null,
        double? upper = null,
        double? lower = null)
        => new()
        {
            Time = time,
            NumericValue = value,
            RawValue = raw ?? value,
            Scale = 1,
            Quality = quality,
            RecipeCode = recipe,
            PalletCode = string.IsNullOrEmpty(pallet) ? $"P{time.Ticks}" : pallet,
            UpperLimit = upper,
            LowerLimit = lower,
            ArchiveCrc32 = crc
        };

    private static TagAnalysisContext Running(int sampleCount, int cycles = 100)
        => new(sampleCount, cycles, EquipmentRunning: true, IsStatusLike: false, IsIdentityOrDiagnostic: false, DominantRecipeCode: "A");

    private static IReadOnlyList<TagQualitySample> Series(params double[] values)
    {
        var start = new DateTime(2026, 12, 1, 8, 0, 0);
        return values
            .Select((v, i) => Sample(start.AddSeconds(i * 30), v, pallet: $"P{i}"))
            .ToList();
    }

    [Fact]
    public void StuckValue_Reports_WhenRecentSamplesConstant()
    {
        var tag = MakeTag();
        var station = MakeStation();
        // 有正常波动 + 最近 12 件恒定 → 报长期不变
        var values = Enumerable.Range(0, 10).Select(i => 15.0 + (i % 3) * 0.2)
            .Concat(Enumerable.Repeat(15.28, 12))
            .ToArray();
        var samples = Series(values);

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count));

        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.StuckValue);
    }

    [Fact]
    public void StuckValue_Suppressed_ForStatusCode()
    {
        var tag = MakeTag(mode: TagEvaluationMode.StatusCodeMap, dataType: PlcDataType.Int16);
        var station = MakeStation();
        var samples = Series(Enumerable.Repeat(1.0, 30).ToArray());

        var findings = TagQualityAnalyzer.Analyze(
            tag, station, samples,
            new TagAnalysisContext(30, 100, true, IsStatusLike: true, IsIdentityOrDiagnostic: false, DominantRecipeCode: "A"));

        Assert.DoesNotContain(findings, f => f.Kind == TagAnomalyKind.StuckValue);
    }

    [Fact]
    public void StuckValue_Suppressed_WhenEquipmentStopped()
    {
        var tag = MakeTag();
        var station = MakeStation();
        var samples = Series(Enumerable.Repeat(15.0, 30).ToArray());

        var findings = TagQualityAnalyzer.Analyze(
            tag, station, samples,
            new TagAnalysisContext(30, 0, EquipmentRunning: false, IsStatusLike: false, IsIdentityOrDiagnostic: false, DominantRecipeCode: null));

        Assert.DoesNotContain(findings, f => f.Kind == TagAnomalyKind.StuckValue);
    }

    [Fact]
    public void ScaleJump_Reports_WithCandidateScale()
    {
        var tag = MakeTag(scale: 1, upper: 20);
        var station = MakeStation();
        // 历史 14~17（模拟测试压力），最近放大 100 倍到 ~1528
        var history = Enumerable.Range(0, 20).Select(i => 14.0 + (i % 4) * 1.0).ToList();
        var values = history.Concat(Enumerable.Repeat(1528.0, 10)).ToArray();
        var samples = Series(values);

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count));
        var finding = Assert.Single(findings, f => f.Kind == TagAnomalyKind.ScaleJump);

        Assert.Equal("发现疑似倍率配置错误", finding.Title);
        Assert.NotNull(finding.CandidateScale);
        // 候选 0.01 换算 15.28，落在历史范围
        Assert.Equal(0.01, finding.CandidateScale!.Value, 3);
        Assert.NotNull(finding.CandidateValue);
        Assert.InRange(finding.CandidateValue!.Value, 14, 17);
    }

    [Fact]
    public void TrialScale_ReturnsPowerOfTenCandidate()
    {
        // 例：1528 kPa，历史 14~17，当前倍率 1 → 候选 0.01 → 15.28
        var candidates = TagQualityAnalyzer.TrialScale(1, 1528, 14, 17, "kPa");

        var hit = Assert.Single(candidates, c => c.LandsInHistoricalRange && Math.Abs(c.Scale - 0.01) < 1e-9);
        Assert.Equal(15.28, hit.ConvertedValue, 2);
        Assert.Equal("kPa", hit.Unit);
    }

    [Fact]
    public void ValueJump_Reports_OnSpike()
    {
        var tag = MakeTag();
        var station = MakeStation();
        var random = new Random(42);
        var values = Enumerable.Range(0, 25).Select(_ => 15.0 + random.NextDouble() * 0.2).ToList();
        values.Add(80.0); // 尖峰
        var samples = Series(values.ToArray());

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.ValueJump);
    }

    [Fact]
    public void FrequentInvalid_Reports_HighInvalidRatio()
    {
        var tag = MakeTag();
        var station = MakeStation();
        var start = new DateTime(2026, 12, 1, 8, 0, 0);
        var samples = Enumerable.Range(0, 30)
            .Select(i => Sample(
                start.AddSeconds(i * 30),
                value: i % 3 == 0 ? null : 15.0,
                quality: i % 3 == 0 ? DataQuality.Invalid : DataQuality.Normal,
                pallet: $"P{i}"))
            .ToList();

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.FrequentInvalid);
    }

    [Fact]
    public void NearLimit_Reports_WhenClusteredAtUpper()
    {
        var tag = MakeTag(upper: 20, lower: 0);
        var station = MakeStation();
        var samples = Series(Enumerable.Repeat(19.95, 25).ToArray())
            .Select((s, i) => Sample(s.Time, s.NumericValue, s.RawValue, upper: 20, lower: 0, pallet: s.PalletCode))
            .ToList();

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.NearLimit);
    }

    [Fact]
    public void TypeMismatch_Reports_Int16WithFractionalRaw()
    {
        var tag = MakeTag(dataType: PlcDataType.Int16);
        var station = MakeStation();
        var samples = Series(1.5, 2.25, 3.75, 4.5, 5.125, 6.0, 7.5, 8.25);

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count, 20));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.TypeMismatch);
    }

    [Fact]
    public void FloatWordOrder_Reports_HighNonFiniteRatio()
    {
        var tag = MakeTag(dataType: PlcDataType.Float);
        var station = MakeStation();
        var start = new DateTime(2026, 12, 1, 8, 0, 0);
        var samples = Enumerable.Range(0, 20)
            .Select(i => Sample(
                start.AddSeconds(i * 30),
                value: i % 2 == 0 ? double.NaN : 15.0,
                quality: i % 2 == 0 ? DataQuality.Invalid : DataQuality.Normal,
                pallet: $"P{i}"))
            .ToList();

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count, 20));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.FloatWordOrder);
    }

    [Fact]
    public void FileStale_Reports_WhenArchiveCrcUnchanged()
    {
        var tag = MakeTag(source: TagDataSource.JsonFile);
        var station = MakeStation();
        var start = new DateTime(2026, 12, 1, 8, 0, 0);
        var samples = Enumerable.Range(0, 10)
            .Select(i => Sample(start.AddSeconds(i * 30), 15.0 + i * 0.01, crc: 0xABCD1234, pallet: $"P{i}"))
            .ToList();

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count, 20));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.FileStale);
    }

    [Fact]
    public void PeriodicLoss_Reports_WhenManyCyclesMissing()
    {
        var tag = MakeTag();
        var station = MakeStation();
        // 100 个生产周期只采到 50 件
        var samples = Series(Enumerable.Repeat(15.0, 50).ToArray());

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count, cycles: 100));
        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.PeriodicLoss);
    }

    [Fact]
    public void ConfigDuplicate_Reports_SameAddress()
    {
        var station = MakeStation();
        var tagA = MakeTag(id: 1, name: "压力A");
        var tagB = MakeTag(id: 2, name: "压力B");
        tagB.Address = tagA.Address;

        var findings = TagQualityAnalyzer.AnalyzeConfigDuplicates(
            [(tagA, station), (tagB, station)],
            DateTime.Now);

        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.DuplicateTag && f.TagId == 2);
    }

    [Fact]
    public void PairwiseDuplicate_Reports_IdenticalValues()
    {
        var station = MakeStation();
        var tagA = MakeTag(id: 1, name: "A");
        var tagB = MakeTag(id: 2, name: "B");
        var start = new DateTime(2026, 12, 1, 8, 0, 0);
        var samplesA = Enumerable.Range(0, 25)
            .Select(i => Sample(start.AddSeconds(i), 15.0, pallet: $"P{i}"))
            .ToList();
        var samplesB = Enumerable.Range(0, 25)
            .Select(i => Sample(start.AddSeconds(i), 15.0, pallet: $"P{i}"))
            .ToList();

        var findings = TagQualityAnalyzer.AnalyzePairwiseDuplicates(
            station,
            [(tagA, samplesA), (tagB, samplesB)],
            TagQualityOptions.Default,
            DateTime.Now);

        Assert.Contains(findings, f => f.Kind == TagAnomalyKind.DuplicateTag);
    }

    [Fact]
    public void InsufficientSamples_ProducesNoProcessFindings()
    {
        var tag = MakeTag();
        var station = MakeStation();
        var samples = Series(1, 2, 3);

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count, cycles: 100));

        Assert.DoesNotContain(findings, f => f.Kind is TagAnomalyKind.StuckValue
            or TagAnomalyKind.ScaleJump
            or TagAnomalyKind.ValueJump
            or TagAnomalyKind.NearLimit);
    }

    [Fact]
    public void IdentityPurpose_Suppressed()
    {
        var tag = MakeTag(purpose: TagPurpose.Identity);
        var station = MakeStation();
        var samples = Series(Enumerable.Repeat(42.0, 30).ToArray());

        var findings = TagQualityAnalyzer.Analyze(
            tag, station, samples,
            new TagAnalysisContext(30, 100, true, IsStatusLike: false, IsIdentityOrDiagnostic: true, DominantRecipeCode: "A"));

        Assert.DoesNotContain(findings, f => f.Kind is TagAnomalyKind.StuckValue
            or TagAnomalyKind.ScaleJump
            or TagAnomalyKind.ValueJump);
    }

    [Fact]
    public void ScaleCandidate_LandsInHistoricalRange()
    {
        var candidates = TagQualityAnalyzer.TrialScale(1, 1528, 14, 17, "kPa");
        Assert.NotEmpty(candidates);
        Assert.Contains(candidates, c => c.LandsInHistoricalRange);
        // 当前倍率 1 换算 1528，不会落在 14~17
        Assert.Contains(candidates, c => Math.Abs(c.Scale - 1) < 1e-9 && !c.LandsInHistoricalRange);
    }

    [Fact]
    public void Options_MinSamples_GuardsFalsePositives()
    {
        var tag = MakeTag();
        var station = MakeStation();
        // 恰好 5 个恒定样本，默认 MinSamples=20 → 不报长期不变
        var samples = Series(15, 15, 15, 15, 15);

        var findings = TagQualityAnalyzer.Analyze(tag, station, samples, Running(samples.Count, cycles: 50));

        Assert.DoesNotContain(findings, f => f.Kind == TagAnomalyKind.StuckValue);
    }
}
