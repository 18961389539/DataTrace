using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

/// <summary>配置运行仿真输入：模拟 PLC 读数与曲线采样。</summary>
public sealed class ConfigurationSimulationRequest
{
    public required AppConfigurationSnapshot Snapshot { get; init; }

    /// <summary>点位模拟原始值，键为 <c>工站编码/点位名称</c>（忽略大小写）。</summary>
    public IReadOnlyDictionary<string, double?> PointRawValues { get; init; }
        = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>曲线模拟采样值，键为 <c>工站编码/曲线编码/序列名称</c>（忽略大小写）。</summary>
    public IReadOnlyDictionary<string, float[]> CurveSeriesValues { get; init; }
        = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);

    /// <summary>直连 PLC 报警位模拟状态，键支持 <c>工站编码/报警名称</c> 或 <c>工站编码/PLC地址</c>（忽略大小写）。</summary>
    public IReadOnlyDictionary<string, bool> DirectAlarmBits { get; init; }
        = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    public string? RecipeCode { get; init; }

    public bool SimulatePlcReadFailure { get; init; }

    public bool SimulateMissingPalletCode { get; init; }
}

public sealed record ConfigurationSimulationStep(
    string Name,
    string Subject,
    bool Success,
    string Message,
    string? Detail = null);

/// <summary>配置运行仿真结果：逐阶段记录点位读取、解码、质量判定、曲线判定、报警判定与响应码。</summary>
public sealed record ConfigurationSimulationResult(
    bool Success,
    short ResponseCode,
    Judgement Judgement,
    IReadOnlyList<ConfigurationSimulationStep> Steps,
    IReadOnlyList<string> Errors)
{
    public bool AllStepsPassed => Steps.All(x => x.Success);
}

public interface IConfigurationSimulationService
{
    ConfigurationSimulationResult Run(ConfigurationSimulationRequest request);
}

