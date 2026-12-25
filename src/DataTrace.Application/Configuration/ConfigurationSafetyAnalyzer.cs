using System.Text.RegularExpressions;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

public enum ConfigurationSafetySeverity
{
    Warning = 0,
    Blocking = 1
}

/// <summary>配置发布前安全检查发现的一条问题。</summary>
public sealed record ConfigurationSafetyIssue(
    string Code,
    ConfigurationSafetySeverity Severity,
    string Message,
    string? StationCode = null,
    string? EntityKey = null)
{
    public bool IsBlocking => Severity == ConfigurationSafetySeverity.Blocking;
}

/// <summary>配置发布前安全检查结果；HasBlocking 为 true 时禁止发布。</summary>
public sealed record ConfigurationSafetyReport(IReadOnlyList<ConfigurationSafetyIssue> Issues)
{
    public static ConfigurationSafetyReport Empty { get; } = new([]);

    public bool HasBlocking => Issues.Any(x => x.IsBlocking);

    public IReadOnlyList<ConfigurationSafetyIssue> BlockingIssues
        => Issues.Where(x => x.IsBlocking).ToList();
}

/// <summary>发布前影响摘要：面向人工确认的数量化摘要。</summary>
public sealed record ConfigurationImpactSummary(
    int StationChanges,
    int PlcConnectionChanges,
    int PointAddressChanges,
    int RecipeLimitChanges,
    int AlarmRuleChanges,
    int AffectedInProgressProducts,
    IReadOnlyList<string> AffectedStations,
    IReadOnlyList<string> ActivePalletCodes)
{
    public static ConfigurationImpactSummary Empty { get; } = new(0, 0, 0, 0, 0, 0, [], []);
}

