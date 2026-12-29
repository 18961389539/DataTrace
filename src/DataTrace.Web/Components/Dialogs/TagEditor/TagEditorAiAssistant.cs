using System.Globalization;
using DataTrace.Application.AiAssistant;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Reporting;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Web.Components.Dialogs;

public partial class TagEditDialog
{
    [Inject] private IServiceProvider Services { get; set; } = default!;

    internal TagAiAdvice? _aiAdvice;
    internal bool _aiBusy;
    internal bool _showTagTableImporter;
    internal string _tagTableRawText = "";
    internal string? _tagTableParseError;

    internal void RunAiCheckCurrentConfig()
    {
        var qualityCache = Services.GetService<ITagQualityDiagnosisCache>();
        var conflictSummary = AddressConflicts.Count == 0
            ? null
            : $"{AddressConflicts.Count} 处冲突（{ConflictPanelTitle(AddressConflicts)}）";
        _aiAdvice = TagConfigAiAdvisor.CheckCurrentConfig(
            _tag,
            _addressError,
            conflictSummary,
            IgnoredConfigurations,
            qualityCache?.Current);
    }

    internal async Task RunAiAnalyzeTrialReadAsync()
    {
        _aiBusy = true;
        try
        {
            var history = await LoadTagHistoryValuesAsync().ConfigureAwait(false);
            var raw = _lastSample is { Ok: true } sample ? sample.RawNumeric : null;
            _aiAdvice = TagConfigAiAdvisor.AnalyzeTrialRead(_tag, raw, ConvertedNumeric, history);
        }
        finally
        {
            _aiBusy = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    internal async Task RunAiRecommendScaleAsync()
    {
        _aiBusy = true;
        try
        {
            var history = await LoadTagHistoryValuesAsync().ConfigureAwait(false);
            var raw = _lastSample is { Ok: true } sample ? sample.RawNumeric : null;
            _aiAdvice = TagConfigAiAdvisor.RecommendScale(_tag, raw, history);
        }
        finally
        {
            _aiBusy = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    internal void RunAiCheckAddressConflict()
    {
        var conflictSummary = AddressConflicts.Count == 0
            ? null
            : $"{AddressConflicts.Count} 处冲突（{ConflictPanelTitle(AddressConflicts)}）";
        _aiAdvice = TagConfigAiAdvisor.CheckAddressConflict(_tag, _addressError, conflictSummary);
    }

    internal void RunAiCheckLimits()
    {
        _aiAdvice = TagConfigAiAdvisor.CheckLimits(_tag, LimitIssues, Recipes);
    }

    internal void ToggleTagTableImporter()
    {
        _showTagTableImporter = !_showTagTableImporter;
        _tagTableParseError = null;
    }

    internal void ApplyTagTableDraft()
    {
        _tagTableParseError = null;
        var parsed = TagConfigAiAdvisor.ParseTagTableDraft(_tagTableRawText);
        if (parsed is null)
        {
            _tagTableParseError = "未能识别有效点位行，请按「名称, 地址, 类型, 倍率, 单位, 下限, 上限」格式粘贴。";
            return;
        }

        _tag.Name = parsed.Name;
        _tag.Address = parsed.Address;
        _tag.DataType = parsed.DataType;
        _tag.Scale = parsed.Scale;
        if (!string.IsNullOrWhiteSpace(parsed.Unit))
        {
            _tag.Unit = parsed.Unit;
        }

        if (parsed.LowerLimit is not null)
        {
            _tag.LowerLimit = parsed.LowerLimit;
        }

        if (parsed.UpperLimit is not null)
        {
            _tag.UpperLimit = parsed.UpperLimit;
        }

        _aiAdvice = new TagAiAdvice(
            ActionTitle: "AI 识别点表",
            EvidenceStatus: AiEvidenceStatus.PendingVerification,
            Summary: $"已将点位「{parsed.Name}」（{parsed.Address}，{parsed.DataType}，倍率 {parsed.Scale}）填入当前草稿，尚未保存到数据库。",
            Findings: ["请核对数据类型、地址与限值后再点击「保存并下发」。"],
            ComparisonRows:
            [
                new("点位名称", "草稿已更新", parsed.Name),
                new("地址 / 类型", "草稿已更新", $"{parsed.Address} / {parsed.DataType}"),
                new("倍率 / 单位", "草稿已更新", $"{parsed.Scale:0.######} {parsed.Unit ?? ""}".Trim())
            ]);
        _showTagTableImporter = false;
    }

    internal void ApplySuggestedScale(double scale)
    {
        _tag.Scale = scale;
        _aiAdvice = new TagAiAdvice(
            ActionTitle: "AI 推荐倍率（已填入草稿）",
            EvidenceStatus: _aiAdvice?.EvidenceStatus ?? AiEvidenceStatus.PendingVerification,
            Summary: $"已将倍率 {scale:0.######} 填入当前编辑草稿（尚未保存），请核对实时工程值与标准件读数。",
            Findings: _aiAdvice?.Findings ?? [],
            ComparisonRows: _aiAdvice?.ComparisonRows ?? [],
            Caution: "仅修改弹窗草稿；确认无误后需点击「保存并下发」。");
    }

    internal async Task RunAiBacktestAsync()
    {
        var backtest = Services.GetService<IConfigurationBacktestService>();
        if (backtest is null || _tag.Id <= 0 || Station is null)
        {
            _aiAdvice = new TagAiAdvice(
                ActionTitle: "AI 历史回测",
                EvidenceStatus: AiEvidenceStatus.InsufficientData,
                Summary: _tag.Id <= 0
                    ? "新建点位尚未落库，暂无历史采集记录可回测。"
                    : "历史回测服务不可用，请到「配置回测」页面运行完整回测。",
                Findings: [],
                ComparisonRows: []);
            return;
        }

        _aiBusy = true;
        try
        {
            var overrides = new List<ConfigurationBacktestOverride>
            {
                new($"tag:{_tag.Id}:Scale", _tag.Scale.ToString(CultureInfo.InvariantCulture)),
                new($"tag:{_tag.Id}:Offset", _tag.Offset.ToString(CultureInfo.InvariantCulture))
            };
            if (_tag.LowerLimit is { } low)
            {
                overrides.Add(new($"tag:{_tag.Id}:LowerLimit", low.ToString(CultureInfo.InvariantCulture)));
            }

            if (_tag.UpperLimit is { } high)
            {
                overrides.Add(new($"tag:{_tag.Id}:UpperLimit", high.ToString(CultureInfo.InvariantCulture)));
            }

            var result = await backtest.RunAsync(new ConfigurationBacktestRequest
            {
                From = DateTime.Today.AddDays(-7),
                To = DateTime.Now,
                StationId = Station.Id,
                Overrides = overrides,
                MaxRecords = 2000
            }).ConfigureAwait(false);

            var m = result.Metrics;
            var delta = m.NewPassRate - m.OriginalPassRate;
            _aiAdvice = new TagAiAdvice(
                ActionTitle: "AI 历史回测（近 7 天）",
                EvidenceStatus: m.EvaluatedCount > 0 ? AiEvidenceStatus.Statistical : AiEvidenceStatus.InsufficientData,
                Summary: m.EvaluatedCount > 0
                    ? $"回测 {m.EvaluatedCount} 条记录：OK→NG {m.NewDefects} 条，NG→OK {m.FixedDefects} 条，直通率变化 {delta:+0.0%;-0.0%;0.0%}。"
                    : "近 7 天暂无可用历史记录进行回测。",
                Findings:
                [
                    $"原配置合格率 {m.OriginalPassRate:P1} → 候选配置合格率 {m.NewPassRate:P1}。",
                    result.Disclaimer
                ],
                ComparisonRows:
                [
                    new("回测样本数", m.EvaluatedCount.ToString(CultureInfo.InvariantCulture), m.EvaluatedCount.ToString(CultureInfo.InvariantCulture)),
                    new("合格率", m.OriginalPassRate.ToString("P1"), m.NewPassRate.ToString("P1")),
                    new("判定反转", "—", $"OK→NG {m.NewDefects} / NG→OK {m.FixedDefects}")
                ],
                Caution: "回测全程只读，绝不改写历史数据；实际保存仍需工程师确认。");
        }
        catch (Exception ex)
        {
            _aiAdvice = new TagAiAdvice(
                ActionTitle: "AI 历史回测",
                EvidenceStatus: AiEvidenceStatus.InsufficientData,
                Summary: $"历史回测执行失败：{ex.Message}",
                Findings: [],
                ComparisonRows: []);
        }
        finally
        {
            _aiBusy = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task<IReadOnlyList<double>?> LoadTagHistoryValuesAsync()
    {
        var reports = Services.GetService<IReportService>();
        if (reports is null || _tag.Id <= 0)
        {
            return null;
        }

        try
        {
            var points = await reports
                .GetTrendAsync(DateTime.Today.AddDays(-7), DateTime.Now, _tag.Id, null, 200)
                .ConfigureAwait(false);
            return points.Select(p => p.Value).ToList();
        }
        catch
        {
            return null;
        }
    }
}