/// <summary>
/// 配置仿真服务：发布前用模拟 PLC 数据完整跑一遍采集判定链路，
/// 把静态校验提升为可观察的运行仿真。纯内存、无设备 IO。
/// </summary>
public sealed class ConfigurationSimulationService : IConfigurationSimulationService
{
    public ConfigurationSimulationResult Run(ConfigurationSimulationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var snapshot = request.Snapshot;
        var steps = new List<ConfigurationSimulationStep>();
        var errors = new List<string>();
        var stationCodeById = (snapshot.Stations ?? [])
            .Where(s => s is not null)
            .GroupBy(s => s.Id)
            .ToDictionary(g => g.Key, g => g.First().Code);
        var enabledStations = (snapshot.Stations ?? [])
            .Where(s => s is not null && s.Enabled)
            .OrderBy(s => s.Sequence)
            .ThenBy(s => s.Id)
            .ToList();

        // 1. 点位读取（PLC 与文件源）
        var readValues = new Dictionary<(string StationCode, string TagName), double?>();
        foreach (var station in enabledStations)
        {
            foreach (var tag in (station.Tags ?? []).Where(t => t is not null && t.Enabled && t.Source is TagDataSource.Plc or TagDataSource.JsonFile))
            {
                var key = $"{station.Code}/{tag.Name}";
                if (tag.Source == TagDataSource.Plc && request.SimulatePlcReadFailure)
                {
                    steps.Add(new ConfigurationSimulationStep("PointRead", key, false, $"模拟 PLC 读取失败：{key}"));
                    errors.Add($"点位 {key} 读取失败");
                    readValues[(station.Code, tag.Name)] = null;
                    continue;
                }

                request.PointRawValues.TryGetValue(key, out var raw);
                readValues[(station.Code, tag.Name)] = raw;
                var addrLabel = tag.Source == TagDataSource.JsonFile ? $"文件字段 {tag.Address}" : $"地址 {tag.Address}";
                steps.Add(new ConfigurationSimulationStep(
                    "PointRead",
                    key,
                    true,
                    $"点位 {key} {addrLabel} 模拟读数 {(raw?.ToString("0.###") ?? "null")}",
                    tag.Address));
            }
        }

        if (request.SimulatePlcReadFailure)
        {
            return Finish(false, ResultCodes.PlcReadFailed, Judgement.None, steps, errors);
        }

        // 2. 数据解码 + 3. 质量判定（含 Computed 计算点位）
        var bundle = ConfigurationSnapshotComponents.Build(snapshot);
        var effectiveLimits = ResolveEffectiveLimits(bundle, request.RecipeCode);
        var judgements = new List<Judgement>();
        foreach (var station in enabledStations)
        {
            var stationTags = (station.Tags ?? []).Where(t => t is not null && t.Enabled).ToList();
            var decodedVariables = new Dictionary<string, double?>(StringComparer.OrdinalIgnoreCase);

            foreach (var tag in stationTags.Where(t => t.Source is TagDataSource.Plc or TagDataSource.JsonFile))
            {
                if (!readValues.TryGetValue((station.Code, tag.Name), out var raw))
                {
                    continue;
                }

                if (raw is { } numeric && !double.IsFinite(numeric))
                {
                    steps.Add(new ConfigurationSimulationStep("DataDecode", $"{station.Code}/{tag.Name}", false,
                        $"点位 {station.Code}/{tag.Name} 读数不是有限数值"));
                    errors.Add($"点位 {station.Code}/{tag.Name} 读数非有限值");
                    judgements.Add(Judgement.Ng);
                    continue;
                }

                var decoded = raw is { } value ? value * tag.Scale + tag.Offset : (double?)null;
                decodedVariables[tag.Name.Trim()] = decoded;
                steps.Add(new ConfigurationSimulationStep("DataDecode", $"{station.Code}/{tag.Name}", true,
                    $"点位 {station.Code}/{tag.Name} 解码值 {(decoded?.ToString("0.###") ?? "null")} {tag.Unit}".Trim(),
                    $"{raw?.ToString("0.###") ?? "null"}*{tag.Scale}+{tag.Offset}"));

                var limits = (tag.Id > 0 && effectiveLimits.TryGetValue((station.Id, tag.Id), out var effective)
                    ? effective
                    : TagLimits.From(tag)).ForPurpose(tag.Purpose);
                var evaluation = LimitEvaluator.Explain(limits, decoded, tag.IsRequired);
                var judgement = ToJudgement(evaluation.Status);
                judgements.Add(judgement);
                steps.Add(new ConfigurationSimulationStep("QualityJudgement", $"{station.Code}/{tag.Name}", true,
                    $"点位 {station.Code}/{tag.Name} 判定 {evaluation.Explanation.Result}：{evaluation.Explanation.Message}",
                    evaluation.Explanation.Rule));
            }

            if (stationTags.Any(t => t.Source == TagDataSource.Computed))
            {
                var computedResults = CalculatedTagGraph.EvaluateAll(stationTags, decodedVariables);
                foreach (var tag in stationTags.Where(t => t.Source == TagDataSource.Computed))
                {
                    var key = $"{station.Code}/{tag.Name}";
                    computedResults.TryGetValue(tag.Id, out var computed);
                    if (!computed.Ok)
                    {
                        steps.Add(new ConfigurationSimulationStep("DataDecode", key, false,
                            $"计算点位 {key} 求值失败：{computed.Error ?? "未知错误"}", tag.Expression));
                        errors.Add($"计算点位 {key} 求值失败");
                        judgements.Add(Judgement.Ng);
                        continue;
                    }

                    decodedVariables[tag.Name.Trim()] = computed.Value;
                    steps.Add(new ConfigurationSimulationStep("DataDecode", key, true,
                        $"计算点位 {key} 计算值 {(computed.Value?.ToString("0.###") ?? "null")} {tag.Unit}".Trim(),
                        tag.Expression));

                    var limits = (tag.Id > 0 && effectiveLimits.TryGetValue((station.Id, tag.Id), out var effective)
                        ? effective
                        : TagLimits.From(tag)).ForPurpose(tag.Purpose);
                    var evaluation = LimitEvaluator.Explain(limits, computed.Value, tag.IsRequired);
                    var judgement = ToJudgement(evaluation.Status);
                    judgements.Add(judgement);
                    steps.Add(new ConfigurationSimulationStep("QualityJudgement", key, true,
                        $"点位 {key} 判定 {evaluation.Explanation.Result}：{evaluation.Explanation.Message}",
                        evaluation.Explanation.Rule));
                }
            }
        }

        // 4. 曲线判定
        foreach (var station in enabledStations)
        {
            foreach (var curve in station.Curves ?? [])
            {
                if (curve is null || !curve.Enabled)
                {
                    continue;
                }

                var seriesList = (curve.Series ?? []).Where(s => s is not null).ToList();
                var primary = seriesList.FirstOrDefault(s => s.Role == SeriesRole.Y) ?? seriesList.FirstOrDefault();
                foreach (var series in seriesList)
                {
                    var key = $"{station.Code}/{curve.Code}/{series.Name}";
                    if (!request.CurveSeriesValues.TryGetValue(key, out var values) || values is null || values.Length == 0)
                    {
                        steps.Add(new ConfigurationSimulationStep("CurveJudgement", key, false,
                            $"曲线序列 {key} 未提供模拟采样值"));
                        errors.Add($"曲线序列 {key} 缺少模拟数据");
                        judgements.Add(Judgement.Ng);
                        continue;
                    }

                    var feature = CurveFeatureExtractor.Extract(values);
                    if (!feature.IsValid)
                    {
                        steps.Add(new ConfigurationSimulationStep("CurveJudgement", key, false,
                            $"曲线序列 {key} 含非有限采样值，无法判定"));
                        errors.Add($"曲线序列 {key} 数据无效");
                        judgements.Add(Judgement.Ng);
                        continue;
                    }

                    var reasons = new List<string>();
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

                        if (string.IsNullOrWhiteSpace(criterion.SeriesName) && primary?.Id != series.Id && primary is not null)
                        {
                            continue;
                        }

                        reasons.AddRange(CurveCriterionEvaluator.Evaluate(criterion, feature));
                    }

                    var curveOk = reasons.Count == 0;
                    judgements.Add(curveOk ? Judgement.Ok : Judgement.Ng);
                    steps.Add(new ConfigurationSimulationStep("CurveJudgement", key, curveOk,
                        curveOk ? $"曲线序列 {key} 判据通过" : $"曲线序列 {key} 判据不通过：{string.Join("；", reasons)}",
                        $"峰值={feature.Peak:0.###} 均值={feature.Mean:0.###}"));
                }
            }
        }

        // 5. 报警判定
        foreach (var station in enabledStations)
        {
            foreach (var alarm in station.Alarms ?? [])
            {
                if (alarm is null || !alarm.Enabled)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(alarm.PlcAddress))
                {
                    var addrText = alarm.PlcAddress.Trim();
                    var byNameKey = $"{station.Code}/{alarm.Name}";
                    var byAddrKey = $"{station.Code}/{addrText}";
                    var hasBit = request.DirectAlarmBits.TryGetValue(byNameKey, out var bitVal)
                                 || request.DirectAlarmBits.TryGetValue(byAddrKey, out bitVal);
                    if (!hasBit)
                    {
                        steps.Add(new ConfigurationSimulationStep("AlarmJudgement", byNameKey, true,
                            $"直连报警 {byNameKey}（PLC {addrText}）未提供模拟位值，保持未触发"));
                        continue;
                    }

                    var bitTriggered = alarm.TriggerWhenTrue ? bitVal : !bitVal;
                    var expectedText = alarm.TriggerWhenTrue ? "True" : "False";
                    steps.Add(new ConfigurationSimulationStep("AlarmJudgement", byNameKey, true,
                        bitTriggered
                            ? $"直连报警 {byNameKey} 将触发：PLC {addrText} = {bitVal}（触发={expectedText}，级别 {alarm.Severity}）"
                            : $"直连报警 {byNameKey} 未触发：PLC {addrText} = {bitVal}（触发={expectedText}）"));
                    continue;
                }

                var tag = alarm.TagDefinitionId is { } tagId
                    ? (station.Tags ?? []).FirstOrDefault(t => t.Id == tagId)
                    : null;
                double? value = null;
                if (tag is not null && readValues.TryGetValue((station.Code, tag.Name), out var raw) && raw is { } number)
                {
                    value = number * tag.Scale + tag.Offset;
                }

                if (alarm.Limit is not { } limit || value is not { } actual)
                {
                    steps.Add(new ConfigurationSimulationStep("AlarmJudgement", $"{station.Code}/{alarm.Name}", true,
                        $"报警 {station.Code}/{alarm.Name} 无可用读数，保持未触发"));
                    continue;
                }

                var triggered = alarm.Compare switch
                {
                    StationAlarmCompare.Above => actual > limit,
                    StationAlarmCompare.Below => actual < limit,
                    _ => false
                };
                steps.Add(new ConfigurationSimulationStep("AlarmJudgement", $"{station.Code}/{alarm.Name}", true,
                    triggered
                        ? $"报警 {station.Code}/{alarm.Name} 将触发：实测 {actual:0.###} {alarm.Compare} 阈值 {limit:0.###}"
                        : $"报警 {station.Code}/{alarm.Name} 未触发：实测 {actual:0.###} {alarm.Compare} 阈值 {limit:0.###}"));
            }
        }

        // 6. 响应码生成
        var overall = LimitEvaluator.Combine(judgements);
        var responseCode = ResolveResponseCode(overall, request.SimulateMissingPalletCode);
        steps.Add(new ConfigurationSimulationStep(
            "ResponseCode",
            "PLC",
            responseCode is ResultCodes.Success or ResultCodes.QualityRejected,
            $"生成响应码 {responseCode}（{ResultCodes.Describe(responseCode)}）",
            responseCode.ToString()));

        return new ConfigurationSimulationResult(
            responseCode is ResultCodes.Success or ResultCodes.QualityRejected,
            responseCode,
            overall,
            steps,
            errors);
    }

