using System.Globalization;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Alarms;

/// <summary>
/// 同设备报警自动聚类与根因识别纯函数：
/// 1. 同一设备（DeviceId）或同一工站（StationId）在聚类时间窗内的报警自动归为同一组（ClusterKey）。
/// 2. 即使 100 条同时报警，也能按确定性评分（类型根因优先级 → 严重级别 → 工站拓扑顺序 → 首次发生时间 → Key）选出唯一根报警，其余标记为从属报警。
/// 3. 已恢复（Recovered）或已关闭（Closed）的报警不参与当前故障根因竞争，避免被误认为当前故障。
/// </summary>
public static class AlarmCorrelationRules
{
    public static TimeSpan DefaultClusterWindow { get; } = TimeSpan.FromSeconds(30);

    public static string ResolveClusterKey(
        LineAlarm alarm,
        DateTime now,
        TimeSpan? clusterWindow = null)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        var stationId = alarm.StationId ?? LineAlarmStation.IdOf(alarm.Key, alarm.Kind);
        return BuildClusterKey(stationId > 0 ? stationId : null, alarm.DeviceId, now, clusterWindow);
    }

    public static string ResolveClusterKey(
        AlarmIncidentDraft draft,
        TimeSpan? clusterWindow = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var stationId = draft.StationId ?? LineAlarmStation.IdOf(draft.Key, draft.Kind);
        return BuildClusterKey(stationId > 0 ? stationId : null, draft.DeviceId, draft.RaisedAt, clusterWindow);
    }

    public static string BuildClusterKey(
        int? stationId,
        string? deviceId,
        DateTime timestamp,
        TimeSpan? clusterWindow = null)
    {
        var window = clusterWindow is { } w && w > TimeSpan.Zero ? w : DefaultClusterWindow;
        var aligned = AlarmDedupWindow.For(timestamp, window).Start.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var normalizedStation = stationId is > 0 ? stationId.Value.ToString(CultureInfo.InvariantCulture) : "0";
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            return $"dev:{normalizedStation}:{deviceId.Trim()}:{aligned}";
        }

        if (stationId is > 0)
        {
            return $"sta:{normalizedStation}:{aligned}";
        }

        return $"line:{aligned}";
    }

    /// <summary>
    /// 从一组报警中选出最重要的根因报警。
    /// 仅在仍在发生的活跃报警（StillActive）中竞争根因；若全部已恢复/关闭，则返回 null。
    /// </summary>
    public static AlarmIncidentDraft? SelectPrimaryRootCause(
        IEnumerable<AlarmIncidentDraft> candidates,
        IReadOnlyDictionary<int, int>? stationSequences = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return candidates
            .Where(item => item.StillActive)
            .OrderBy(item => AlarmStormPolicy.RootCausePriority(item.Kind))
            .ThenByDescending(item => item.Severity)
            .ThenBy(item => ResolveStationSequence(item, stationSequences))
            .ThenBy(item => item.RaisedAt)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>
    /// 对同一批活跃报警按设备/工站聚类并建立根报警与从属报警关系。
    /// 已恢复/已关闭报警保留历史归属但不被视为当前故障，也不会抢占活跃根因。
    /// </summary>
    public static IReadOnlyList<AlarmIncidentDraft> Correlate(
        IReadOnlyList<AlarmIncidentDraft> incidents,
        TimeSpan? clusterWindow = null,
        IReadOnlyDictionary<int, int>? stationSequences = null)
    {
        ArgumentNullException.ThrowIfNull(incidents);
        if (incidents.Count == 0)
        {
            return incidents;
        }

        var withCluster = incidents
            .Select(item => string.IsNullOrWhiteSpace(item.ClusterKey) && item.StillActive
                ? item with { ClusterKey = ResolveClusterKey(item, clusterWindow) }
                : item)
            .ToList();

        var rootByCluster = new Dictionary<string, AlarmIncidentDraft>(StringComparer.Ordinal);
        foreach (var group in withCluster.Where(item => item.StillActive && !string.IsNullOrWhiteSpace(item.ClusterKey))
                     .GroupBy(item => item.ClusterKey!, StringComparer.Ordinal))
        {
            var root = SelectPrimaryRootCause(group, stationSequences);
            if (root is not null)
            {
                rootByCluster[group.Key] = root;
            }
        }

        var result = new List<AlarmIncidentDraft>(withCluster.Count);
        foreach (var item in withCluster)
        {
            if (!item.StillActive || string.IsNullOrWhiteSpace(item.ClusterKey)
                || !rootByCluster.TryGetValue(item.ClusterKey, out var root))
            {
                result.Add(item);
                continue;
            }

            if (string.Equals(item.Key, root.Key, StringComparison.Ordinal) && item.Id == root.Id)
            {
                result.Add(item with
                {
                    IsRootCause = true,
                    ParentIncidentId = null,
                    RootIncidentId = null
                });
            }
            else
            {
                var rootId = root.Id > 0 ? root.Id : (long?)null;
                result.Add(item with
                {
                    IsRootCause = false,
                    ParentIncidentId = rootId,
                    RootIncidentId = rootId
                });
            }
        }

        return result;
    }

    private static int ResolveStationSequence(
        AlarmIncidentDraft item,
        IReadOnlyDictionary<int, int>? stationSequences)
    {
        var stationId = item.StationId ?? LineAlarmStation.IdOf(item.Key, item.Kind);
        if (stationId <= 0)
        {
            return 0;
        }

        if (stationSequences is not null && stationSequences.TryGetValue(stationId, out var seq))
        {
            return seq;
        }

        return stationId;
    }
}
