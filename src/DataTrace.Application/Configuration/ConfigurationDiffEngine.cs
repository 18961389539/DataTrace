using System.Text.Json;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 纯内存的配置差异与影响分析：比较当前快照与候选快照，输出新增/删除/修改项、
/// 影响工站/配方/判定规则、是否需要停采集、是否影响正在进行的托盘。
/// 不访问数据库，供配置版本服务、草稿发布前预览与回滚前确认共用。
/// </summary>
public static class ConfigurationDiffEngine
{
    public static ConfigurationPreview Analyze(
        AppConfigurationSnapshot current,
        AppConfigurationSnapshot candidate,
        IReadOnlyList<ActiveSessionSummary>? activeSessions = null,
        IReadOnlyList<string>? validationErrors = null,
        bool fullReplacement = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(candidate);
        var currentBundle = ConfigurationSnapshotComponents.Build(current);
        var candidateBundle = ConfigurationSnapshotComponents.Build(candidate);
        var analyzer = new Analyzer(current, candidate, currentBundle, candidateBundle);
        analyzer.Run();
        var impact = analyzer.BuildImpact(activeSessions ?? [], fullReplacement);
        return new ConfigurationPreview(
            current.Version,
            currentBundle.ContentHash,
            candidateBundle.ContentHash,
            analyzer.Added.ToList(),
            analyzer.Removed.ToList(),
            analyzer.Modified.ToList(),
            impact,
            validationErrors ?? []);
    }

    /// <summary>从一个完整快照计算出可持久化的影响范围（不生成变更清单）。</summary>
    public static ConfigurationImpactScope ComputeImpact(
        AppConfigurationSnapshot? previous,
        AppConfigurationSnapshot current,
        IReadOnlyList<ActiveSessionSummary>? activeSessions = null)
    {
        if (previous is null)
        {
            return ConfigurationImpactScope.Empty with
            {
                AffectedStations = (current.Stations ?? []).Where(s => s is not null).Select(s => s.Code).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                AffectedRecipes = (current.Recipes ?? []).Where(r => r is not null).Select(r => r.Code).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                AffectedJudgmentRules = ["首个配置基线"],
                Notes = ["首个完整配置基线，无前一版本可比较"]
            };
        }

        return Analyze(previous, current, activeSessions).Impact;
    }

    private sealed class Analyzer
    {
        private readonly AppConfigurationSnapshot _current;
        private readonly AppConfigurationSnapshot _candidate;
        private readonly ConfigurationSnapshotBundle _currentBundle;
        private readonly ConfigurationSnapshotBundle _candidateBundle;
        private readonly HashSet<string> _affectedStations = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _affectedRecipes = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _judgmentRules = [];
        private readonly List<string> _stopReasons = [];
        private readonly List<string> _notes = [];
        private readonly HashSet<string> _settingsFields = new(StringComparer.Ordinal);
        private readonly HashSet<string> _touchedCategories = new(StringComparer.Ordinal);

