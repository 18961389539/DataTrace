using DataTrace.Domain.Constants;
using DataTrace.Domain.Operations;
using DataTrace.Application.Realtime;

namespace DataTrace.Application.Alarms;

/// <summary>
/// 哪些异常要叫人。纯函数：页面、后台轮询和测试用同一份判断。
/// </summary>
public static class LineAlarmRules
{
    public static LineAlarmSnapshot Evaluate(
        bool collectEnabled,
        DateTime lastCollectorAt,
        bool mesEnabled,
        int mesPendingCount,
        DateTime? mesOldestPendingAt,
        IReadOnlyList<StationNgStreak> ngStreaks,
        DateTime now,
        IReadOnlyList<StationFaultNotice>? stationFaults = null,
        int spoolPendingCount = 0,
        DateTime? spoolOldestAt = null,
        IReadOnlyList<TagWarningStreak>? warningStreaks = null,
        IReadOnlyList<TagDriftNotice>? drifts = null,
        IReadOnlyList<OpenSessionNotice>? openSessions = null,
        long? diskFreeMegabytes = null,
        IReadOnlyList<ActiveCollectionView>? activeCollections = null,
        int collectionMaxAgeSeconds = 0,
        IReadOnlyList<QueueCapacitySnapshot>? queueCapacities = null,
        IReadOnlyList<StationMemoryHoldNotice>? memoryHolds = null,
        IReadOnlyList<StationDualStorageNotice>? dualStorageFailures = null)
    {
        var alarms = new List<LineAlarm>();

        // 双重存储故障（月库与本地 spool 同时失败）：最高等级报警，即使应急缓存承接也不降级。
        foreach (var dual in (dualStorageFailures ?? [])
                     .OrderBy(x => x.StationCode, StringComparer.Ordinal)
                     .ThenBy(x => x.StationId))
        {
            var code = string.IsNullOrWhiteSpace(dual.StationCode) ? dual.StationId.ToString() : dual.StationCode;
            var detail = string.IsNullOrWhiteSpace(dual.Detail)
                ? "月库与本地 spool 均不可用"
                : dual.Detail.Trim();
            var serial = string.IsNullOrWhiteSpace(dual.SerialNo) ? "" : $" 流水 {dual.SerialNo}";
            var tier = string.IsNullOrWhiteSpace(dual.EmergencyTier) ? "" : $"（应急缓存层 {dual.EmergencyTier}）";
            alarms.Add(new LineAlarm(
                $"dual-storage:{dual.StationId}",
                LineAlarmKind.DualStorageFailure,
                $"工站 {code} 双重存储故障：月库与本地 spool 均失败{serial}，共 {dual.EntryCount} 条受影响{tier}；{detail}",
                dual.StationId,
                Severity: DataTrace.Domain.Enums.AlarmSeverity.Critical));
        }

        // 内存保护独立报警：双持久化失效时原始请求只在内存，掉电即丢，必须单独呼叫。
        foreach (var hold in (memoryHolds ?? [])
                     .OrderBy(x => x.StationCode, StringComparer.Ordinal)
                     .ThenBy(x => x.StationId))
        {
            var code = string.IsNullOrWhiteSpace(hold.StationCode) ? hold.StationId.ToString() : hold.StationCode;
            var waited = hold.HeldSince == default ? "" : $"，已滞留 {Math.Max(0, (int)(now - hold.HeldSince).TotalSeconds)} 秒";
            var detail = string.IsNullOrWhiteSpace(hold.Detail) ? "月库与本地 spool 均不可用" : hold.Detail.Trim();
            alarms.Add(new LineAlarm(
                $"memory-hold:{hold.StationId}",
                LineAlarmKind.MemoryHold,
                $"工站 {code} 内存保护：流水 {hold.SerialNo} 原始请求尚未持久化（重试 {hold.Attempts} 次{waited}）；{detail}",
                hold.StationId,
                Severity: DataTrace.Domain.Enums.AlarmSeverity.Critical));
        }

        // 队列容量饱和（改进项 5）：任一队列达到上限并已暂停接收新任务就叫人。
        // 与 SpoolBacklog / MesBacklog（时间维度的积压）互补：这里是「已经塞不进去了」。
        foreach (var queue in (queueCapacities ?? [])
                     .Where(q => q.Pressure == QueuePressureLevel.Saturated)
                     .OrderBy(q => q.Key, StringComparer.Ordinal))
        {
            var reason = string.IsNullOrWhiteSpace(queue.BacklogReason) ? "消费跟不上传入速率" : queue.BacklogReason;
            var oldestText = queue.OldestAt is { } oldestAt
                ? $"，最老任务 {oldestAt:MM-dd HH:mm:ss} 进入"
                : "";
            var info = string.IsNullOrWhiteSpace(queue.OldestInfo) ? "" : $"（{queue.OldestInfo}）";
            alarms.Add(new LineAlarm(
                $"queue:{queue.Key}",
                LineAlarmKind.QueueBacklog,
                $"{queue.DisplayName}已满（{queue.Depth}/{queue.Capacity}），暂停接收新任务：{reason}{oldestText}{info}。"));
        }

        if (collectEnabled && HeartbeatStale(lastCollectorAt, now))
        {
            alarms.Add(new LineAlarm(
                "heartbeat",
                LineAlarmKind.HeartbeatStale,
                $"采集心跳已停止，超过 {SystemDefaults.StaleHeartbeatSeconds} 秒没有刷新。"));
        }

        // 磁盘刻意不受 collectEnabled 约束：产线停下来检修时，备份、归档与日志照样在吃盘，
        // 而"停了就不叫"恰好会让它在最需要看着磁盘的时候安静。
        // 读不到剩余空间（null）不叫 —— 那是探活该报的"不知道"，不是这里该报的"确实不够"。
        if (diskFreeMegabytes is { } freeMegabytes && freeMegabytes < SystemDefaults.MinDiskFreeMegabytes)
        {
            alarms.Add(new LineAlarm(
                "disk",
                LineAlarmKind.DiskLow,
                $"数据盘只剩 {freeMegabytes} MB，低于 {SystemDefaults.MinDiskFreeMegabytes} MB；写满后采集会开始落库失败。"));
        }

        if (collectEnabled)
        {
            foreach (var fault in (stationFaults ?? []).OrderBy(f => f.StationCode, StringComparer.Ordinal).ThenBy(f => f.StationId))
            {
                var code = string.IsNullOrWhiteSpace(fault.StationCode) ? fault.StationId.ToString() : fault.StationCode;
                var detail = string.IsNullOrWhiteSpace(fault.Detail) ? "原因未记下" : fault.Detail.Trim();
                if (detail.Length > 80)
                {
                    detail = detail[..80];
                }

                alarms.Add(new LineAlarm(
                    $"fault:{fault.StationId}",
                    LineAlarmKind.StationFault,
                    $"工站 {code} 采集故障：{detail}"));
            }

            if (collectionMaxAgeSeconds > 0)
            {
                foreach (var collection in (activeCollections ?? [])
                             .Where(x => x.ElapsedMs >= collectionMaxAgeSeconds * 1000L)
                             .OrderBy(x => x.StationCode, StringComparer.Ordinal))
                {
                    var code = string.IsNullOrWhiteSpace(collection.StationCode) ? "未知工站" : collection.StationCode;
                    alarms.Add(new LineAlarm(
                        $"collection-age:{code}",
                        LineAlarmKind.CollectionOverdue,
                        $"工站 {code} 采集任务已运行 {Math.Max(1, (int)(collection.ElapsedMs / 1000))} 秒，超过配置阈值 {collectionMaxAgeSeconds} 秒。"));
                }
            }
        }

        if (mesEnabled
            && mesPendingCount > 0
            && mesOldestPendingAt is { } oldest
            && now - oldest > TimeSpan.FromHours(SystemDefaults.MesBacklogWarnHours))
        {
            var hours = Math.Max(1, (int)(now - oldest).TotalHours);
            alarms.Add(new LineAlarm(
                "mes",
                LineAlarmKind.MesBacklog,
                $"MES 有 {mesPendingCount} 条记录排队超过 {hours} 小时未推送成功。"));
        }

        if (spoolPendingCount > 0
            && spoolOldestAt is { } spoolOldest
            && now - spoolOldest >= TimeSpan.FromMinutes(SystemDefaults.SpoolBacklogWarnMinutes))
        {
            var minutes = Math.Max(1, (int)(now - spoolOldest).TotalMinutes);
            alarms.Add(new LineAlarm(
                "spool",
                LineAlarmKind.SpoolBacklog,
                $"有 {spoolPendingCount} 件采集记录写库失败，最早一笔已等待 {minutes} 分钟仍未补传入库。"));
        }

        foreach (var streak in ngStreaks
                     .Where(s => s.Count >= SystemDefaults.ConsecutiveNgAlarmCount)
                     .OrderBy(s => s.StationCode, StringComparer.Ordinal)
                     .ThenBy(s => s.Kind)
                     .ThenBy(s => s.StationId))
        {
            var code = string.IsNullOrWhiteSpace(streak.StationCode) ? streak.StationId.ToString() : streak.StationCode;
            if (streak.Kind == StationStreakKind.Process)
            {
                alarms.Add(new LineAlarm(
                    $"proc:{streak.StationId}",
                    LineAlarmKind.ConsecutiveProcess,
                    $"工站 {code} 连续 {streak.Count} 件采集失败或跳站。"));
            }
            else
            {
                alarms.Add(new LineAlarm(
                    $"ng:{streak.StationId}",
                    LineAlarmKind.ConsecutiveNg,
                    $"工站 {code} 连续 {streak.Count} 件质量不合格。"));
            }
        }

        foreach (var streak in (warningStreaks ?? [])
                     .Where(item => item.Count >= SystemDefaults.ConsecutiveNgAlarmCount)
                     .OrderBy(item => item.StationCode, StringComparer.Ordinal)
                     .ThenBy(item => item.TagName, StringComparer.Ordinal))
        {
            alarms.Add(new LineAlarm(
                $"warn:{streak.StationId}:{streak.TagId}",
                LineAlarmKind.ConsecutiveWarning,
                $"工站 {streak.StationCode} 点位 {streak.TagName} 连续 {streak.Count} 件落在预警带。"));
        }

        foreach (var drift in (drifts ?? [])
                     .OrderBy(item => item.StationCode, StringComparer.Ordinal)
                     .ThenBy(item => item.TagName, StringComparer.Ordinal))
        {
            alarms.Add(new LineAlarm(
                $"drift:{drift.StationId}:{drift.TagId}",
                LineAlarmKind.ProcessDrift,
                $"工站 {drift.StationCode} 点位 {drift.TagName} 过程漂移：{drift.Detail}"));
        }

        foreach (var session in openSessions ?? [])
        {
            alarms.Add(new LineAlarm(
                OpenSessionRules.KeyOf(session),
                LineAlarmKind.OpenSession,
                OpenSessionRules.MessageOf(session)));
        }

        return alarms.Count == 0 ? LineAlarmSnapshot.Empty : new LineAlarmSnapshot(alarms);
    }

    /// <summary>这一轮该再次通知的异常。新出现的立刻发；还没解除的按间隔重发。</summary>
    public static IReadOnlyList<LineAlarm> Due(
        IReadOnlyList<LineAlarm> active,
        IReadOnlyDictionary<string, DateTime> lastSent,
        DateTime now,
        TimeSpan repeat)
    {
        return active
            .Where(alarm => !lastSent.TryGetValue(alarm.Key, out var sent) || now - sent >= repeat)
            .ToList();
    }

    private static bool HeartbeatStale(DateTime lastCollectorAt, DateTime now)
        => lastCollectorAt == default || now - lastCollectorAt > TimeSpan.FromSeconds(SystemDefaults.StaleHeartbeatSeconds);
}