    private static ConfigurationSimulationResult Finish(
        bool success,
        short code,
        Judgement judgement,
        List<ConfigurationSimulationStep> steps,
        List<string> errors)
    {
        steps.Add(new ConfigurationSimulationStep(
            "ResponseCode",
            "PLC",
            success,
            $"生成响应码 {code}（{ResultCodes.Describe(code)}）",
            code.ToString()));
        return new ConfigurationSimulationResult(success, code, judgement, steps, errors);
    }

    private static Dictionary<(int StationId, int TagId), TagLimits> ResolveEffectiveLimits(
        ConfigurationSnapshotBundle bundle,
        string? recipeCode)
    {
        var result = new Dictionary<(int, int), TagLimits>();
        if (string.IsNullOrWhiteSpace(recipeCode))
        {
            return result;
        }

        var recipe = bundle.Recipes.Recipes.FirstOrDefault(r =>
            string.Equals(r.Code, recipeCode.Trim(), StringComparison.OrdinalIgnoreCase));
        if (recipe is null)
        {
            return result;
        }

        foreach (var effective in bundle.Limits.EffectiveLimits)
        {
            if (effective.RecipeId != recipe.Id || effective.TagId <= 0)
            {
                continue;
            }

            // 工站为主键映射：bundle 里没有 StationId，回查点位所属工站由快照组件的顺序保证唯一。
            var tagId = effective.TagId;
            var stationId = FindStationId(bundle, tagId);
            if (stationId is { } id)
            {
                result[(id, tagId)] = new TagLimits(
                    effective.LowerLimit,
                    effective.UpperLimit,
                    effective.WarningLowerLimit,
                    effective.WarningUpperLimit,
                    effective.TargetValue);
            }
        }

        return result;
    }

    private static int? FindStationId(ConfigurationSnapshotBundle bundle, int tagId)
    {
        if (tagId <= 0)
        {
            return null;
        }

        foreach (var station in bundle.Stations.Stations)
        {
            if (station.Tags.Any(t => t.Id == tagId))
            {
                return station.Id;
            }
        }

        return null;
    }

    private static Judgement ToJudgement(LimitStatus status) => status switch
    {
        LimitStatus.OutOfSpec => Judgement.Ng,
        LimitStatus.InSpec or LimitStatus.Warning => Judgement.Ok,
        _ => Judgement.None
    };

    private static short ResolveResponseCode(Judgement judgement, bool missingPalletCode)
    {
        if (missingPalletCode)
        {
            return ResultCodes.InvalidPalletCode;
        }

        return judgement == Judgement.Ng ? ResultCodes.QualityRejected : ResultCodes.Success;
    }
}