/// <summary>
/// 配置影响分析：在已有路径级差异之上，按发布确认口径汇总变化数量与受影响在制产品。
/// 纯内存计算，不访问数据库。
/// </summary>
public static class ConfigurationImpactAnalyzer
{
    public static ConfigurationImpactSummary Summarize(
        ConfigurationPreview preview,
        IReadOnlyList<ActiveSessionSummary>? activeSessions = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var stations = new HashSet<string>(preview.Impact.AffectedStations, StringComparer.OrdinalIgnoreCase);
        var pallets = new HashSet<string>(preview.Impact.ActivePallets, StringComparer.OrdinalIgnoreCase);
        var affectsInProgress = preview.Impact.AffectsInProgressPallets
                                || (activeSessions is { Count: > 0 } && preview.HasChanges);
        if (activeSessions is { Count: > 0 } && affectsInProgress)
        {
            foreach (var session in activeSessions)
            {
                if (!string.IsNullOrWhiteSpace(session.PalletCode))
                {
                    pallets.Add(session.PalletCode);
                }
            }
        }

        var stationChanges = preview.Changes.Count(x => x.EntityType is "Station" or "StationSettings");
        var plcChanges = preview.Changes.Count(x => x.EntityType == "PlcConnection");
        var addressChanges = preview.Changes.Count(x =>
            x.EntityType == "TagDefinition"
            && (x.ChangeKind == ConfigurationChangeItem.Added
                || x.ChangeKind == ConfigurationChangeItem.Removed
                || (!string.IsNullOrEmpty(x.Path) && x.Path.EndsWith(".address", StringComparison.OrdinalIgnoreCase))));
        var recipeLimitChanges = preview.Changes.Count(x =>
            x.EntityType is "RecipeLimit" or "TagDefaultLimit" or "EffectiveLimit");
        var alarmChanges = preview.Changes.Count(x => x.EntityType == "StationAlarm");

        return new ConfigurationImpactSummary(
            stationChanges,
            plcChanges,
            addressChanges,
            recipeLimitChanges,
            alarmChanges,
            affectsInProgress ? Math.Max(pallets.Count, activeSessions?.Count ?? 0) : 0,
            stations.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            pallets.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    public static ConfigurationImpactSummary Summarize(
        ConfigurationPreview preview,
        IReadOnlyList<ActiveSessionSummary>? activeSessions,
        int activeProductCount)
    {
        var summary = Summarize(preview, activeSessions);
        return summary with
        {
            AffectedInProgressProducts = summary.AffectedInProgressProducts > 0
                ? Math.Max(summary.AffectedInProgressProducts, activeProductCount)
                : 0
        };
    }
}

/// <summary>
/// 配置发布前安全检查：在现有结构/外键校验之上覆盖现场高频错误。
/// 任何 Blocking 问题都应阻止发布。默认地址与能力判断不依赖 PLC 驱动工程，
/// 可通过构造参数注入驱动层更严格的地址解析器与能力校验器。
/// </summary>
public sealed class ConfigurationSafetyAnalyzer
{
    private readonly Func<PlcBrand, string, string?> _addressChecker;
    private readonly Func<PlcBrand, PlcDataType, string?> _capabilityChecker;

    public ConfigurationSafetyAnalyzer(
        Func<PlcBrand, string, string?>? addressChecker = null,
        Func<PlcBrand, PlcDataType, string?>? capabilityChecker = null)
    {
        _addressChecker = addressChecker ?? DefaultAddressChecker;
        _capabilityChecker = capabilityChecker ?? DefaultCapabilityChecker;
    }

    public ConfigurationSafetyReport Analyze(AppConfigurationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var issues = new List<ConfigurationSafetyIssue>();
        var plcs = (snapshot.PlcConnections ?? []).Where(x => x is not null).ToDictionary(x => x.Id);
        var stations = (snapshot.Stations ?? []).Where(x => x is not null).ToList();

        CheckPointAddresses(plcs, stations, issues);
        CheckTriggerResponseConflicts(plcs, stations, issues);
        CheckReversedLimits(snapshot, issues);
        CheckAddressParseAndCapability(plcs, stations, issues);
        CheckQualityPointUnits(stations, issues);
        CheckMesMapping(snapshot, stations, issues);
        CheckStationOrder(stations, issues);
        CheckWriteBackReadBack(stations, issues);

        return new ConfigurationSafetyReport(issues);
    }

    /// <summary>评估是否允许发布，返回阻断原因；空列表表示允许。</summary>
    public IReadOnlyList<string> GetBlockingReasons(AppConfigurationSnapshot snapshot)
        => Analyze(snapshot).BlockingIssues.Select(x => x.Message).ToList();

    private static void CheckPointAddresses(
        IReadOnlyDictionary<int, PlcConnection> plcs,
        IReadOnlyList<Station> stations,
        List<ConfigurationSafetyIssue> issues)
    {
        var usages = new Dictionary<(int PlcId, string Address), List<(string StationCode, string TagName, int TagId)>>();
        foreach (var station in stations)
        {
            foreach (var tag in station.Tags ?? [])
            {
                if (tag is null || !tag.Enabled || tag.Source != TagDataSource.Plc || string.IsNullOrWhiteSpace(tag.Address))
                {
                    continue;
                }

                var key = (station.PlcConnectionId, NormalizeAddress(tag.Address));
                if (!usages.TryGetValue(key, out var list))
                {
                    list = [];
                    usages[key] = list;
                }

                list.Add((station.Code, tag.Name, tag.Id));
            }
        }

        foreach (var ((plcId, address), list) in usages.OrderBy(x => x.Key.Address, StringComparer.Ordinal))
        {
            if (list.Count <= 1)
            {
                continue;
            }

            plcs.TryGetValue(plcId, out var plc);
            issues.Add(new ConfigurationSafetyIssue(
                "DuplicatePointAddress",
                ConfigurationSafetySeverity.Blocking,
                $"PLC「{plc?.Name ?? plcId.ToString()}」地址 {address} 被多个点位共用：{string.Join("、", list.Select(x => $"{x.StationCode}/{x.TagName}"))}",
                list[0].StationCode,
                address));
        }
    }

    private static void CheckTriggerResponseConflicts(
        IReadOnlyDictionary<int, PlcConnection> plcs,
        IReadOnlyList<Station> stations,
        List<ConfigurationSafetyIssue> issues)
    {
        foreach (var station in stations)
        {
            var trigger = NormalizeAddress(station.TriggerAddress);
            if (trigger.Length == 0)
            {
                continue;
            }

            var responseAddresses = new (string Label, string? Value)[]
            {
                ("事件号地址", station.EventIdAddress),
                ("确认请求地址", station.ConfirmationRequestAddress),
                ("确认响应地址", station.ConfirmationAckAddress),
                ("托盘码地址", station.PalletCodeAddress),
                ("设备状态地址", station.DeviceStateAddress)
            };
            foreach (var (label, value) in responseAddresses)
            {
                var other = NormalizeAddress(value);
                if (other.Length > 0 && other == trigger)
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "TriggerResponseAddressConflict",
                        ConfigurationSafetySeverity.Blocking,
                        $"工站 {station.Code} 触发地址 {trigger} 与{label} {other} 冲突",
                        station.Code,
                        trigger));
                }
            }

            var responseSet = responseAddresses
                .Select(x => NormalizeAddress(x.Value))
                .Where(x => x.Length > 0)
                .ToList();
            foreach (var group in responseSet.GroupBy(x => x).Where(g => g.Count() > 1))
            {
                issues.Add(new ConfigurationSafetyIssue(
                    "TriggerResponseAddressConflict",
                    ConfigurationSafetySeverity.Blocking,
                    $"工站 {station.Code} 多个响应/握手地址复用了同一地址 {group.Key}",
                    station.Code,
                    group.Key));
            }

            foreach (var tag in (station.Tags ?? []).Where(t => t is not null && t.Enabled && t.Source == TagDataSource.Plc))
            {
                if (NormalizeAddress(tag.Address) is { Length: > 0 } tagAddress && responseSet.Contains(tagAddress))
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "TriggerResponseAddressConflict",
                        ConfigurationSafetySeverity.Blocking,
                        $"工站 {station.Code} 点位 {tag.Name} 地址 {tagAddress} 与触发/握手响应地址冲突",
                        station.Code,
                        tagAddress));
                }
            }

            // 同一 PLC 上相邻工站的触发地址也不能重复，否则一个触发会被两站竞争读取。
            var plc = plcs.GetValueOrDefault(station.PlcConnectionId);
            if (plc is not null)
            {
                foreach (var other in stations.Where(x => x.Id != station.Id && x.PlcConnectionId == station.PlcConnectionId))
                {
                    if (NormalizeAddress(other.TriggerAddress) == trigger)
                    {
                        issues.Add(new ConfigurationSafetyIssue(
                            "TriggerResponseAddressConflict",
                            ConfigurationSafetySeverity.Blocking,
                            $"工站 {station.Code} 与工站 {other.Code} 在同一 PLC「{plc.Name}」上使用相同触发地址 {trigger}",
                            station.Code,
                            trigger));
                    }
                }
            }

            // 直连 PLC 设备报警（如 M10 / D100.3）不得落入触发或确认写回寄存器，避免被回写覆盖。
            var writeAddresses = new[] { trigger, NormalizeAddress(station.ConfirmationRequestAddress) }
                .Where(x => x.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var alarm in (station.Alarms ?? []).Where(a => a is not null && a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress)))
            {
                var alarmAddr = NormalizeAddress(alarm.PlcAddress);
                var alarmBaseWord = alarmAddr.Contains('.') && plc?.Brand != PlcBrand.SiemensS7
                    ? alarmAddr[..alarmAddr.IndexOf('.')]
                    : alarmAddr;
                if (writeAddresses.Contains(alarmAddr) || writeAddresses.Contains(alarmBaseWord))
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "TriggerResponseAddressConflict",
                        ConfigurationSafetySeverity.Blocking,
                        $"工站 {station.Code} 设备报警「{alarm.Name}」地址 {alarmAddr} 与触发/写入握手寄存器冲突",
                        station.Code,
                        alarmAddr));
                }
            }
        }

        // 同一个 PLC 下多条启用报警不得绑定完全相同的位/字地址（避免双重触发与语义混乱）。
        var alarmBindings = new Dictionary<(int PlcId, string Address), List<(string StationCode, string AlarmName)>>();
        foreach (var station in stations)
        {
            foreach (var alarm in (station.Alarms ?? []).Where(a => a is not null && a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress)))
            {
                var key = (station.PlcConnectionId, NormalizeAddress(alarm.PlcAddress));
                if (!alarmBindings.TryGetValue(key, out var list))
                {
                    list = [];
                    alarmBindings[key] = list;
                }

                list.Add((station.Code, alarm.Name));
            }
        }

        foreach (var ((plcId, address), list) in alarmBindings.Where(kv => kv.Value.Count > 1))
        {
            plcs.TryGetValue(plcId, out var plc);
            issues.Add(new ConfigurationSafetyIssue(
                "DuplicateAlarmAddress",
                ConfigurationSafetySeverity.Blocking,
                $"PLC「{plc?.Name ?? plcId.ToString()}」报警地址 {address} 被多条报警重复绑定：{string.Join("、", list.Select(x => $"{x.StationCode}/{x.AlarmName}"))}",
                list[0].StationCode,
                address));
        }
    }

    private static void CheckReversedLimits(AppConfigurationSnapshot snapshot, List<ConfigurationSafetyIssue> issues)
    {
        foreach (var station in snapshot.Stations ?? [])
        {
            foreach (var tag in station.Tags ?? [])
            {
                if (tag is null || !tag.Enabled)
                {
                    continue;
                }

                var direct = DirectReversedError(tag.LowerLimit, tag.UpperLimit, tag.WarningLowerLimit, tag.WarningUpperLimit);
                if (direct is not null)
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "ReversedLimit",
                        ConfigurationSafetySeverity.Blocking,
                        $"点位 {station.Code}/{tag.Name} 限值反向：{direct}",
                        station.Code,
                        tag.Name));
                    continue;
                }

                var consistency = TagLimits.From(tag).ConsistencyError();
                if (!string.IsNullOrWhiteSpace(consistency))
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "ReversedLimit",
                        ConfigurationSafetySeverity.Blocking,
                        $"点位 {station.Code}/{tag.Name} 限值互相矛盾：{consistency}",
                        station.Code,
                        tag.Name));
                }
            }
        }

        var tagById = (snapshot.Stations ?? [])
            .SelectMany(s => s.Tags ?? [])
            .Where(t => t is not null)
            .GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => g.First());
        foreach (var recipe in snapshot.Recipes ?? [])
        {
            foreach (var limit in recipe.Limits ?? [])
            {
                if (limit is null)
                {
                    continue;
                }

                var direct = DirectReversedError(limit.LowerLimit, limit.UpperLimit, limit.WarningLowerLimit, limit.WarningUpperLimit);
                if (direct is not null)
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "ReversedLimit",
                        ConfigurationSafetySeverity.Blocking,
                        $"型号 {recipe.Code} 限值反向：{direct}",
                        tagById.TryGetValue(limit.TagId, out var tag) ? tag.Name : null,
                        $"recipe:{recipe.Code}/{limit.TagId}"));
                    continue;
                }

                if (tagById.TryGetValue(limit.TagId, out var sourceTag))
                {
                    var merged = TagLimits.From(sourceTag).Override(TagLimits.From(limit));
                    var consistency = merged.ConsistencyError();
                    if (!string.IsNullOrWhiteSpace(consistency))
                    {
                        issues.Add(new ConfigurationSafetyIssue(
                            "ReversedLimit",
                            ConfigurationSafetySeverity.Blocking,
                            $"型号 {recipe.Code} 覆盖点位 {sourceTag.Name} 限值互相矛盾：{consistency}",
                            null,
                            $"recipe:{recipe.Code}/{sourceTag.Name}"));
                    }
                }
            }
        }
    }

    private static string? DirectReversedError(double? lower, double? upper, double? warningLower, double? warningUpper)
    {
        if (lower is { } l && upper is { } u && l > u)
        {
            return $"下限 {l} 大于上限 {u}";
        }

        if (warningLower is { } wl && warningUpper is { } wu && wl > wu)
        {
            return $"预警下限 {wl} 大于预警上限 {wu}";
        }

        return null;
    }

    private void CheckAddressParseAndCapability(
        IReadOnlyDictionary<int, PlcConnection> plcs,
        IReadOnlyList<Station> stations,
        List<ConfigurationSafetyIssue> issues)
    {
        foreach (var plc in plcs.Values)
        {
            if (!Enum.IsDefined(plc.Brand))
            {
                issues.Add(new ConfigurationSafetyIssue(
                    "UnsupportedPlcBrand",
                    ConfigurationSafetySeverity.Blocking,
                    $"PLC「{plc.Name}」配置了未知品牌 {(int)plc.Brand}",
                    null,
                    plc.Name));
                continue;
            }

            if (plc.Heartbeat is { Enabled: true } heartbeat)
            {
                CheckAddress(plc.Brand, heartbeat.Address, $"PLC「{plc.Name}」心跳地址", null, issues);
            }
        }

        foreach (var station in stations)
        {
            if (!plcs.TryGetValue(station.PlcConnectionId, out var plc))
            {
                continue;
            }

            if (AcquisitionStrategyConfig.RequiresPlcTrigger(station) || !string.IsNullOrWhiteSpace(station.TriggerAddress))
            {
                CheckAddress(plc.Brand, station.TriggerAddress, $"工站 {station.Code} 触发地址", station.Code, issues);
            }

            CheckAddress(plc.Brand, station.PalletCodeAddress, $"工站 {station.Code} 托盘码地址", station.Code, issues);
            foreach (var (label, address) in new[]
                     {
                         ("事件号地址", station.EventIdAddress),
                         ("确认请求地址", station.ConfirmationRequestAddress),
                         ("确认响应地址", station.ConfirmationAckAddress),
                         ("设备状态地址", station.DeviceStateAddress)
                     })
            {
                if (!string.IsNullOrWhiteSpace(address))
                {
                    CheckAddress(plc.Brand, address, $"工站 {station.Code} {label}", station.Code, issues);
                }
            }

            foreach (var tag in (station.Tags ?? []).Where(t => t is not null && t.Enabled && t.Source == TagDataSource.Plc))
            {
                if (CheckAddress(plc.Brand, tag.Address, $"点位 {station.Code}/{tag.Name}", station.Code, issues))
                {
                    if (_capabilityChecker(plc.Brand, tag.DataType) is { Length: > 0 } capabilityError)
                    {
                        issues.Add(new ConfigurationSafetyIssue(
                            "BrandCapabilityMismatch",
                            ConfigurationSafetySeverity.Blocking,
                            $"点位 {station.Code}/{tag.Name} 数据类型 {tag.DataType} 与 PLC 品牌 {plc.Brand} 不匹配：{capabilityError}",
                            station.Code,
                            tag.Name));
                    }
                }
            }

            foreach (var alarm in (station.Alarms ?? []).Where(a => a is not null && a.Enabled && !string.IsNullOrWhiteSpace(a.PlcAddress)))
            {
                var alarmErr = _addressChecker(plc.Brand, alarm.PlcAddress!);
                if (!string.IsNullOrWhiteSpace(alarmErr) && !alarmErr.Contains("位地址", StringComparison.Ordinal))
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "UnparseablePlcAddress",
                        ConfigurationSafetySeverity.Blocking,
                        $"工站 {station.Code} 设备报警「{alarm.Name}」地址「{alarm.PlcAddress}」无法解析：{alarmErr}",
                        station.Code,
                        alarm.PlcAddress));
                }
            }

            foreach (var curve in station.Curves ?? [])
            {
                foreach (var series in curve.Series ?? [])
                {
                    if (series.DataType == PlcDataType.String)
                    {
                        issues.Add(new ConfigurationSafetyIssue(
                            "BrandCapabilityMismatch",
                            ConfigurationSafetySeverity.Blocking,
                            $"曲线 {station.Code}/{curve.Code}/{series.Name} 不能使用字符串类型，曲线序列必须为数值类型",
                            station.Code,
                            $"{curve.Code}/{series.Name}"));
                        continue;
                    }

                    if (CheckAddress(plc.Brand, series.StartAddress, $"曲线 {curve.Code}/{series.Name}", station.Code, issues)
                        && _capabilityChecker(plc.Brand, series.DataType) is { Length: > 0 } capabilityError)
                    {
                        issues.Add(new ConfigurationSafetyIssue(
                            "BrandCapabilityMismatch",
                            ConfigurationSafetySeverity.Blocking,
                            $"曲线 {station.Code}/{curve.Code}/{series.Name} 数据类型 {series.DataType} 与 PLC 品牌 {plc.Brand} 不匹配：{capabilityError}",
                            station.Code,
                            $"{curve.Code}/{series.Name}"));
                    }
                }
            }
        }
    }

    private bool CheckAddress(
        PlcBrand brand,
        string? address,
        string subject,
        string? stationCode,
        List<ConfigurationSafetyIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            issues.Add(new ConfigurationSafetyIssue(
                "UnparseablePlcAddress",
                ConfigurationSafetySeverity.Blocking,
                $"{subject} 不能为空",
                stationCode,
                subject));
            return false;
        }

        var error = _addressChecker(brand, address);
        if (!string.IsNullOrWhiteSpace(error))
        {
            issues.Add(new ConfigurationSafetyIssue(
                "UnparseablePlcAddress",
                ConfigurationSafetySeverity.Blocking,
                $"{subject}「{address}」无法解析：{error}",
                stationCode,
                address));
            return false;
        }

        return true;
    }

    private static void CheckQualityPointUnits(IReadOnlyList<Station> stations, List<ConfigurationSafetyIssue> issues)
    {
        foreach (var station in stations)
        {
            foreach (var tag in (station.Tags ?? []).Where(t => t is not null && t.Enabled
                                                               && t.Purpose == TagPurpose.QualityMeasurement))
            {
                if (string.IsNullOrWhiteSpace(tag.Unit))
                {
                    issues.Add(new ConfigurationSafetyIssue(
                        "QualityPointMissingUnit",
                        ConfigurationSafetySeverity.Blocking,
                        $"质量点位 {station.Code}/{tag.Name} 缺少单位",
                        station.Code,
                        tag.Name));
                }
            }
        }
    }

    private static void CheckMesMapping(AppConfigurationSnapshot snapshot, IReadOnlyList<Station> stations, List<ConfigurationSafetyIssue> issues)
    {
        if (snapshot.Settings?.MesEnabled != true)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(snapshot.Settings.MesEndpoint))
        {
            issues.Add(new ConfigurationSafetyIssue(
                "LastStationMissingMesMapping",
                ConfigurationSafetySeverity.Blocking,
                "已启用 MES 出站但未配置 MES 端点，末站无法映射到 MES",
                null,
                "settings.mesEndpoint"));
        }

        var enabled = stations.Where(s => s.Enabled).ToList();
        var lastStations = enabled.Where(s => s.IsLastStation).ToList();
        if (lastStations.Count == 0)
        {
            issues.Add(new ConfigurationSafetyIssue(
                "LastStationMissingMesMapping",
                ConfigurationSafetySeverity.Blocking,
                "已启用 MES 出站但未指定末站，无法绑定 MES 映射",
                null,
                "lastStation"));
            return;
        }

        foreach (var station in lastStations)
        {
            if (string.IsNullOrWhiteSpace(station.Code) || string.IsNullOrWhiteSpace(station.Name))
            {
                issues.Add(new ConfigurationSafetyIssue(
                    "LastStationMissingMesMapping",
                    ConfigurationSafetySeverity.Blocking,
                    $"末站 {station.Id} 缺少编码或名称，无法生成 MES 映射",
                    station.Code,
                    StationKey(station)));
            }
        }
    }

    private static string StationKey(Station station)
        => station.Id > 0 ? $"station:{station.Id}" : $"code:{station.Code}";

    private static void CheckStationOrder(IReadOnlyList<Station> stations, List<ConfigurationSafetyIssue> issues)
    {
        var enabled = stations.Where(s => s.Enabled).OrderBy(s => s.Sequence).ThenBy(s => s.Id).ToList();
        if (enabled.Count == 0)
        {
            return;
        }

        var firstCount = enabled.Count(s => s.IsFirstStation);
        if (firstCount != 1)
        {
            issues.Add(new ConfigurationSafetyIssue(
                "StationOrderBroken",
                ConfigurationSafetySeverity.Blocking,
                $"启用工站必须且只能有一个首站，当前为 {firstCount} 个"));
        }

        var lastCount = enabled.Count(s => s.IsLastStation);
        if (lastCount != 1)
        {
            issues.Add(new ConfigurationSafetyIssue(
                "StationOrderBroken",
                ConfigurationSafetySeverity.Blocking,
                $"启用工站必须且只能有一个末站，当前为 {lastCount} 个"));
        }

        var sequences = enabled.Select(s => s.Sequence).ToList();
        var duplicates = sequences.GroupBy(x => x).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
        {
            issues.Add(new ConfigurationSafetyIssue(
                "StationOrderBroken",
                ConfigurationSafetySeverity.Blocking,
                $"工站顺序存在重复序号（可能形成环路）：{string.Join("、", duplicates)}"));
        }

        var ordered = sequences.Distinct().OrderBy(x => x).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i] != i + 1)
            {
                issues.Add(new ConfigurationSafetyIssue(
                    "StationOrderBroken",
                    ConfigurationSafetySeverity.Blocking,
                    $"工站顺序出现断号：期望连续 1..{ordered.Count}，实际为 {string.Join(",", ordered)}"));
                break;
            }
        }

        var first = enabled.FirstOrDefault(s => s.IsFirstStation);
        var last = enabled.FirstOrDefault(s => s.IsLastStation);
        if (first is not null && first.Sequence != ordered.FirstOrDefault())
        {
            issues.Add(new ConfigurationSafetyIssue(
                "StationOrderBroken",
                ConfigurationSafetySeverity.Blocking,
                $"首站 {first.Code} 序号不是最小序号 {ordered.FirstOrDefault()}"));
        }

        if (last is not null && last.Sequence != ordered.LastOrDefault())
        {
            issues.Add(new ConfigurationSafetyIssue(
                "StationOrderBroken",
                ConfigurationSafetySeverity.Blocking,
                $"末站 {last.Code} 序号不是最大序号 {ordered.LastOrDefault()}"));
        }
    }

    private static void CheckWriteBackReadBack(IReadOnlyList<Station> stations, List<ConfigurationSafetyIssue> issues)
    {
        foreach (var station in stations.Where(s => s.Enabled))
        {
            var hasRequest = !string.IsNullOrWhiteSpace(station.ConfirmationRequestAddress);
            var hasAck = !string.IsNullOrWhiteSpace(station.ConfirmationAckAddress);
            var hasEvent = !string.IsNullOrWhiteSpace(station.EventIdAddress);
            if (hasRequest && (!hasAck || !hasEvent))
            {
                issues.Add(new ConfigurationSafetyIssue(
                    "WriteBackWithoutReadBack",
                    ConfigurationSafetySeverity.Blocking,
                    $"工站 {station.Code} 配置了确认写回请求，但缺少{(hasEvent ? "" : "事件号地址/")}{(hasAck ? "" : "读回确认地址")}，无法校验写回结果",
                    station.Code,
                    station.Code));
            }

            if (hasAck && !hasRequest)
            {
                issues.Add(new ConfigurationSafetyIssue(
                    "WriteBackWithoutReadBack",
                    ConfigurationSafetySeverity.Blocking,
                    $"工站 {station.Code} 配置了确认读回地址但未配置确认请求地址",
                    station.Code,
                    station.Code));
            }
        }
    }

    private static string NormalizeAddress(string? address)
        => (address ?? "").Replace(" ", "", StringComparison.Ordinal).Trim().ToUpperInvariant();

    private static string? DefaultAddressChecker(PlcBrand brand, string address)
    {
        var text = NormalizeAddress(address);
        if (text.Length == 0)
        {
            return "地址不能为空";
        }

        return brand switch
        {
            PlcBrand.Simulator => null,
            PlcBrand.MitsubishiMc3E => MatchWithError(
                @"^(SM|SD|SB|SW|X|Y|M|L|F|B|D|W|R|ZR|TN|TS|TC|CS|CC|CN)[0-9A-F]+(\.[0-9A-F]+)?$",
                text, "三菱地址示例：D100、D100.3、M100、X1A"),
            PlcBrand.SiemensS7 => MatchWithError(
                @"^(?:(?:DB\d+\.)?(?:DBX|DBB|DBW|DBD)\d+(?:\.\d+)?|[IQM]\d+(?:\.\d+)?|DB\d\.DB[XBWD]\d+(?:\.\d+)?)$",
                text, "西门子地址示例：DB1.DBW0、DB1.DBX0.0、M10.0、I0.0、Q0.0"),
            PlcBrand.ModbusTcp => MatchWithError(
                @"^(?:[0134]X\d{1,5}|\d{1,5}(?:\.\d+)?)$",
                text, "Modbus 地址示例：0x1、1x1、3x1、4x1、40001"),
            PlcBrand.OmronFins => MatchWithError(
                @"^(?:CIO|WR|HR|AR|DM|D|W|H|A)\d+(?:\.\d+)?$",
                text, "欧姆龙地址示例：D100、D100.3、W0.0、CIO10"),
            PlcBrand.KeyenceKv => MatchWithError(
                @"^(?:DM|EM|FM|SM|SD|MR|LR|CR|W|Z|R|B|X|Y|T|C|D)\d+(?:\.\d+)?$",
                text, "基恩士 KV 地址示例：DM100、EM100、W100、D100"),
            PlcBrand.InovanceH5U => MatchWithError(
                @"^(?:[DR]\d+(?:\.\d+)?|M\d+|[XY][0-7]+)$",
                text, "汇川 H5U 地址示例：D100、R100、D100.3、M10、X0、Y0"),
            PlcBrand.XinjeModbusTcp => MatchWithError(
                @"^(?:(?:HD|D)\d+(?:\.\d+)?|(?:HM|M)\d+|[XY][0-7]+)$",
                text, "信捷地址示例：D100、HD100、D100.3、M10、HM0、X0、Y0"),
            _ => $"不支持的 PLC 品牌 {(int)brand}"
        };
    }

    private static string? MatchWithError(string pattern, string text, string examples)
        => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            ? null
            : examples;

    private static string? DefaultCapabilityChecker(PlcBrand brand, PlcDataType dataType)
    {
        if (!Enum.IsDefined(brand))
        {
            return $"未知品牌 {(int)brand}";
        }

        if (!Enum.IsDefined(dataType))
        {
            return $"未知数据类型 {(int)dataType}";
        }

        // 内置驱动都支持五种字类型与字符串读取；字符串用于曲线序列时没有数值语义，必须拒绝。
        return null;
    }
}
