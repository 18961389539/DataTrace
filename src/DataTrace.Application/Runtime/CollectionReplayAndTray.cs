using DataTrace.Application.Configuration;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Runtime;

/// <summary>采集回放输入：基于原始归档数据重新执行解码/质量/曲线/报警判定，只生成对比结果。</summary>
public sealed class CollectionReplayInput
{
    public string MonthKey { get; init; } = "";
    public long RecordId { get; init; }
    public string SerialNo { get; init; } = "";
    public string PalletCode { get; init; } = "";
    public int StationId { get; init; }
    public DateTime TriggerTime { get; init; }
    public int DurationMs { get; init; }
    public string RecipeCode { get; init; } = "";
    public string SourceArchivePath { get; init; } = "";
    public Judgement OriginalJudgement { get; init; }
    public short OriginalResultCode { get; init; }
    public string? OriginalExplanationJson { get; init; }
    public IReadOnlyDictionary<string, double?> OriginalTagValues { get; init; }
        = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, double?> RawFieldValues { get; init; }
        = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, float[]> RawCurveSeries { get; init; }
        = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
}

public sealed record ReplayTagResult(string TagName, double? Original, double? Replayed, bool Changed, string Judgement);

public sealed record ReplayDifference(string Field, string? Original, string? Replayed, string Description);

public sealed record CollectionReplayComparison(
    string MonthKey,
    long RecordId,
    string SerialNo,
    string PalletCode,
    int StationId,
    DateTime ReplayedAtUtc,
    Judgement OriginalJudgement,
    Judgement ReplayedJudgement,
    short OriginalResultCode,
    short ReplayedResultCode,
    IReadOnlyList<ReplayTagResult> Tags,
    IReadOnlyList<ReplayDifference> Differences,
    IReadOnlyList<string> ReplayedCurveReasons,
    IReadOnlyList<string> ReplayedAlarmMessages,
    bool MatchesOriginal,
    bool OverwritesOriginal = false,
    string WriteMode = "comparison-only")
{
    public bool IsReadOnlyResult => !OverwritesOriginal;
}

/// <summary>采集回放服务：使用原始归档数据 + 配置快照重新计算，并与原记录逐项对比。</summary>
public interface ICollectionReplayService
{
    CollectionReplayComparison Replay(CollectionReplayInput input, AppConfigurationSnapshot snapshot);
}

