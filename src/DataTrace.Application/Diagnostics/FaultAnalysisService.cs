namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 规则版的建议生成：把命中项变成"先看什么、再看什么"。
/// </summary>
/// <remarks>
/// 这一层刻意是接口而不是 sealed 类：将来接大模型时，只要换实现，
/// 上层的诊断流程与界面都不用动 —— 换句话说，"自然语言解释"是可插拔的，
/// 而不是重写一遍。
/// </remarks>
public sealed class RuleBasedFaultSuggestionService : IFaultSuggestionService
{
    /// <summary>
    /// 按排查次序给出动作清单：一句话一条。
    /// </summary>
    /// <remarks>
    /// 只给<b>命中项</b>的动作，且按阶段顺序排。早段的异常是根因，
    /// 所以它的动作排在最前；后面的即便也异常，也只是连带现象。
    /// </remarks>
    public IReadOnlyList<string> SuggestActions(FaultStationDiagnosis diagnosis)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);

        var actions = new List<string>();
        foreach (var finding in diagnosis.Evaluation.Findings.OrderBy(item => (int)item.Stage))
        {
            var action = finding.Action ?? finding.Stage.Action();
            if (!actions.Contains(action, StringComparer.Ordinal))
            {
                actions.Add(action);
            }
        }

        return actions;
    }

    /// <summary>
    /// 汇总成一句话的建议。
    /// </summary>
    /// <remarks>
    /// 句式固定为"先……再……"：现场拿到这句话就知道第一步动哪里，
    /// 而不是拿到一串没有优先级的名词。
    /// </remarks>
    public string ComposeAdvice(FaultStationDiagnosis diagnosis)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);

        var actions = SuggestActions(diagnosis);
        if (actions.Count == 0)
        {
            return diagnosis.Evaluation.IsHealthy
                ? "未发现异常，维持现状即可。"
                : "证据不足，暂无法给出方向；建议先确认采集是否在运行。";
        }

        return actions.Count == 1
            ? $"建议{actions[0]}。"
            : $"建议先{actions[0]}，再{actions[1]}。";
    }
}

/// <summary>
/// 诊断服务：收集证据 → 规则判定 → 出结论与建议。
/// </summary>
/// <remarks>
/// 这一层是纯编排，不含任何判定逻辑：判定全在 <see cref="DiagnosticRuleEngine"/> 里，
/// 取数全在 <see cref="IFaultEvidenceCollector"/> 里。因此单测可以分别覆盖两半，
/// 端到端只需喂一包证据。
/// </remarks>
public sealed class FaultAnalysisService : IFaultAnalysisService
{
    private readonly IFaultEvidenceCollector _collector;
    private readonly DiagnosticRuleEngine _engine;
    private readonly IFaultSuggestionService _suggestions;
    private readonly FaultDiagnosisOptions _options;

    public FaultAnalysisService(
        IFaultEvidenceCollector collector,
        DiagnosticRuleEngine engine,
        IFaultSuggestionService suggestions,
        FaultDiagnosisOptions? options = null)
    {
        _collector = collector;
        _engine = engine;
        _suggestions = suggestions;
        _options = options ?? FaultDiagnosisOptions.Default;
    }

    public async Task<FaultDiagnosisReport> DiagnoseAsync(
        FaultDiagnosisRequest request,
        CancellationToken cancellationToken = default)
    {
        var options = _options with
        {
            LookbackMinutes = request.LookbackMinutes is > 0 ? request.LookbackMinutes.Value : _options.LookbackMinutes
        };

        var snapshots = await _collector.CollectAsync(request, cancellationToken).ConfigureAwait(false);

        var stations = snapshots
            .Select(snapshot =>
            {
                var evaluation = _engine.Evaluate(snapshot, options);
                var diagnosis = new FaultStationDiagnosis(
                    snapshot.StationCode,
                    snapshot.StationName,
                    snapshot.StationId,
                    snapshot.PlcConnectionId,
                    snapshot.PlcName,
                    evaluation,
                    options);
                return (Diagnosis: diagnosis, Advice: _suggestions.ComposeAdvice(diagnosis));
            })
            .ToList();

        var abnormal = stations.Count(station => station.Diagnosis.Evaluation.PrimaryStage is not null);
        var summary = stations.Count == 0
            ? "没有可诊断的工站（工站未启用或未配置）。"
            : abnormal == 0
                ? $"已诊断 {stations.Count} 个工站，未发现异常。"
                : $"已诊断 {stations.Count} 个工站，{abnormal} 个存在异常；"
                  + $"主方向分布：{string.Join("，", stations.Where(s => s.Diagnosis.PrimaryDirection is not null).GroupBy(s => s.Diagnosis.PrimaryDirection!).Select(g => $"{g.Key} {g.Count()} 个"))}。";

        return new FaultDiagnosisReport(
            DateTime.Now,
            TimeSpan.FromMinutes(options.LookbackMinutes),
            stations.Select(item => item.Diagnosis).ToList(),
            summary,
            stations.ToDictionary(item => item.Diagnosis.StationCode, item => item.Advice, StringComparer.OrdinalIgnoreCase));
    }
}
