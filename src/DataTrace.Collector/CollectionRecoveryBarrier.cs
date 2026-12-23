using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 启动恢复屏障实现：严格按固定七步顺序完成，全部成功前不让采集继续。
/// 步骤之间通过状态中心发布进度，页面据此显示“恢复中”而不是“运行中”。
/// </summary>
public sealed class CollectionRecoveryBarrier : ICollectionRecoveryBarrier
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRuntimeStatusHub _status;
    private readonly ILogger _logger;
    private RecoveryReport _current = RecoveryReport.NotStarted;

    public CollectionRecoveryBarrier(
        IServiceScopeFactory scopeFactory,
        IRuntimeStatusHub status,
        ILogger logger)
    {
        _scopeFactory = scopeFactory;
        _status = status;
        _logger = logger;
    }

    public RecoveryReport Current => _current;

    public async Task<RecoveryReport> RunAsync(IRecoveryPlcProbe? plcProbe, CancellationToken cancellationToken = default)
    {
        var startedAt = DateTime.Now;
        var steps = new List<RecoveryStepResult>();

        // 1. 读取未完成会话
        IReadOnlyList<UnfinishedSessionInfo> unfinished;
        try
        {
            unfinished = await BeginStepAsync(RecoveryStep.LoadUnfinishedSessions, "正在读取未完成会话", cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return Fail(steps, startedAt, RecoveryStep.LoadUnfinishedSessions, ex.Message);
        }

        steps.Add(RecoveryStepResult.Success(
            RecoveryStep.LoadUnfinishedSessions,
            $"未完成会话 {unfinished.Count} 条",
            unfinished.Count));

        // 2. 读取待确认记录 + 无法证明的设备事件（双持久化失效掉电后的强制人工核对）
        IReadOnlyList<PendingWriteBack> pending;
        try
        {
            pending = await ReadPendingAsync(cancellationToken).ConfigureAwait(false);
            var unproven = await ReadUnprovenDeviceEventsAsync(cancellationToken).ConfigureAwait(false);
            if (unproven.Count > 0)
            {
                var first = unproven[0];
                var detail = $"发现 {unproven.Count} 条无法证明的设备事件（双持久化失效后掉电），{first.ReviewRequirement}；"
                             + $"首条流水 {first.SerialNo} 工站 {first.StationCode}，需人工核对后方可放行";
                steps.Add(RecoveryStepResult.Failure(RecoveryStep.LoadPendingConfirmations, detail, unproven.Count));
                return Fail(steps, startedAt, RecoveryStep.LoadPendingConfirmations, detail, alreadyAdded: true);
            }

            // 重启自动核对上一次未完成事件：应急缓存（独立磁盘/备用网络）中的原始快照
            // 逐条核对月库并自动回放，回放成功后仍标记人工核对设备事件身份；回放不了则阻塞采集。
            var emergencyCheck = await ReconcileEmergencyCacheAsync(cancellationToken).ConfigureAwait(false);
            if (emergencyCheck.Unresolved > 0)
            {
                var detail = $"发现 {emergencyCheck.Unresolved} 条应急缓存中的上一次未完成事件尚未核对入库"
                             + $"（{string.Join("；", emergencyCheck.Failures.Take(3))}），需恢复月库后自动核对或人工核对，采集保持阻塞";
                steps.Add(RecoveryStepResult.Failure(RecoveryStep.LoadPendingConfirmations, detail, emergencyCheck.Unresolved));
                return Fail(steps, startedAt, RecoveryStep.LoadPendingConfirmations, detail, alreadyAdded: true);
            }

            var emergencyNote = emergencyCheck.Total > 0
                ? $" · 应急缓存自动核对 {emergencyCheck.Recovered}/{emergencyCheck.Total} 条"
                : "";
            steps.Add(RecoveryStepResult.Success(
                RecoveryStep.LoadPendingConfirmations,
                $"待确认留证 {pending.Count} 条（人工核对 {pending.Count(x => x.ManualReviewRequired)} 条）· 无法证明设备事件 {unproven.Count} 条{emergencyNote}",
                pending.Count + unproven.Count + emergencyCheck.Total));
            _logger.LogInformation("恢复屏障：读取待确认记录 {Count} 条（人工核对 {Manual} 条），无法证明设备事件 {Unproven} 条，应急缓存核对 {Recovered}/{Total} 条",
                pending.Count, pending.Count(x => x.ManualReviewRequired), unproven.Count,
                emergencyCheck.Recovered, emergencyCheck.Total);
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return Fail(steps, startedAt, RecoveryStep.LoadPendingConfirmations, ex.Message);
        }

        // 3. 读取补传队列
        try
        {
            var backlog = await ReadSpoolBacklogAsync(cancellationToken).ConfigureAwait(false);
            steps.Add(RecoveryStepResult.Success(
                RecoveryStep.LoadReplayQueue,
                backlog.OldestAt is { } oldest
                    ? $"补传队列积压 {backlog.Count} 条，最早 {oldest:yyyy-MM-dd HH:mm:ss}"
                    : $"补传队列积压 {backlog.Count} 条",
                backlog.Count));
            _logger.LogInformation("恢复屏障：读取补传队列 {Count} 条", backlog.Count);
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return Fail(steps, startedAt, RecoveryStep.LoadReplayQueue, ex.Message);
        }

        // 4. 对账索引（持久化在制索引意图）
        try
        {
            var relayApplied = await ReconcileIndexIntentsAsync(cancellationToken).ConfigureAwait(false);
            steps.Add(RecoveryStepResult.Success(
                RecoveryStep.ReconcileIndexes,
                $"在制索引意图已全部对账（本轮重放 {relayApplied} 条）",
                relayApplied));
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return Fail(steps, startedAt, RecoveryStep.ReconcileIndexes, ex.Message);
        }

        // 5. 检查配置版本
        AppConfigurationSnapshot snapshot;
        try
        {
            snapshot = await CheckConfigurationAsync(cancellationToken).ConfigureAwait(false);
            steps.Add(RecoveryStepResult.Success(
                RecoveryStep.CheckConfigurationVersion,
                $"配置版本 v{snapshot.Version} · 启用工站 {snapshot.Stations.Count(x => x.Enabled)} 台 · PLC {snapshot.PlcConnections.Count(x => x.Enabled)} 台",
                snapshot.Version));
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return Fail(steps, startedAt, RecoveryStep.CheckConfigurationVersion, ex.Message);
        }

        // 6. 确认 PLC 当前状态（必须实际观测设备，不能只看数据库）
        if (plcProbe is null)
        {
            return Fail(steps, startedAt, RecoveryStep.ConfirmPlcState, "未提供 PLC 当前状态探针，无法完成恢复核对");
        }

        RecoveryStepResult plcStep;
        try
        {
            _status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.ConfirmPlcState, "恢复中：正在确认 PLC 当前状态");
            plcStep = await plcProbe.ConfirmCurrentStateAsync(snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            plcStep = RecoveryStepResult.Failure(RecoveryStep.ConfirmPlcState, ex.Message);
        }

        if (!plcStep.Ok)
        {
            steps.Add(plcStep);
            return Fail(steps, startedAt, RecoveryStep.ConfirmPlcState, plcStep.Error ?? plcStep.Summary, alreadyAdded: true);
        }

        steps.Add(plcStep);

        // 7. 完成恢复（补齐末站关闭、恢复在制索引、清理过期索引）
        try
        {
            var finalized = await CompleteRecoveryAsync(snapshot, unfinished, cancellationToken).ConfigureAwait(false);
            steps.Add(RecoveryStepResult.Success(
                RecoveryStep.CompleteRecovery,
                $"补齐关闭 {finalized.Closed} 条 · 恢复在制索引 {finalized.RestoredIndexes} 条 · 清理过期索引 {finalized.RemovedIndexes} 条",
                finalized.Closed + finalized.RestoredIndexes + finalized.RemovedIndexes));
        }
        catch (Exception ex) when (IsFailure(ex, cancellationToken))
        {
            return Fail(steps, startedAt, RecoveryStep.CompleteRecovery, ex.Message);
        }

        var completedAt = DateTime.Now;
        var report = new RecoveryReport(
            RecoveryPhase.Ready,
            steps,
            startedAt,
            completedAt,
            "启动恢复完成，允许继续采集");
        _current = report;
        _status.SetRecoveryProgress(RecoveryPhase.Ready, null, null);
        _logger.LogInformation(
            "启动恢复完成（{Steps} 步）：未完成会话 {Unfinished} 条，待确认留证 {Pending} 条，补传积压 {Count} 条，配置版本 v{Version}",
            steps.Count,
            unfinished.Count,
            pending.Count,
            steps.FirstOrDefault(x => x.Step == RecoveryStep.LoadReplayQueue)?.Items ?? 0,
            snapshot.Version);
        return report;
    }

    private async Task<IReadOnlyList<UnfinishedSessionInfo>> BeginStepAsync(
        RecoveryStep step,
        string detail,
        CancellationToken cancellationToken)
    {
        _status.SetRecoveryProgress(RecoveryPhase.InProgress, step, $"{detail}");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPalletSessionRecoveryStore>();
        var unfinished = await store.ListUnfinishedSessionsAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("恢复屏障：读取未完成会话 {Count} 条", unfinished.Count);
        return unfinished;
    }

    private async Task<IReadOnlyList<PendingWriteBack>> ReadPendingAsync(CancellationToken cancellationToken)
    {
        _status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.LoadPendingConfirmations, "恢复中：正在读取待确认记录");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var pending = scope.ServiceProvider.GetRequiredService<IPendingWriteBackStore>();
        return await pending.ListUnconfirmedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<UnprovenDeviceEvent>> ReadUnprovenDeviceEventsAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IUnprovenDeviceEventStore>();
        if (store is null)
        {
            return [];
        }

        return await store.ListAsync(includeResolved: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SpoolBacklog> ReadSpoolBacklogAsync(CancellationToken cancellationToken)
    {
        _status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.LoadReplayQueue, "恢复中：正在读取补传队列");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var spool = scope.ServiceProvider.GetRequiredService<ISpoolStore>();
        return await spool.DescribeAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<EmergencyRecoveryCheck> ReconcileEmergencyCacheAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var emergency = scope.ServiceProvider.GetService<IEmergencyCacheStore>();
        if (emergency is null || !emergency.IsConfigured)
        {
            return EmergencyRecoveryCheck.Empty;
        }

        var entries = await emergency.ListEntriesAsync(cancellationToken).ConfigureAwait(false);
        if (entries.Count == 0)
        {
            return EmergencyRecoveryCheck.Empty;
        }

        var recovered = 0;
        var failures = new List<string>();
        foreach (var entry in entries)
        {
            try
            {
                await ReconcileEmergencyEntryAsync(scope.ServiceProvider, entry, cancellationToken).ConfigureAwait(false);
                await emergency.DeleteAsync(entry.Id, cancellationToken).ConfigureAwait(false);
                recovered++;
                _logger.LogWarning(
                    "恢复屏障：应急缓存未完成事件已自动回放并转人工核对，流水 {Serial} 工站 {Station} 层 {Tier} 文件 {EmergencyId}",
                    entry.SerialNo, entry.Request.Record.StationCode, entry.Tier, entry.Id);
            }
            catch (Exception ex) when (IsFailure(ex, cancellationToken))
            {
                failures.Add($"{entry.SerialNo}@{entry.Tier}: {ex.Message}");
            }
        }

        return new EmergencyRecoveryCheck(recovered, failures.Count, entries.Count, failures);
    }

    private static async Task ReconcileEmergencyEntryAsync(
        IServiceProvider services,
        EmergencyCacheEntry entry,
        CancellationToken cancellationToken)
    {
        var query = services.GetRequiredService<ICollectQuery>();
        var writer = services.GetRequiredService<ICollectWriter>();
        var pending = services.GetRequiredService<IPendingWriteBackStore>();
        var request = entry.Request;
        request.RequiresWriteBack = true;
        request.RequiresManualReviewOnPersistence = true;
        var eventIdentity = request.Record.EventIdentity;
        var alreadyExists = !string.IsNullOrWhiteSpace(eventIdentity)
            ? await query.ExistsByEventIdentityAsync(request.MonthKey, eventIdentity, cancellationToken).ConfigureAwait(false)
            : await query.ExistsCollectAsync(request.MonthKey, request.Record.SerialNo,
                request.Record.StationId, request.Record.TriggerTime, cancellationToken).ConfigureAwait(false);
        if (alreadyExists)
        {
            if (request.Record.Id <= 0)
            {
                var existingId = !string.IsNullOrWhiteSpace(eventIdentity)
                    ? await query.FindRecordIdByEventIdentityAsync(request.MonthKey, eventIdentity, cancellationToken).ConfigureAwait(false)
                    : null;
                existingId ??= await query.FindCollectRecordIdAsync(request.MonthKey, request.Record.SerialNo,
                    request.Record.StationId, request.Record.TriggerTime, cancellationToken).ConfigureAwait(false);
                request.Record.Id = existingId
                    ?? throw new InvalidOperationException("已检测到采集记录，但无法恢复其数据库 ID；保留应急缓存继续核对");
            }
            request.PostCommitRepairPending = true;
            await writer.RepairPostCommitStateAsync(request, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await writer.SaveAsync(request, cancellationToken).ConfigureAwait(false);
        }

        if (request.Record.Id > 0)
        {
            await pending.RequireManualReviewByRecordIdAsync(
                request.MonthKey,
                request.Record.Id,
                "重启核对：应急缓存恢复的上一次未完成事件，设备事件身份待人工确认",
                cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record EmergencyRecoveryCheck(
        int Recovered,
        int Unresolved,
        int Total,
        IReadOnlyList<string> Failures)
    {
        public static EmergencyRecoveryCheck Empty { get; } = new(0, 0, 0, []);
    }

    private async Task<int> ReconcileIndexIntentsAsync(CancellationToken cancellationToken)
    {
        _status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.ReconcileIndexes, "恢复中：正在对账索引");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var relay = scope.ServiceProvider.GetRequiredService<ISessionIndexRelay>();
        var applied = 0;
        while (true)
        {
            var before = await relay.CountPendingAsync(cancellationToken).ConfigureAwait(false);
            if (before == 0)
            {
                return applied;
            }

            applied += await relay.RelayPendingAsync(200, cancellationToken).ConfigureAwait(false);
            var after = await relay.CountPendingAsync(cancellationToken).ConfigureAwait(false);
            if (after == 0)
            {
                return applied;
            }

            if (after >= before)
            {
                throw new InvalidOperationException($"在制索引对账仍有 {after} 条未决意图且本轮无进展，采集保持未就绪");
            }
        }
    }

    private async Task<AppConfigurationSnapshot> CheckConfigurationAsync(CancellationToken cancellationToken)
    {
        _status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.CheckConfigurationVersion, "恢复中：正在检查配置版本");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.Version <= 0)
        {
            throw new InvalidOperationException("配置版本无效，无法确认采集规则");
        }

        return snapshot;
    }

    private async Task<(int Closed, int RestoredIndexes, int RemovedIndexes)> CompleteRecoveryAsync(
        AppConfigurationSnapshot snapshot,
        IReadOnlyList<UnfinishedSessionInfo> unfinished,
        CancellationToken cancellationToken)
    {
        _status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.CompleteRecovery, "恢复中：正在完成恢复");
        await using var scope = _scopeFactory.CreateAsyncScope();
        var recoveryStore = scope.ServiceProvider.GetRequiredService<IPalletSessionRecoveryStore>();
        var activeStore = scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();

        var lastStations = snapshot.Stations
            .Where(x => x.Enabled && x.IsLastStation)
            .Select(x => x.Id)
            .ToHashSet();

        var closed = 0;
        var restored = 0;
        var stillOpen = new List<UnfinishedSessionInfo>();

        foreach (var session in unfinished)
        {
            var progress = await recoveryStore.ListSessionProgressAsync(session.MonthKey, session.SessionId, cancellationToken)
                .ConfigureAwait(false);
            var lastRecord = progress.LastOrDefault();
            var completedAtLastStation = lastRecord is not null
                && lastStations.Contains(lastRecord.StationId)
                && lastRecord.ResultCode is ResultCodes.Success or ResultCodes.QualityRejected;

            if (completedAtLastStation && session.Status != SessionStatus.Closed)
            {
                // 断电发生在“记录已提交、会话关闭未落”的窗口：末站记录已正常完成，
                // 会话应补齐为正常关闭，而不是被当成无效/异常会话。
                var changed = await recoveryStore.CompleteRecoveredSessionAsync(
                    session.MonthKey,
                    session.SessionId,
                    lastRecord!.CompleteTime,
                    PalletSessionCloseReasons.RecoveryLastStationCompleted,
                    lastRecord.EventIdentity,
                    lastRecord.ResultCode,
                    cancellationToken).ConfigureAwait(false);
                if (changed)
                {
                    closed++;
                    _logger.LogWarning(
                        "恢复屏障：会话 {Pallet}/{Serial} 末站记录已完成但未关闭，已补齐正常关闭",
                        session.PalletCode, session.SerialNo);
                }

                continue;
            }

            if (session.Status == SessionStatus.Open)
            {
                stillOpen.Add(session);
                var active = await activeStore.FindByPalletAsync(session.PalletCode, cancellationToken).ConfigureAwait(false);
                if (active is null
                    || active.SerialNo != session.SerialNo
                    || active.SessionId != session.SessionId
                    || active.MonthKey != session.MonthKey)
                {
                    await activeStore.UpsertAsync(new ActiveSessionIndex
                    {
                        PalletCode = session.PalletCode,
                        SerialNo = session.SerialNo,
                        SessionId = session.SessionId,
                        MonthKey = session.MonthKey,
                        StartTime = session.StartTime,
                        RecipeCode = session.RecipeCode ?? "",
                        RecipeSnapshot = session.RecipeSnapshot,
                        LastStationId = session.LastStationId,
                        LastStationCode = session.LastStationCode,
                        LastActivityAt = session.LastActivityAt
                    }, cancellationToken).ConfigureAwait(false);
                    restored++;
                    _logger.LogWarning(
                        "恢复屏障：会话 {Pallet}/{Serial} 仍在制，已恢复在制索引",
                        session.PalletCode, session.SerialNo);
                }
            }
        }

        var removed = 0;
        var activeRows = await activeStore.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in activeRows)
        {
            var isStillOpen = stillOpen.Any(x => x.PalletCode == row.PalletCode
                                                  && x.SerialNo == row.SerialNo
                                                  && x.MonthKey == row.MonthKey
                                                  && x.SessionId == row.SessionId);
            if (isStillOpen)
            {
                continue;
            }

            SessionRecoveryState? state;
            try
            {
                state = await recoveryStore.FindSessionAsync(row.MonthKey, row.SessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "恢复屏障：核对在制索引 {Pallet}/{Serial} 对应会话失败，保留该索引待人工核查",
                    row.PalletCode, row.SerialNo);
                continue;
            }

            if (state is null || state.Status == SessionStatus.Closed || state.EndTime is not null)
            {
                await activeStore.RemoveByPalletAsync(row.PalletCode, cancellationToken).ConfigureAwait(false);
                removed++;
            }
        }

        return (closed, restored, removed);
    }

    private RecoveryReport Fail(
        List<RecoveryStepResult> steps,
        DateTime startedAt,
        RecoveryStep step,
        string error,
        bool alreadyAdded = false)
    {
        if (!alreadyAdded)
        {
            steps.Add(RecoveryStepResult.Failure(step, error));
        }

        var report = new RecoveryReport(
            RecoveryPhase.Blocked,
            steps.ToList(),
            startedAt,
            null,
            $"{RecoveryStepText.Describe(step)}失败：{error}");
        _current = report;
        _status.SetRecoveryProgress(RecoveryPhase.Blocked, step, $"{RecoveryStepText.Describe(step)}失败：{error}");
        _logger.LogError("恢复屏障在第 {Step} 步（{Name}）失败，采集保持未就绪：{Error}",
            (int)step, RecoveryStepText.Describe(step), error);
        return report;
    }

    private static bool IsFailure(Exception ex, CancellationToken cancellationToken)
        => ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
}