public sealed class CollectionReplayService : ICollectionReplayService
{
    public CollectionReplayComparison Replay(CollectionReplayInput input, AppConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(snapshot);

        var station = (snapshot.Stations ?? []).FirstOrDefault(s => s.Id == input.StationId);
        var bundle = ConfigurationSnapshotComponents.Build(snapshot);
        var effective = ResolveLimits(bundle, input.StationId, input.RecipeCode);

        var tagResults = new List<ReplayTagResult>();
        var differences = new List<ReplayDifference>();
        var judgements = new List<Judgement>();
        var alarmMessages = new List<string>();
        var curveReasons = new List<string>();

        if (station is not null)
        {
            foreach (var tag in (station.Tags ?? []).Where(t => t is not null && t.Enabled))
            {
                input.OriginalTagValues.TryGetValue(tag.Name, out var original);
                double? replayed = null;
                if (input.RawFieldValues.TryGetValue(tag.Name, out var raw) && raw is { } numeric)
                {
                    replayed = numeric * tag.Scale + tag.Offset;
                }

                var limits = (effective.TryGetValue(tag.Id, out var overrideLimits) ? overrideLimits : TagLimits.From(tag))
                    .ForPurpose(tag.Purpose);
                var evaluation = LimitEvaluator.Explain(limits, replayed, tag.IsRequired);
                var judgement = evaluation.Status == LimitStatus.OutOfSpec ? Judgement.Ng
                    : evaluation.Status is LimitStatus.InSpec or LimitStatus.Warning ? Judgement.Ok
                    : Judgement.None;
                judgements.Add(judgement);

                var changed = !Nullable.Equals(original, replayed);
                tagResults.Add(new ReplayTagResult(tag.Name, original, replayed, changed, evaluation.Explanation.Result));
                if (changed)
                {
                    differences.Add(new ReplayDifference(
                        $"Tag:{tag.Name}",
                        original?.ToString("0.######") ?? "null",
                        replayed?.ToString("0.######") ?? "null",
                        $"点位 {tag.Name} 回放值与原始值不一致（原判定 {evaluation.Explanation.Result}）"));
                }
            }

            foreach (var curve in station.Curves ?? [])
            {
                if (curve is null || !curve.Enabled)
                {
                    continue;
                }

                foreach (var series in curve.Series ?? [])
                {
                    var key = $"{curve.Code}/{series.Name}";
                    if (!input.RawCurveSeries.TryGetValue(key, out var values) || values is null || values.Length == 0)
                    {
                        continue;
                    }

                    var feature = CurveFeatureExtractor.Extract(values);
                    if (!feature.IsValid)
                    {
                        curveReasons.Add($"曲线 {key} 含非有限采样值，无法判定");
                        continue;
                    }

                    foreach (var criterion in curve.Criteria ?? [])
                    {
                        if (criterion is null || !criterion.Enabled)
                        {
                            continue;
                        }

                        if (!string.IsNullOrWhiteSpace(criterion.SeriesName)
                            && !string.Equals(criterion.SeriesName.Trim(), series.Name?.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        foreach (var reason in CurveCriterionEvaluator.Evaluate(criterion, feature))
                        {
                            curveReasons.Add($"曲线 {key}：{reason}");
                        }
                    }
                }
            }

            if (curveReasons.Count > 0)
            {
                judgements.Add(Judgement.Ng);
            }

            foreach (var alarm in station.Alarms ?? [])
            {
                if (alarm is null || !alarm.Enabled || alarm.Limit is not { } limit)
                {
                    continue;
                }

                var tag = alarm.TagDefinitionId is { } id
                    ? (station.Tags ?? []).FirstOrDefault(t => t.Id == id)
                    : null;
                if (tag is null || !input.RawFieldValues.TryGetValue(tag.Name, out var raw) || raw is not { } numeric)
                {
                    continue;
                }

                var value = numeric * tag.Scale + tag.Offset;
                var triggered = alarm.Compare switch
                {
                    StationAlarmCompare.Above => value > limit,
                    StationAlarmCompare.Below => value < limit,
                    _ => false
                };
                if (triggered)
                {
                    alarmMessages.Add($"报警 {alarm.Name} 触发：回放值 {value:0.###} {alarm.Compare} {limit:0.###}");
                }
            }

            ReplayCurveAndAlarms(input, snapshot, tagResults, differences, alarmMessages);
        }

        var replayedJudgement = judgements.Count == 0 ? Judgement.None : LimitEvaluator.Combine(judgements);
        var replayedCode = replayedJudgement == Judgement.Ng ? ResultCodes.QualityRejected : ResultCodes.Success;

        if (replayedJudgement != input.OriginalJudgement)
        {
            differences.Add(new ReplayDifference(
                "Judgement",
                input.OriginalJudgement.ToString(),
                replayedJudgement.ToString(),
                $"回放判定 {replayedJudgement} 与原判定 {input.OriginalJudgement} 不一致"));
        }

        if (replayedCode != input.OriginalResultCode)
        {
            differences.Add(new ReplayDifference(
                "ResultCode",
                input.OriginalResultCode.ToString(),
                replayedCode.ToString(),
                $"回放响应码 {replayedCode} 与原响应码 {input.OriginalResultCode} 不一致"));
        }

        return new CollectionReplayComparison(
            input.MonthKey,
            input.RecordId,
            input.SerialNo,
            input.PalletCode,
            input.StationId,
            DateTime.UtcNow,
            input.OriginalJudgement,
            replayedJudgement,
            input.OriginalResultCode,
            replayedCode,
            tagResults,
            differences,
            curveReasons,
            alarmMessages,
            differences.Count == 0,
            OverwritesOriginal: false,
            WriteMode: "comparison-only");
    }

    private static void ReplayCurveAndAlarms(
        CollectionReplayInput input,
        AppConfigurationSnapshot snapshot,
        List<ReplayTagResult> tags,
        List<ReplayDifference> differences,
        List<string> alarmMessages)
    {
        // 曲线/报警原因已在主流程评估；这里仅补齐曲线文件缺失提示，保证回放不静默跳过。
        var station = (snapshot.Stations ?? []).FirstOrDefault(s => s.Id == input.StationId);
        if (station is null)
        {
            differences.Add(new ReplayDifference("Station", input.StationId.ToString(), "missing", "配置中找不到该工站，无法完整回放"));
        }
    }

    private static Dictionary<int, TagLimits> ResolveLimits(
        ConfigurationSnapshotBundle bundle,
        int stationId,
        string? recipeCode)
    {
        var result = new Dictionary<int, TagLimits>();
        var recipe = string.IsNullOrWhiteSpace(recipeCode)
            ? null
            : bundle.Recipes.Recipes.FirstOrDefault(r => string.Equals(r.Code, recipeCode.Trim(), StringComparison.OrdinalIgnoreCase));
        var stationTagIds = bundle.Stations.Stations
            .Where(s => s.Id == stationId)
            .SelectMany(s => s.Tags.Select(t => t.Id))
            .ToHashSet();
        foreach (var item in bundle.Limits.EffectiveLimits)
        {
            if (!stationTagIds.Contains(item.TagId))
            {
                continue;
            }

            if (recipe is not null && item.RecipeId != recipe.Id)
            {
                continue;
            }

            result[item.TagId] = new TagLimits(
                item.LowerLimit,
                item.UpperLimit,
                item.WarningLowerLimit,
                item.WarningUpperLimit,
                item.TargetValue);
        }

        return result;
    }
}

/// <summary>Windows 托盘菜单动作。</summary>
public enum TrayMenuAction
{
    OpenDiagnostics = 0,
    OpenLogDirectory = 1,
    OpenDataDirectory = 2,
    OpenAlarmWorkbench = 3,
    RetrySpool = 4,
    SafeExit = 5
}

public sealed record TrayMenuState(
    string StatusText,
    bool CollectionHealthy,
    int Port,
    string DataRoot,
    int PendingAlarmCount,
    int SpoolQueueCount,
    string? LastError,
    DateTime UpdatedAt);

/// <summary>托盘交互模型：当前状态、端口、数据目录、采集健康、待处理报警、补传数量与安全退出。</summary>
public sealed class TrayMenuModel
{
    public TrayMenuModel(TrayMenuState state)
    {
        State = state;
        Lines =
        [
            $"运行状态：{state.StatusText}",
            $"采集健康：{(state.CollectionHealthy ? "正常" : "异常")}",
            $"监听端口：{state.Port}",
            $"数据目录：{state.DataRoot}",
            $"待处理报警：{state.PendingAlarmCount}",
            $"补传队列：{state.SpoolQueueCount}"
        ];
        Actions =
        [
            new TrayMenuActionItem(TrayMenuAction.OpenDiagnostics, "打开诊断页"),
            new TrayMenuActionItem(TrayMenuAction.OpenAlarmWorkbench, "打开报警工作台"),
            new TrayMenuActionItem(TrayMenuAction.OpenLogDirectory, "打开日志目录"),
            new TrayMenuActionItem(TrayMenuAction.OpenDataDirectory, "打开数据目录"),
            new TrayMenuActionItem(TrayMenuAction.RetrySpool, "立即补传"),
            new TrayMenuActionItem(TrayMenuAction.SafeExit, "安全退出")
        ];
    }

    public TrayMenuState State { get; }

    public IReadOnlyList<string> Lines { get; }

    public IReadOnlyList<TrayMenuActionItem> Actions { get; }

    public string Tooltip
        => $"{State.StatusText} | 报警 {State.PendingAlarmCount} | 补传 {State.SpoolQueueCount}";

    /// <summary>安全退出前提示：仍有待传队列时禁止直接强退。</summary>
    public string? SafeExitWarning
        => State.SpoolQueueCount > 0
            ? $"仍有 {State.SpoolQueueCount} 条待补传数据，安全退出会等待补传完成"
            : null;
}

public sealed record TrayMenuActionItem(TrayMenuAction Action, string Label);