        private List<string> AllRecipeCodes()
            => _current.Recipes.Concat(_candidate.Recipes)
                .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Code))
                .Select(r => r.Code.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();

        public List<ConfigurationChangeItem> Added { get; } = [];
        public List<ConfigurationChangeItem> Removed { get; } = [];
        public List<ConfigurationChangeItem> Modified { get; } = [];

        public Analyzer(
            AppConfigurationSnapshot current,
            AppConfigurationSnapshot candidate,
            ConfigurationSnapshotBundle currentBundle,
            ConfigurationSnapshotBundle candidateBundle)
        {
            _current = current;
            _candidate = candidate;
            _currentBundle = currentBundle;
            _candidateBundle = candidateBundle;
        }

        private bool CollectionEnabled => _current.Settings?.CollectEnabled == true;

        public void Run()
        {
            CompareSystem();
            CompareDevices();
            CompareStations();
            ComparePoints();
            CompareCurves();
            CompareRecipes();
            CompareLimits();
            CompareAlarms();
            CompareAlgorithm();
        }

        private void CompareSystem()
        {
            // Flatten 内部自己序列化对象；传已序列化的字符串会被当成 JSON 字符串字面量，得到空字段表。
            var beforeFields = Flatten(_currentBundle.System);
            var afterFields = Flatten(_candidateBundle.System);
            foreach (var field in beforeFields.Keys.Union(afterFields.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            {
                beforeFields.TryGetValue(field, out var beforeValue);
                afterFields.TryGetValue(field, out var afterValue);
                if (string.Equals(beforeValue, afterValue, StringComparison.Ordinal)) continue;
                _settingsFields.Add(field);
                _touchedCategories.Add("SystemSettings");
                Modified.Add(new ConfigurationChangeItem(
                    "SystemSettings",
                    ConfigurationChangeItem.Modified,
                    "SystemSettings",
                    "settings",
                    "系统设置",
                    $"settings.{field}",
                    beforeValue,
                    afterValue));
            }

            if (!string.Equals(_currentBundle.Recipes.ActiveRecipeCode, _candidateBundle.Recipes.ActiveRecipeCode, StringComparison.OrdinalIgnoreCase))
            {
                var oldCode = _currentBundle.Recipes.ActiveRecipeCode;
                var newCode = _candidateBundle.Recipes.ActiveRecipeCode;
                if (!string.IsNullOrWhiteSpace(oldCode)) _affectedRecipes.Add(oldCode);
                if (!string.IsNullOrWhiteSpace(newCode)) _affectedRecipes.Add(newCode);
                _judgmentRules.Add($"当前生效型号：{oldCode ?? "无"} → {newCode ?? "无"}");
            }
        }

        private void CompareDevices()
        {
            var before = _currentBundle.Devices.Connections.ToDictionary(
                x => PlcKey(x), x => new EntityEntry<PlcConnectionSnapshot>(PlcKey(x), $"PLC {x.Name}（{x.Brand}）", x));
            var after = _candidateBundle.Devices.Connections.ToDictionary(
                x => PlcKey(x), x => new EntityEntry<PlcConnectionSnapshot>(PlcKey(x), $"PLC {x.Name}（{x.Brand}）", x));

            CompareEntities<PlcConnectionSnapshot>("DeviceConnection", "PlcConnection", "devices", before, after, diff =>
            {
                _touchedCategories.Add("DeviceConnection");
                var stations = StationsByPlc(diff.Before?.Id ?? diff.After?.Id, diff.Before?.Name ?? diff.After?.Name);
                foreach (var code in stations) _affectedStations.Add(code);

                if (diff.Kind == ConfigurationChangeItem.Removed)
                {
                    if (CollectionEnabled)
                    {
                        _stopReasons.Add($"删除 PLC 连接「{diff.Display}」需先停止采集");
                    }

                    return;
                }

                if (diff.Kind == ConfigurationChangeItem.Added)
                {
                    return;
                }

                if (CollectionEnabled && diff.Field is not null
                    && (diff.Field.Equals("brand", StringComparison.Ordinal)
                        || diff.Field.Equals("host", StringComparison.Ordinal)
                        || diff.Field.Equals("port", StringComparison.Ordinal)
                        || diff.Field.Equals("enabled", StringComparison.Ordinal)
                        || diff.Field.Equals("extra", StringComparison.Ordinal)
                        || diff.Field.Equals("name", StringComparison.Ordinal)))
                {
                    _stopReasons.Add($"PLC 连接「{diff.Display}」的{diff.Field}变更需先停止采集");
                }
            });
        }

        private IEnumerable<string> StationsByPlc(int? plcId, string? plcName)
        {
            var stations = _current.Stations.Concat(_candidate.Stations).Where(s => s is not null);
            if (plcId is { } id and > 0)
            {
                stations = stations.Where(s => s.PlcConnectionId == id);
            }
            else if (!string.IsNullOrWhiteSpace(plcName))
            {
                var matchedIds = _current.PlcConnections.Concat(_candidate.PlcConnections)
                    .Where(p => p is not null && string.Equals(p.Name, plcName, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Id)
                    .ToHashSet();
                stations = stations.Where(s => matchedIds.Contains(s.PlcConnectionId));
            }

            return stations.Select(s => s.Code).Where(c => !string.IsNullOrWhiteSpace(c));
        }

        private void CompareStations()
        {
            var before = _currentBundle.Stations.Stations.ToDictionary(
                StationKey,
                x => new EntityEntry<StationSnapshot>(StationKey(x), $"{x.Code} {x.Name}".Trim(), x));
            var after = _candidateBundle.Stations.Stations.ToDictionary(
                StationKey,
                x => new EntityEntry<StationSnapshot>(StationKey(x), $"{x.Code} {x.Name}".Trim(), x));

            CompareEntities<StationSnapshot>("Station", "Station", "stations", before, after, diff =>
            {
                _touchedCategories.Add("Station");
                var code = diff.Before?.Code ?? diff.After?.Code;
                if (!string.IsNullOrWhiteSpace(code)) _affectedStations.Add(code);
                if (!string.IsNullOrWhiteSpace(diff.Before?.Code)) _affectedStations.Add(diff.Before.Code);
                if (!string.IsNullOrWhiteSpace(diff.After?.Code)) _affectedStations.Add(diff.After.Code);

                if (diff.Kind == ConfigurationChangeItem.Removed)
                {
                    if (CollectionEnabled) _stopReasons.Add($"删除工站 {diff.Display} 需先停止采集");
                    return;
                }

                if (diff.Kind == ConfigurationChangeItem.Added || !CollectionEnabled || diff.Field is null)
                {
                    return;
                }

                if (diff.Field.Equals("code", StringComparison.Ordinal))
                    _stopReasons.Add($"工站 {diff.Display} 改编码需先停止采集");
                else if (diff.Field.Equals("plcConnectionId", StringComparison.Ordinal))
                    _stopReasons.Add($"工站 {diff.Display} 变更所属 PLC 需先停止采集");
                else if (diff.Field.Equals("enabled", StringComparison.Ordinal))
                    _stopReasons.Add($"工站 {diff.Display} 启用状态变更需先停止采集");
                else if (diff.Field.Equals("isFirstStation", StringComparison.Ordinal)
                         || diff.Field.Equals("isLastStation", StringComparison.Ordinal))
                    _stopReasons.Add($"工站 {diff.Display} 首末站拓扑变更需先停止采集");
            });
        }

        private void ComparePoints()
        {
            var before = TagEntries(_currentBundle);
            var after = TagEntries(_candidateBundle);
            CompareEntities<TagPointSnapshot>("Point", "TagDefinition", "points", before, after, diff =>
            {
                _touchedCategories.Add("Point");
                var stationBefore = FindStationCode(_currentBundle, diff.Before?.StationId);
                var stationAfter = FindStationCode(_candidateBundle, diff.After?.StationId);
                foreach (var code in new[] { stationBefore, stationAfter })
                {
                    if (!string.IsNullOrWhiteSpace(code)) _affectedStations.Add(code);
                }

                if (diff.Kind == ConfigurationChangeItem.Removed)
                {
                    foreach (var code in AllRecipeCodes()) _affectedRecipes.Add(code);
                    _judgmentRules.Add($"删除点位 {diff.Display}");
                    if (CollectionEnabled) _stopReasons.Add($"删除点位 {diff.Display} 需先停止采集");
                    return;
                }

                if (diff.Kind == ConfigurationChangeItem.Added)
                {
                    _judgmentRules.Add($"新增点位 {diff.Display}");
                    if (diff.After is { Enabled: true } && diff.After.Purpose == Domain.Enums.TagPurpose.QualityMeasurement)
                    {
                        foreach (var code in AllRecipeCodes()) _affectedRecipes.Add(code);
                    }

                    if (CollectionEnabled)
                    {
                        _stopReasons.Add($"新增点位 {diff.Display} 需先停止采集以重建采集计划");
                    }

                    return;
                }

                if (diff.Field is null) return;
                if (JudgmentField(diff.Field))
                {
                    _judgmentRules.Add($"点位 {diff.Display} {diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
                    foreach (var code in AllRecipeCodes()) _affectedRecipes.Add(code);
                }

                if (CollectionEnabled && (diff.Field.Equals("address", StringComparison.Ordinal)
                                          || diff.Field.Equals("source", StringComparison.Ordinal)
                                          || diff.Field.Equals("dataType", StringComparison.Ordinal)))
                {
                    _stopReasons.Add($"点位 {diff.Display} 的{diff.Field}变更需先停止采集以重建采集计划");
                }
            });
        }

        private static bool JudgmentField(string field)
            => field is "lowerLimit" or "upperLimit" or "warningLowerLimit" or "warningUpperLimit" or "targetValue"
                or "purpose" or "scale" or "offset" or "unit" or "dataType" or "enabled"
                or "spcRuleMask" or "controlCenterLine" or "controlUpperLimit" or "controlLowerLimit" or "controlSampleCount";

        private static Dictionary<string, EntityEntry<TagPointSnapshot>> TagEntries(ConfigurationSnapshotBundle bundle)
        {
            var result = new Dictionary<string, EntityEntry<TagPointSnapshot>>(StringComparer.Ordinal);
            foreach (var station in bundle.Stations.Stations)
            {
                foreach (var tag in station.Tags)
                {
                    var key = tag.Id > 0 ? $"id:{tag.Id}" : $"name:{station.Code}/{tag.Name}".ToLowerInvariant();
                    result[key] = new EntityEntry<TagPointSnapshot>(
                        key,
                        $"{station.Code}/{tag.Name}",
                        tag);
                }
            }

            return result;
        }

        private static string? FindStationCode(ConfigurationSnapshotBundle bundle, int? stationId)
            => stationId is { } id
                ? bundle.Stations.Stations.FirstOrDefault(s => s.Id == id)?.Code
                : null;

        private void CompareCurves()
        {
            var before = CurveEntries(_currentBundle);
            var after = CurveEntries(_candidateBundle);
            CompareEntities<CurveDefinitionSnapshot>("Curve", "CurveDefinition", "curves", before, after, diff =>
            {
                _touchedCategories.Add("Curve");
                var stationCode = diff.Before?.StationCode ?? diff.After?.StationCode;
                if (!string.IsNullOrWhiteSpace(stationCode)) _affectedStations.Add(stationCode);

                if (diff.Kind is ConfigurationChangeItem.Added or ConfigurationChangeItem.Removed)
                {
                    _judgmentRules.Add($"{(diff.Kind == ConfigurationChangeItem.Added ? "新增" : "删除")}曲线 {diff.Display}");
                    foreach (var code in AllRecipeCodes()) _affectedRecipes.Add(code);
                    if (CollectionEnabled)
                    {
                        _stopReasons.Add($"{(diff.Kind == ConfigurationChangeItem.Added ? "新增" : "删除")}曲线 {diff.Display} 需先停止采集以重建采集计划");
                    }

                    return;
                }

                if (diff.Field is null) return;
                if (diff.Field.StartsWith("criteria", StringComparison.Ordinal)
                    || diff.Field.StartsWith("series", StringComparison.Ordinal)
                    || diff.Field.Equals("pointCount", StringComparison.Ordinal)
                    || diff.Field.Equals("enabled", StringComparison.Ordinal))
                {
                    _judgmentRules.Add($"曲线 {diff.Display} {diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
                    foreach (var code in AllRecipeCodes()) _affectedRecipes.Add(code);
                }
            });
        }

        private static Dictionary<string, EntityEntry<CurveDefinitionSnapshot>> CurveEntries(ConfigurationSnapshotBundle bundle)
        {
            var result = new Dictionary<string, EntityEntry<CurveDefinitionSnapshot>>(StringComparer.Ordinal);
            foreach (var curve in bundle.Algorithm.Curves)
            {
                var key = curve.Id > 0 ? $"id:{curve.Id}" : $"code:{curve.StationCode}/{curve.Code}".ToLowerInvariant();
                result[key] = new EntityEntry<CurveDefinitionSnapshot>(
                    key,
                    $"{curve.StationCode}/{curve.Code} {curve.Name}".Trim(),
                    curve);
            }

            return result;
        }

        private void CompareRecipes()
        {
            var before = _currentBundle.Recipes.Recipes.ToDictionary(
                RecipeKey, x => new EntityEntry<RecipeSnapshotItem>(RecipeKey(x), $"{x.Code} {x.Name}".Trim(), x));
            var after = _candidateBundle.Recipes.Recipes.ToDictionary(
                RecipeKey, x => new EntityEntry<RecipeSnapshotItem>(RecipeKey(x), $"{x.Code} {x.Name}".Trim(), x));

            CompareEntities<RecipeSnapshotItem>("Recipe", "Recipe", "recipes", before, after, diff =>
            {
                _touchedCategories.Add("Recipe");
                var code = diff.Before?.Code ?? diff.After?.Code;
                if (!string.IsNullOrWhiteSpace(code)) _affectedRecipes.Add(code);
                if (!string.IsNullOrWhiteSpace(diff.Before?.Code)) _affectedRecipes.Add(diff.Before.Code);
                if (diff.Kind == ConfigurationChangeItem.Added) _judgmentRules.Add($"新增型号 {diff.Display}");
                if (diff.Kind == ConfigurationChangeItem.Removed) _judgmentRules.Add($"删除型号 {diff.Display}");
                if (diff.Kind == ConfigurationChangeItem.Modified && diff.Field is "enabled" or "code")
                    _judgmentRules.Add($"型号 {diff.Display} {diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
            });
        }

        private void CompareLimits()
        {
            // 点位默认限值
            var beforeDefaults = _currentBundle.Limits.TagDefaults.ToDictionary(
                x => $"tag:{x.TagId}", x => new EntityEntry<TagDefaultLimitSnapshot>($"tag:{x.TagId}", $"点位默认限值 {x.StationCode}/{x.TagName}", x));
            var afterDefaults = _candidateBundle.Limits.TagDefaults.ToDictionary(
                x => $"tag:{x.TagId}", x => new EntityEntry<TagDefaultLimitSnapshot>($"tag:{x.TagId}", $"点位默认限值 {x.StationCode}/{x.TagName}", x));
            CompareEntities<TagDefaultLimitSnapshot>("Limit", "TagDefaultLimit", "limits.tagDefaults", beforeDefaults, afterDefaults, diff =>
            {
                _touchedCategories.Add("Limit");
                foreach (var code in new[] { diff.Before?.StationCode, diff.After?.StationCode })
                {
                    if (!string.IsNullOrWhiteSpace(code)) _affectedStations.Add(code);
                }

                if (diff.Kind is ConfigurationChangeItem.Added or ConfigurationChangeItem.Removed)
                {
                    _judgmentRules.Add($"{(diff.Kind == ConfigurationChangeItem.Added ? "新增" : "删除")}点位默认限值 {diff.Display}");
                    return;
                }

                if (diff.Field is not null && !diff.Field.Equals("stationCode", StringComparison.Ordinal)
                    && !diff.Field.Equals("stationId", StringComparison.Ordinal)
                    && !diff.Field.Equals("tagName", StringComparison.Ordinal)
                    && !diff.Field.Equals("enabled", StringComparison.Ordinal)
                    && !diff.Field.Equals("purpose", StringComparison.Ordinal))
                {
                    _judgmentRules.Add($"点位默认 {diff.Display} {diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
                }
            });

            // 型号限值覆盖
            var beforeOverrides = _currentBundle.Limits.RecipeOverrides.ToDictionary(
                x => $"override:{x.RecipeId}:{x.TagId}",
                x => new EntityEntry<RecipeLimitSnapshot>($"override:{x.RecipeId}:{x.TagId}", $"型号 {x.RecipeCode}/{x.TagId}", x));
            var afterOverrides = _candidateBundle.Limits.RecipeOverrides.ToDictionary(
                x => $"override:{x.RecipeId}:{x.TagId}",
                x => new EntityEntry<RecipeLimitSnapshot>($"override:{x.RecipeId}:{x.TagId}", $"型号 {x.RecipeCode}/{x.TagId}", x));
            CompareEntities<RecipeLimitSnapshot>("Limit", "RecipeLimit", "limits.recipeOverrides", beforeOverrides, afterOverrides, diff =>
            {
                _touchedCategories.Add("Limit");
                var recipeCode = diff.Before?.RecipeCode ?? diff.After?.RecipeCode;
                if (!string.IsNullOrWhiteSpace(recipeCode)) _affectedRecipes.Add(recipeCode);
                var tagId = diff.Before?.TagId ?? diff.After?.TagId;
                var tag = FindTag(_candidateBundle, tagId) ?? FindTag(_currentBundle, tagId);
                if (tag is not null) _affectedStations.Add(tag.Value.StationCode);
                var tagLabel = tag is null ? $"点位#{tagId}" : $"{tag.Value.StationCode}/{tag.Value.TagName}";

                if (diff.Kind == ConfigurationChangeItem.Removed)
                {
                    _judgmentRules.Add($"删除型号 {diff.Before?.RecipeCode} 对 {tagLabel} 的限值覆盖");
                    return;
                }

                if (diff.Kind == ConfigurationChangeItem.Added)
                {
                    _judgmentRules.Add($"新增型号 {diff.After?.RecipeCode} 对 {tagLabel} 的限值覆盖");
                    return;
                }

                if (diff.Field is not null && !diff.Field.Equals("recipeCode", StringComparison.Ordinal)
                    && !diff.Field.Equals("recipeId", StringComparison.Ordinal)
                    && !diff.Field.Equals("tagId", StringComparison.Ordinal))
                {
                    _judgmentRules.Add($"型号 {recipeCode} 点位 {tagLabel} 覆盖{diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
                }
            });

            // 生效限值（默认 + 覆盖合并后的最终判定值）
            var beforeEffective = _currentBundle.Limits.EffectiveLimits.ToDictionary(
                x => $"effective:{x.RecipeId}:{x.TagId}",
                x => new EntityEntry<EffectiveLimitSnapshot>($"effective:{x.RecipeId}:{x.TagId}", $"型号 {x.RecipeCode} · {x.StationCode}/{x.TagName}", x));
            var afterEffective = _candidateBundle.Limits.EffectiveLimits.ToDictionary(
                x => $"effective:{x.RecipeId}:{x.TagId}",
                x => new EntityEntry<EffectiveLimitSnapshot>($"effective:{x.RecipeId}:{x.TagId}", $"型号 {x.RecipeCode} · {x.StationCode}/{x.TagName}", x));
            CompareEntities<EffectiveLimitSnapshot>("Limit", "EffectiveLimit", "limits.effective", beforeEffective, afterEffective, diff =>
            {
                _touchedCategories.Add("Limit");
                var recipeCode = diff.Before?.RecipeCode ?? diff.After?.RecipeCode;
                if (!string.IsNullOrWhiteSpace(recipeCode)) _affectedRecipes.Add(recipeCode);
                var stationCode = diff.Before?.StationCode ?? diff.After?.StationCode;
                if (!string.IsNullOrWhiteSpace(stationCode)) _affectedStations.Add(stationCode);

                if (diff.Kind == ConfigurationChangeItem.Added || diff.Kind == ConfigurationChangeItem.Removed)
                {
                    _judgmentRules.Add($"{(diff.Kind == ConfigurationChangeItem.Added ? "新增" : "移除")}生效限值 {diff.Display}");
                    return;
                }

                if (diff.Field is not null && diff.Field is "lowerLimit" or "upperLimit" or "warningLowerLimit" or "warningUpperLimit" or "targetValue" or "fromRecipeOverride")
                {
                    _judgmentRules.Add($"型号 {recipeCode} 点位 {diff.Before?.StationCode ?? diff.After?.StationCode}/{diff.Before?.TagName ?? diff.After?.TagName} 生效{diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
                }
            });
        }

        private static (string StationCode, string TagName)? FindTag(ConfigurationSnapshotBundle bundle, int? tagId)
        {
            if (tagId is not { } id) return null;
            foreach (var station in bundle.Stations.Stations)
            {
                var tag = station.Tags.FirstOrDefault(t => t.Id == id);
                if (tag is not null) return (station.Code, tag.Name);
            }

            var defaultLimit = bundle.Limits.TagDefaults.FirstOrDefault(x => x.TagId == id);
            return defaultLimit is null ? null : (defaultLimit.StationCode, defaultLimit.TagName);
        }

        private void CompareAlarms()
        {
            var before = _currentBundle.Alarms.Alarms.ToDictionary(
                x => AlarmKey(x), x => new EntityEntry<StationAlarmSnapshot>(AlarmKey(x), $"{x.StationCode}/{x.Name}", x));
            var after = _candidateBundle.Alarms.Alarms.ToDictionary(
                x => AlarmKey(x), x => new EntityEntry<StationAlarmSnapshot>(AlarmKey(x), $"{x.StationCode}/{x.Name}", x));
            CompareEntities<StationAlarmSnapshot>("Alarm", "StationAlarm", "alarms", before, after, diff =>
            {
                _touchedCategories.Add("Alarm");
                var stationCode = diff.Before?.StationCode ?? diff.After?.StationCode;
                if (!string.IsNullOrWhiteSpace(stationCode)) _affectedStations.Add(stationCode);
                if (diff.Kind == ConfigurationChangeItem.Added)
                {
                    _judgmentRules.Add($"新增报警规则 {diff.Display}");
                    return;
                }

                if (diff.Kind == ConfigurationChangeItem.Removed)
                {
                    _judgmentRules.Add($"删除报警规则 {diff.Display}");
                    return;
                }

                if (diff.Field is "compare" or "limit" or "enabled" or "tagDefinitionId"
                    or "plcAddress" or "triggerWhenTrue" or "severity")
                {
                    _judgmentRules.Add($"报警 {diff.Display} {diff.Field}: {diff.BeforeValue} → {diff.AfterValue}");
                }
            });
        }

        private void CompareAlgorithm()
        {
            var before = _currentBundle.Algorithm;
            var after = _candidateBundle.Algorithm;
            if (!string.Equals(before.EvaluatorVersion, after.EvaluatorVersion, StringComparison.Ordinal)
                || !string.Equals(before.SpcRulesVersion, after.SpcRulesVersion, StringComparison.Ordinal)
                || !string.Equals(before.CurveFeatureVersion, after.CurveFeatureVersion, StringComparison.Ordinal)
                || !string.Equals(before.CurveTemplateVersion, after.CurveTemplateVersion, StringComparison.Ordinal)
                || !ParametersEqual(before.CalculationParameters, after.CalculationParameters))
            {
                _touchedCategories.Add("QualityRule");
                _judgmentRules.Add($"判定算法/计算参数版本变更：{before.EvaluatorVersion}/{before.SpcRulesVersion} → {after.EvaluatorVersion}/{after.SpcRulesVersion}");
                foreach (var code in AllRecipeCodes()) _affectedRecipes.Add(code);
            }
        }

        private static bool ParametersEqual(
            IReadOnlyDictionary<string, string> before,
            IReadOnlyDictionary<string, string> after)
            => before.Count == after.Count
               && before.All(pair => after.TryGetValue(pair.Key, out var value)
                                     && string.Equals(pair.Value, value, StringComparison.Ordinal));

        public ConfigurationImpactScope BuildImpact(
            IReadOnlyList<ActiveSessionSummary> activeSessions,
            bool fullReplacement)
        {
            var stopReasons = new List<string>(_stopReasons);
            if (fullReplacement && CollectionEnabled)
            {
                stopReasons.Add("整份配置发布/回滚会替换全部配置行，需先停用采集");
            }

            var notes = new List<string>(_notes);
            var activePallets = new List<string>();
            var affectsInProgress = false;
            var structural = _touchedCategories.Any(c => c is "DeviceConnection" or "Station" or "Point" or "Curve" or "Alarm");
            var recipeJudgment = _touchedCategories.Any(c => c is "Recipe" or "Limit" or "QualityRule")
                                 || _settingsFields.Contains("activeRecipeId");

            if (activeSessions.Count > 0)
            {
                if (fullReplacement)
                {
                    affectsInProgress = true;
                    activePallets.AddRange(activeSessions.Select(s => s.PalletCode));
                    notes.Add("整份配置发布/回滚会替换全部配置行，在制托盘需先完成或确认处置");
                }
                else if (structural || _settingsFields.Contains("collectEnabled"))
                {
                    affectsInProgress = true;
                    activePallets.AddRange(activeSessions.Select(s => s.PalletCode));
                    notes.Add("采集/判定链路（PLC、工站、点位、曲线或报警）发生变化，正在进行的托盘可能受影响");
                }
                else if (recipeJudgment)
                {
                    var unfrozen = activeSessions.Where(s => !s.HasFrozenRecipeSnapshot).ToList();
                    if (unfrozen.Count > 0)
                    {
                        affectsInProgress = true;
                        activePallets.AddRange(unfrozen.Select(s => s.PalletCode));
                        notes.Add("存在未冻结首站判定快照的在制托盘（升级前旧会话），型号/限值变更会影响其后续判定");
                    }
                    else
                    {
                        notes.Add("在制托盘已在首站冻结判定快照，型号/限值变更只影响后续新件");
                    }
                }
            }

            return new ConfigurationImpactScope(
                _affectedStations.Where(x => !string.IsNullOrWhiteSpace(x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                _affectedRecipes.Where(x => !string.IsNullOrWhiteSpace(x)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                _judgmentRules.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList(),
                stopReasons.Count > 0,
                stopReasons.Distinct(StringComparer.Ordinal).ToList(),
                affectsInProgress,
                activePallets.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
                notes);
        }

        private void CompareEntities<T>(
            string category,
            string entityType,
            string pathPrefix,
            IReadOnlyDictionary<string, EntityEntry<T>> before,
            IReadOnlyDictionary<string, EntityEntry<T>> after,
            Action<EntityDiff<T>> onDiff)
            where T : class
        {
            foreach (var key in before.Keys.Union(after.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
            {
                before.TryGetValue(key, out var oldEntry);
                after.TryGetValue(key, out var newEntry);
                var display = newEntry?.Display ?? oldEntry?.Display ?? key;
                if (oldEntry is null && newEntry is not null)
                {
                    var summary = Summary(newEntry.Value);
                    Added.Add(new ConfigurationChangeItem(category, ConfigurationChangeItem.Added, entityType, key, display, $"{pathPrefix}.{key}", null, summary));
                    onDiff(new EntityDiff<T>(ConfigurationChangeItem.Added, key, display, null, newEntry.Value, null, null, null, null));
                }
                else if (oldEntry is not null && newEntry is null)
                {
                    var summary = Summary(oldEntry.Value);
                    Removed.Add(new ConfigurationChangeItem(category, ConfigurationChangeItem.Removed, entityType, key, display, $"{pathPrefix}.{key}", summary, null));
                    onDiff(new EntityDiff<T>(ConfigurationChangeItem.Removed, key, display, oldEntry.Value, null, null, null, null, null));
                }
                else if (oldEntry is not null && newEntry is not null)
                {
                    var oldFields = Flatten(oldEntry.Value);
                    var newFields = Flatten(newEntry.Value);
                    foreach (var field in oldFields.Keys.Union(newFields.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
                    {
                        oldFields.TryGetValue(field, out var oldValue);
                        newFields.TryGetValue(field, out var newValue);
                        if (string.Equals(oldValue, newValue, StringComparison.Ordinal)) continue;
                        Modified.Add(new ConfigurationChangeItem(
                            category,
                            ConfigurationChangeItem.Modified,
                            entityType,
                            key,
                            display,
                            $"{pathPrefix}.{key}.{field}",
                            oldValue,
                            newValue));
                        onDiff(new EntityDiff<T>(
                            ConfigurationChangeItem.Modified,
                            key,
                            display,
                            oldEntry.Value,
                            newEntry.Value,
                            field,
                            oldValue,
                            newValue,
                            null));
                    }
                }
            }
        }

        private static string PlcKey(PlcConnectionSnapshot p)
            => p.Id > 0 ? $"id:{p.Id}" : $"name:{p.Name.Trim().ToLowerInvariant()}";

        private static string StationKey(StationSnapshot s)
            => s.Id > 0 ? $"id:{s.Id}" : $"code:{s.Code.Trim().ToLowerInvariant()}";

        private static string RecipeKey(RecipeSnapshotItem r)
            => r.Id > 0 ? $"id:{r.Id}" : $"code:{r.Code.Trim().ToLowerInvariant()}";

        private static string AlarmKey(StationAlarmSnapshot a)
            => a.Id > 0 ? $"id:{a.Id}" : $"name:{a.StationId}:{a.Name.Trim().ToLowerInvariant()}";

        private static Dictionary<string, string> Flatten<T>(T value)
        {
            using var document = JsonDocument.Parse(ConfigurationSnapshotJson.Serialize(value));
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            FlattenElement(document.RootElement, "", result);
            return result;
        }

        private static void FlattenElement(JsonElement element, string prefix, Dictionary<string, string> target)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        var path = string.IsNullOrEmpty(prefix) ? property.Name : $"{prefix}.{property.Name}";
                        FlattenElement(property.Value, path, target);
                    }

                    break;
                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        FlattenElement(item, $"{prefix}[{index}]", target);
                        index++;
                    }

                    break;
                default:
                    if (!string.IsNullOrEmpty(prefix))
                    {
                        target[prefix] = FormatValue(element);
                    }

                    break;
            }
        }

        private static string FormatValue(JsonElement element)
            => element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => "null",
                JsonValueKind.String => element.GetString() ?? "",
                _ => element.GetRawText()
            };

        private static string Summary<T>(T value)
        {
            var json = ConfigurationSnapshotJson.Serialize(value);
            return json.Length <= 400 ? json : json[..400] + "…";
        }

        private sealed record EntityEntry<T>(string Key, string Display, T Value);

        private sealed record EntityDiff<T>(
            string Kind,
            string Key,
            string Display,
            T? Before,
            T? After,
            string? Field,
            string? BeforeValue,
            string? AfterValue,
            string? Summary)
            where T : class;
    }
}
