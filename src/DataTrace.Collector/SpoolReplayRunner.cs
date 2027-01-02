using System.Data.Common;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 补传的重放执行器：后台循环与诊断页的手动按钮共用同一个入口。
/// </summary>
/// <remarks>
/// 两条路径必须共用一把锁。以前只有后台循环在写，手动补传加进来之后，
/// 同一条缓存可能被"后台正在补"和"有人手点补传"同时写一遍 ——
/// 表现为库里的记录重复，而两边各自的日志都显示成功，事后完全对不上。
/// </remarks>
public sealed class SpoolReplayRunner
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISpoolStore _spool;
    private readonly ILogger<SpoolReplayRunner> _logger;
    private readonly SpoolReplayOptions _options;
    private readonly ICollectorDiagnostics? _diagnostics;
    private readonly IEmergencyCacheStore? _emergency;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private DateTimeOffset? _emergencyStoreBackoffUntilUtc;
    private int _consecutiveStoreOutages;

    public SpoolReplayRunner(
        IServiceScopeFactory scopeFactory,
        ISpoolStore spool,
        ILogger<SpoolReplayRunner> logger,
        SpoolReplayOptions? options = null,
        ICollectorDiagnostics? diagnostics = null,
        IEmergencyCacheStore? emergencyCache = null,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _spool = spool;
        _logger = logger;
        _options = (options ?? new SpoolReplayOptions()).Normalize();
        _diagnostics = diagnostics;
        _emergency = emergencyCache;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>一个批次的文件数：一次目录枚举喂一批，批内逐条补传并删除。</summary>
    private int ReplayBatchSize => _options.BatchSize;

    public async Task<int> ReplayAllAsync(CancellationToken cancellationToken = default, Action<int>? onProgress = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var done = 0;
            while (true)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (_options.MaxEntriesPerRun > 0 && done >= _options.MaxEntriesPerRun) break;
                // 实时采集优先：有采集在途时让路，避免补传吞吐抢占 PLC 写库/磁盘。
                if (_options.YieldToRealtime && IsRealtimeCollectionActive())
                {
                    await Task.Delay(Math.Max(1, _options.DelayBetweenEntriesMs * 4), cancellationToken).ConfigureAwait(false);
                    if (IsRealtimeCollectionActive())
                    {
                        _logger.LogInformation("检测到实时采集在途，补传让路并结束本轮（已完成 {Done} 条）", done);
                        break;
                    }
                }

                // 先只列文件名，再逐条 ReadOne：积压时内存里最多只有当前这一件的请求和曲线。
                // 文件名按既有字典序，补传顺序、查重、失败记录与隔离保持不变。
                var names = await _spool.ListFileNamesAsync(cancellationToken).ConfigureAwait(false);
                if (names.Count == 0 || cancellationToken.IsCancellationRequested) break;

                var handledInPass = 0;
                foreach (var file in names)
                {
                    if (handledInPass >= ReplayBatchSize) break;
                    // 取消只在两条之间生效：单条必须整件做完 —— 记录写进去了却没删掉缓存，
                    // 下一轮补传会把它再写一遍，正是这把锁要防的那种重复。
                    if (cancellationToken.IsCancellationRequested) return done;
                    if (_options.MaxEntriesPerRun > 0 && done >= _options.MaxEntriesPerRun) return done;
                    if (done > 0 && _options.DelayBetweenEntriesMs > 0)
                    {
                        await Task.Delay(_options.DelayBetweenEntriesMs, cancellationToken).ConfigureAwait(false);
                    }

                    var request = await _spool.ReadOneAsync(file, cancellationToken).ConfigureAwait(false);
                    handledInPass++;
                    if (request is null)
                    {
                        // 与旧 ListAsync 相同：坏文件跳过，不阻断后续件。
                        continue;
                    }

                    var result = await TryReplayAsync(file, request).ConfigureAwait(false);
                    if (!result.Ok) return done;

                    done++;
                    onProgress?.Invoke(done);
                }

                if (handledInPass == 0) break;
            }

            if (_emergency is not null && _emergency.IsConfigured)
            {
                var blockedSessions = new HashSet<string>(StringComparer.Ordinal);
                var attemptedIds = new HashSet<string>(StringComparer.Ordinal);
                while (true)
                {
                    if (cancellationToken.IsCancellationRequested) return done;
                    if (_options.MaxEntriesPerRun > 0 && done >= _options.MaxEntriesPerRun) return done;

                    var nowUtc = _timeProvider.GetUtcNow();
                    if (_emergencyStoreBackoffUntilUtc is { } outageUntil && nowUtc < outageUntil)
                    {
                        _logger.LogInformation("应急缓存补传处于存储故障退避期（至 {Until:O}），本轮跳过试写", outageUntil);
                        return done;
                    }

                    if (_options.YieldToRealtime && IsRealtimeCollectionActive())
                    {
                        await Task.Delay(Math.Max(1, _options.DelayBetweenEntriesMs * 4), cancellationToken).ConfigureAwait(false);
                        if (IsRealtimeCollectionActive())
                        {
                            _logger.LogInformation("检测到实时采集在途，应急缓存补传让路并结束本轮（已完成 {Done} 条）", done);
                            return done;
                        }
                    }

                    var entries = await _emergency.ListEntriesAsync(cancellationToken).ConfigureAwait(false);
                    if (entries.Count == 0)
                    {
                        break;
                    }

                    var progressed = false;
                    var anyReady = false;
                    foreach (var entry in entries)
                    {
                        if (cancellationToken.IsCancellationRequested) return done;
                        if (_options.MaxEntriesPerRun > 0 && done >= _options.MaxEntriesPerRun) return done;

                        var sessionKey = SessionDependencyKey(entry);
                        nowUtc = _timeProvider.GetUtcNow();

                        // 已转人工核对或仍在退避期的条目不再自动试写，并阻塞同会话后续有顺序依赖的记录。
                        if (entry.ReplayManualReviewRequired)
                        {
                            blockedSessions.Add(sessionKey);
                            continue;
                        }

                        if (entry.NextAttemptAtUtc is { } nextAttempt && nowUtc < nextAttempt)
                        {
                            blockedSessions.Add(sessionKey);
                            continue;
                        }

                        if (blockedSessions.Contains(sessionKey))
                        {
                            continue;
                        }

                        if (!attemptedIds.Add(entry.Id))
                        {
                            continue;
                        }

                        anyReady = true;
                        if (done > 0 && _options.DelayBetweenEntriesMs > 0)
                        {
                            await Task.Delay(_options.DelayBetweenEntriesMs, cancellationToken).ConfigureAwait(false);
                        }

                        var outcome = await TryReplayEmergencyAsync(entry).ConfigureAwait(false);
                        if (outcome.StoreUnavailable)
                        {
                            return done;
                        }

                        if (!outcome.Result.Ok)
                        {
                            blockedSessions.Add(sessionKey);
                            continue;
                        }

                        progressed = true;
                        done++;
                        onProgress?.Invoke(done);
                    }

                    if (!progressed || !anyReady)
                    {
                        break;
                    }
                }
            }

            return done;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsRealtimeCollectionActive()
        => _diagnostics is not null && _diagnostics.ActiveCollections.Count > 0;

    /// <summary>手动补传指定的一条。成败与原因直接回给页面。</summary>
    public async Task<SpoolReplayResult> ReplayOneAsync(string fileName, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 重新读一遍而不是让调用方把请求传进来：页面上的列表可能是几秒前的，
            // 而这条在此期间可能已经被后台补传成功并删掉了 —— 拿旧快照去写会造出一条重复记录。
            // 但只读这一条：队列大起来之后，为找它而把整队反序列化一遍，点击代价会随队列长度增长。
            var request = await _spool.ReadOneAsync(fileName, cancellationToken).ConfigureAwait(false);
            if (request is null)
            {
                var emergencyRequest = _emergency is not null && _emergency.IsConfigured
                    ? await _emergency.ReadOneAsync(fileName, cancellationToken).ConfigureAwait(false)
                    : null;
                if (emergencyRequest is not null)
                {
                    var existing = (await _emergency!.ListEntriesAsync(cancellationToken).ConfigureAwait(false))
                        .FirstOrDefault(x => string.Equals(x.Id, fileName, StringComparison.Ordinal));
                    var outcome = await TryReplayEmergencyRequestAsync(
                        fileName,
                        emergencyRequest,
                        existing?.Tier,
                        existing?.FailureAttempts ?? 0).ConfigureAwait(false);
                    return outcome.Result;
                }

                return new SpoolReplayResult(false, "这条缓存已经不在了（多半刚被补传成功或已被清理）");
            }

            return await TryReplayAsync(fileName, request).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SpoolReplayResult> TryReplayAsync(string file, CollectSaveRequest request)
    {
        try
        {
            return await ReplayCoreAsync(
                request,
                () => _spool.DeleteAsync(file),
                successLabel: $"补传成功 {file}",
                skipLabel: $"补传跳过 {file}").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "补传失败 {SpoolFile} {Serial}，稍后重试", file, request.Record.SerialNo);
            await _spool.NoteFailureAsync(file, ex.Message).ConfigureAwait(false);
            return new SpoolReplayResult(false, ex.Message);
        }
    }

    private readonly record struct EmergencyReplayOutcome(SpoolReplayResult Result, bool StoreUnavailable);

    private Task<EmergencyReplayOutcome> TryReplayEmergencyAsync(EmergencyCacheEntry entry)
        => TryReplayEmergencyRequestAsync(entry.Id, entry.Request, entry.Tier, entry.FailureAttempts);

    private async Task<EmergencyReplayOutcome> TryReplayEmergencyRequestAsync(
        string id,
        CollectSaveRequest request,
        string? tier,
        int previousAttempts)
    {
        try
        {
            var result = await ReplayCoreAsync(
                request,
                () => _emergency!.DeleteAsync(id),
                successLabel: $"应急缓存补传成功 {id}（层 {tier ?? "unknown"}）",
                skipLabel: $"应急缓存补传跳过 {id}").ConfigureAwait(false);
            _consecutiveStoreOutages = 0;
            _emergencyStoreBackoffUntilUtc = null;
            return new EmergencyReplayOutcome(result, StoreUnavailable: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var nowUtc = _timeProvider.GetUtcNow();
            if (IsStoreUnavailableException(ex))
            {
                _consecutiveStoreOutages++;
                var outageBackoff = ComputeBackoff(
                    _options.EmergencyStoreOutageBackoffSeconds,
                    _consecutiveStoreOutages,
                    _options.EmergencyMaxBackoffSeconds);
                _emergencyStoreBackoffUntilUtc = outageBackoff > TimeSpan.Zero ? nowUtc + outageBackoff : null;
                _logger.LogWarning(ex,
                    "应急缓存补传检测到数据库或存储整体不可用（{EmergencyId} {Serial}），本轮立即结束并退避 {BackoffSeconds} 秒",
                    id, request.Record.SerialNo, outageBackoff.TotalSeconds);
                return new EmergencyReplayOutcome(new SpoolReplayResult(false, ex.Message), StoreUnavailable: true);
            }

            var nextAttempts = previousAttempts + 1;
            var requireManualReview = nextAttempts >= _options.EmergencyMaxFailureCount;
            var retryBackoff = requireManualReview
                ? TimeSpan.Zero
                : ComputeBackoff(_options.EmergencyBaseBackoffSeconds, nextAttempts, _options.EmergencyMaxBackoffSeconds);
            var nextAttemptAtUtc = requireManualReview
                ? (DateTimeOffset?)null
                : retryBackoff > TimeSpan.Zero ? nowUtc + retryBackoff : nowUtc;
            await _emergency!.NoteFailureAsync(
                id,
                ex.Message,
                nextAttemptAtUtc,
                requireManualReview,
                nowUtc).ConfigureAwait(false);

            if (requireManualReview)
            {
                _logger.LogError(ex,
                    "应急缓存补传连续失败达到阈值 {Threshold} 次（{EmergencyId} {Serial}），已转人工核对并保留原件",
                    _options.EmergencyMaxFailureCount, id, request.Record.SerialNo);
            }
            else
            {
                _logger.LogWarning(ex,
                    "应急缓存补传单条失败（第 {Attempt} 次，{EmergencyId} {Serial}），仅暂停同会话后续记录，下次重试 {NextAttemptAt:O}",
                    nextAttempts, id, request.Record.SerialNo, nextAttemptAtUtc);
            }

            return new EmergencyReplayOutcome(new SpoolReplayResult(false, ex.Message), StoreUnavailable: false);
        }
    }

    private static string SessionDependencyKey(EmergencyCacheEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.SerialNo))
        {
            return $"sn:{entry.MonthKey ?? ""}|{entry.SerialNo}";
        }

        if (!string.IsNullOrWhiteSpace(entry.PalletCode))
        {
            return $"pal:{entry.MonthKey ?? ""}|{entry.PalletCode}";
        }

        return $"id:{entry.Id}";
    }

    private static TimeSpan ComputeBackoff(int baseSeconds, int attempt, int maxSeconds)
    {
        if (baseSeconds <= 0 || maxSeconds <= 0)
        {
            return TimeSpan.Zero;
        }

        var shift = Math.Clamp(attempt - 1, 0, 10);
        var seconds = Math.Min((long)maxSeconds, (long)baseSeconds << shift);
        return TimeSpan.FromSeconds(seconds);
    }

    internal static bool IsStoreUnavailableException(Exception ex)
    {
        switch (ex)
        {
            case AggregateException agg:
                return agg.InnerExceptions.Any(IsStoreUnavailableException);
            case InvalidDataException:
                return false;
            case IOException or UnauthorizedAccessException or TimeoutException:
                return true;
            case DbException dbEx:
                return !IsPerRecordDbError(dbEx);
        }

        return ex.InnerException is not null && IsStoreUnavailableException(ex.InnerException);
    }

    private static bool IsPerRecordDbError(DbException dbEx)
    {
        var code = dbEx.ErrorCode;
        var sqliteProp = dbEx.GetType().GetProperty("SqliteErrorCode");
        if (sqliteProp?.PropertyType == typeof(int) && sqliteProp.GetValue(dbEx) is int sqliteCode)
        {
            code = sqliteCode;
        }

        // SQLite 约束冲突(19) 与数据类型不匹配(20) 属于单条数据错误；其余（BUSY/LOCKED/READONLY/IOERR/CORRUPT/FULL/CANTOPEN 等）按库不可用处理。
        return code is 19 or 20;
    }

    private async Task<SpoolReplayResult> ReplayCoreAsync(
        CollectSaveRequest request,
        Func<Task> deleteAsync,
        string successLabel,
        string skipLabel)
    {
        // 流水号与文件名都要带上：补传发生在另一个后台循环里，作用域早没了，
        // 只有这两个字段能把它接回"这件当初为什么没入库"那一行。
        var serial = request.Record.SerialNo;
        // Spool/应急缓存可能代表数据库故障期间 PLC 确认也失败的件。
        // Keep unknown device state so replay atomically creates a pending confirmation.
        await using var scope = _scopeFactory.CreateAsyncScope();
        var maintenance = scope.ServiceProvider.GetRequiredService<IDataMaintenanceBarrier>();
        await using var lease = await maintenance.EnterReadAsync(CancellationToken.None).ConfigureAwait(false);

        // 按同一次采集查重：流水号属于托盘会话，会被多个工站复用。
        // 数据已写入但缓存没删掉时，命中才按已入库收尾。
        var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
        var runtime = scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        var eventIdentity = request.Record.EventIdentity;
        var alreadyExists = !string.IsNullOrWhiteSpace(eventIdentity)
            ? await query.ExistsByEventIdentityAsync(request.MonthKey, eventIdentity).ConfigureAwait(false)
            : await query.ExistsCollectAsync(request.MonthKey, serial, request.Record.StationId, request.Record.TriggerTime).ConfigureAwait(false);
        if (alreadyExists)
        {
            if (request.Record.Id <= 0)
            {
                var existingId = !string.IsNullOrWhiteSpace(eventIdentity)
                    ? await query.FindRecordIdByEventIdentityAsync(request.MonthKey, eventIdentity).ConfigureAwait(false)
                    : null;
                existingId ??= await query.FindCollectRecordIdAsync(request.MonthKey, serial,
                    request.Record.StationId, request.Record.TriggerTime).ConfigureAwait(false);
                request.Record.Id = existingId
                    ?? throw new InvalidOperationException("已检测到采集记录，但无法恢复其数据库 ID；保留缓存继续重试");
            }
            await runtime.RepairPostCommitStateAsync(request).ConfigureAwait(false);
            if (request.RequiresManualReviewOnPersistence && request.Record.Id > 0)
            {
                var pending = scope.ServiceProvider.GetRequiredService<IPendingWriteBackStore>();
                await pending.RequireManualReviewByRecordIdAsync(request.MonthKey, request.Record.Id,
                    "月库与本地缓存曾同时不可用；设备事件身份未经确认，等待现场人工核对").ConfigureAwait(false);
            }
            await deleteAsync().ConfigureAwait(false);
            _logger.LogInformation("{SkipLabel} {Serial}：记录已在库（上次写库已成功、缓存没删掉），清掉这条缓存", skipLabel, serial);
            return SpoolReplayResult.Success;
        }

        await runtime.SaveAsync(request).ConfigureAwait(false);
        if (request.RequiresWriteBack || request.MesOutbox is not null)
        {
            // 事件维度核对：补齐/确认原记录、在制索引、MES 意图与待设备确认留证。
            await runtime.RepairPostCommitStateAsync(request).ConfigureAwait(false);
        }
        if (request.RequiresManualReviewOnPersistence && request.Record.Id > 0)
        {
            var pending = scope.ServiceProvider.GetRequiredService<IPendingWriteBackStore>();
            await pending.RequireManualReviewByRecordIdAsync(request.MonthKey, request.Record.Id,
                "月库与本地缓存曾同时不可用；设备事件身份未经确认，等待现场人工核对").ConfigureAwait(false);
        }
        await deleteAsync().ConfigureAwait(false);
        _logger.LogInformation("{SuccessLabel} {Serial}", successLabel, serial);
        return SpoolReplayResult.Success;
    }
}
