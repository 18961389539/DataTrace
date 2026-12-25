using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.StateMachines;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 在制索引意图对账器。月库提交后、config.db 索引更新前硬退出的窗口，
/// 由同事务写入的 <see cref="SessionIndexIntent"/> 兜底：这里按产生顺序重放，
/// 每条都先和当前实态核对（会话关闭、被新流水接管、索引已更新），过期意图作废而不是盲目套用。
/// </summary>
/// <remarks>
/// 三种结局必须区分：<b>应用</b>与<b>作废</b>都写 AppliedAt（终态，不再重试）；
/// <b>暂缓</b>（载荷解析不了等自身异常）不写 AppliedAt —— 它不是过期，是"还没能力判断"，
/// 留给下一轮继续，同时记警告日志供诊断。把暂缓误标成作废会永久丢掉补偿机会。
/// </remarks>
public sealed class SessionIndexRelay : ISessionIndexRelay
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RuntimeDbFactory _runtimeFactory;
    private readonly IActiveSessionStore _activeSessions;
    private readonly ILogger<SessionIndexRelay> _logger;
    private readonly IDataMaintenanceBarrier? _maintenanceBarrier;

    public SessionIndexRelay(
        RuntimeDbFactory runtimeFactory,
        IActiveSessionStore activeSessions,
        ILogger<SessionIndexRelay> logger,
        IDataMaintenanceBarrier? maintenanceBarrier = null)
    {
        _runtimeFactory = runtimeFactory;
        _activeSessions = activeSessions;
        _logger = logger;
        _maintenanceBarrier = maintenanceBarrier;
    }

    private enum IntentOutcome
    {
        /// <summary>核对通过，索引已按意图更新。</summary>
        Applied,

        /// <summary>意图已过期（会话关闭/被新流水接管/对象已不存在），作废。</summary>
        Voided,

        /// <summary>意图自身无法解析或依赖缺失，暂缓：不写终态，下一轮继续，并留诊断。</summary>
        Deferred
    }

    public async Task<int> RelayPendingAsync(int takePerMonth, CancellationToken cancellationToken = default)
    {
        await using var maintenanceLease = _maintenanceBarrier is null
            ? null
            : await _maintenanceBarrier.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        return await RelayPendingCoreAsync(takePerMonth, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> RelayPendingCoreAsync(int takePerMonth, CancellationToken cancellationToken)
    {
        var applied = 0;
        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            await using var db = _runtimeFactory.Open(monthKey);
            var pending = await db.SessionIndexIntents
                .Where(x => x.AppliedAt == null)
                .OrderBy(x => x.CreatedAt)
                .ThenBy(x => x.Id)
                .Take(takePerMonth)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (pending.Count == 0)
            {
                continue;
            }

            foreach (var intent in pending)
            {
                var outcome = await ApplyAsync(intent, cancellationToken).ConfigureAwait(false);
                if (outcome == IntentOutcome.Applied)
                {
                    applied++;
                }

                // 应用与作废都是终态；只有暂缓保持未决，等下一轮重试。
                // 终态用条件 UPDATE 而不是跟踪实体保存：采集侧可能在读取与落终态之间
                // 已经把这条意图删除（它自己 post-commit 处理完了）—— 跟踪实体保存会撞
                // DbUpdateConcurrencyException 炸掉整批；条件 UPDATE 受影响 0 行就当作
                // "已被所有者处理"，正是这条意图想要的结局。
                if (outcome != IntentOutcome.Deferred)
                {
                    await db.SessionIndexIntents
                        .Where(x => x.Id == intent.Id && x.AppliedAt == null)
                        .ExecuteUpdateAsync(
                            setters => setters.SetProperty(i => i.AppliedAt, DateTime.Now),
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        return applied;
    }

    private sealed record OpenSessionCandidate(
        string MonthKey,
        PalletSession Session,
        string RecipeCode,
        int LastStationId,
        string LastStationCode,
        DateTime? LastActivityAt);

    /// <summary>
    /// 从月库未关闭会话 + 未完成索引意图重建在制索引：
    /// 1) 先按既有规则重放未完成意图；
    /// 2) 扫描各月库 Open 且未结束的会话，取每个托盘最新会话作为权威指向；
    /// 3) 索引指向不存在/已关闭会话时清理或修复；已正确的索引保持不变（幂等）。
    /// </summary>
    public async Task<int> RebuildFromRuntimeAsync(CancellationToken cancellationToken = default)
    {
        await using var maintenanceLease = _maintenanceBarrier is null
            ? null
            : await _maintenanceBarrier.EnterReadAsync(cancellationToken).ConfigureAwait(false);

        var restored = await RelayPendingCoreAsync(200, cancellationToken).ConfigureAwait(false);
        var openByPallet = new Dictionary<string, OpenSessionCandidate>(StringComparer.Ordinal);
        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            await using var db = _runtimeFactory.Open(monthKey);
            var openSessions = await db.PalletSessions.AsNoTracking()
                .Where(x => x.Status != SessionStatus.Closed && x.EndTime == null)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var session in openSessions)
            {
                if (string.IsNullOrWhiteSpace(session.PalletCode))
                {
                    continue;
                }

                var latestRecord = await db.CollectRecords.AsNoTracking()
                    .Where(x => x.PalletSessionId == session.Id || x.PalletCode == session.PalletCode && x.SerialNo == session.SerialNo)
                    .OrderByDescending(x => x.TriggerTimeUtc)
                    .ThenByDescending(x => x.TriggerTime)
                    .ThenByDescending(x => x.Id)
                    .Select(x => new
                    {
                        x.RecipeCode,
                        x.StationId,
                        x.StationCode,
                        x.CompleteTime
                    })
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                var candidate = new OpenSessionCandidate(
                    monthKey,
                    session,
                    latestRecord?.RecipeCode ?? "",
                    latestRecord?.StationId ?? 0,
                    latestRecord?.StationCode ?? "",
                    latestRecord?.CompleteTime ?? session.StartTime);
                if (!openByPallet.TryGetValue(session.PalletCode, out var existingCandidate)
                    || IsNewer(candidate, existingCandidate))
                {
                    openByPallet[session.PalletCode] = candidate;
                }
            }
        }

        var existingIndexes = await _activeSessions.ListAsync(cancellationToken).ConfigureAwait(false);
        var existingByPallet = existingIndexes
            .GroupBy(x => x.PalletCode, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(x => x.Id).First(), StringComparer.Ordinal);
        var pallets = new HashSet<string>(openByPallet.Keys, StringComparer.Ordinal);
        pallets.UnionWith(existingByPallet.Keys);

        foreach (var pallet in pallets)
        {
            openByPallet.TryGetValue(pallet, out var candidate);
            existingByPallet.TryGetValue(pallet, out var current);
            if (candidate is not null)
            {
                if (current is not null
                    && string.Equals(current.SerialNo, candidate.Session.SerialNo, StringComparison.Ordinal)
                    && string.Equals(current.MonthKey, candidate.MonthKey, StringComparison.Ordinal)
                    && current.SessionId == candidate.Session.Id
                    && (current.LastActivityAt ?? DateTime.MinValue) >= (candidate.LastActivityAt ?? DateTime.MinValue))
                {
                    continue;
                }

                await _activeSessions.UpsertAsync(new ActiveSessionIndex
                {
                    PalletCode = candidate.Session.PalletCode,
                    SerialNo = candidate.Session.SerialNo,
                    SessionId = candidate.Session.Id,
                    MonthKey = candidate.MonthKey,
                    StartTime = candidate.Session.StartTime,
                    RecipeCode = candidate.RecipeCode,
                    RecipeSnapshot = candidate.Session.RecipeSnapshot,
                    LastStationId = candidate.LastStationId,
                    LastStationCode = candidate.LastStationCode,
                    LastActivityAt = candidate.LastActivityAt
                }, cancellationToken).ConfigureAwait(false);
                restored++;
                continue;
            }

            if (current is not null)
            {
                // 指向的会话不存在、已关闭或已被替换：清理过期在制索引，避免后续站写错月库。
                await _activeSessions.RemoveByPalletAsync(pallet, cancellationToken).ConfigureAwait(false);
                restored++;
            }
        }

        return restored;
    }

    private static bool IsNewer(OpenSessionCandidate candidate, OpenSessionCandidate current)
    {
        var left = candidate.Session.StartTimeUtc ?? candidate.Session.StartTime;
        var right = current.Session.StartTimeUtc ?? current.Session.StartTime;
        return left > right || left == right && candidate.Session.Id > current.Session.Id;
    }

    public async Task<int> CountPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var maintenanceLease = _maintenanceBarrier is null
            ? null
            : await _maintenanceBarrier.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        var count = 0;
        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            await using var db = _runtimeFactory.Open(monthKey);
            count += await db.SessionIndexIntents.CountAsync(x => x.AppliedAt == null, cancellationToken).ConfigureAwait(false);
        }
        return count;
    }

    private async Task<IntentOutcome> ApplyAsync(SessionIndexIntent intent, CancellationToken cancellationToken)
    {
        var current = await _activeSessions.FindByPalletAsync(intent.PalletCode, cancellationToken)
            .ConfigureAwait(false);

        if (intent.Operation == 2)
        {
            return await ApplyReplacementAsync(intent, current, cancellationToken).ConfigureAwait(false);
        }

        if (intent.Operation == 1)
        {
            // 移除：索引已被更新的流水/月库接管（不单独依赖 SerialNo 判定身份）→ 作废。
            if (current is null
                || !string.Equals(current.MonthKey, intent.MonthKey, StringComparison.Ordinal)
                || !string.Equals(current.SerialNo, intent.SerialNo, StringComparison.Ordinal))
            {
                return IntentOutcome.Voided;
            }

            await _activeSessions.RemoveByPalletAsync(intent.PalletCode, cancellationToken).ConfigureAwait(false);
            return IntentOutcome.Applied;
        }

        // 更新：索引已被更新的流水/月库接管 → 作废，绝不能用旧事件覆盖新事件。
        if (current is not null
            && (!string.Equals(current.MonthKey, intent.MonthKey, StringComparison.Ordinal)
                || !string.Equals(current.SerialNo, intent.SerialNo, StringComparison.Ordinal)))
        {
            return IntentOutcome.Voided;
        }

        // 月库已被保留任务整月删除 → 会话与记录一起没了，索引本就不该再指过去。
        if (!_runtimeFactory.Exists(intent.MonthKey))
        {
            return IntentOutcome.Voided;
        }

        // 载荷解析必须捕获 JsonException：坏载荷不是"过期"（作废会永久丢掉这次补偿），
        // 也不是让整轮对账崩掉的理由 —— 暂缓并留诊断，由人核查后人工处理。
        ActiveSessionIndex? payload;
        try
        {
            payload = JsonSerializer.Deserialize<ActiveSessionIndex>(intent.PayloadJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "在制索引意图 {IntentId}（流水 {Serial}）载荷 JSON 损坏，已暂缓不重试作废；请人工核查 PayloadJson",
                intent.Id, intent.SerialNo);
            return IntentOutcome.Deferred;
        }

        if (payload is null || string.IsNullOrWhiteSpace(payload.PalletCode))
        {
            // 载荷自身损坏不是"过期"：作废会永久丢掉这次补偿，暂缓并留诊断，由人来查。
            _logger.LogWarning(
                "在制索引意图 {IntentId}（流水 {Serial}）载荷无法解析，已暂缓不重试作废；请人工核查 PayloadJson",
                intent.Id, intent.SerialNo);
            return IntentOutcome.Deferred;
        }

        await using var db = _runtimeFactory.Open(intent.MonthKey);
        var session = await FindSessionAsync(db, intent, payload, cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            // 按 Id 与流水号都定位不到会话：这个托盘的会话在月库里确实不存在了，
            // 索引本就不该再指过去 → 作废（与"会话已关闭"同性质）。
            return IntentOutcome.Voided;
        }

        if (session.Status == SessionStatus.Closed || session.EndTime is not null)
        {
            // 会话已关闭（末站意图已先行应用）→ 索引本就该移除，Upsert 作废。
            return IntentOutcome.Voided;
        }

        if (current?.LastActivityAt > payload.LastActivityAt)
        {
            return IntentOutcome.Voided;
        }

        payload.SessionId = session.Id;
        await _activeSessions.UpsertAsync(payload, cancellationToken).ConfigureAwait(false);
        return IntentOutcome.Applied;
    }

    private async Task<IntentOutcome> ApplyReplacementAsync(
        SessionIndexIntent intent,
        ActiveSessionIndex? current,
        CancellationToken cancellationToken)
    {
        SessionIndexReplacementPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<SessionIndexReplacementPayload>(intent.PayloadJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "替换索引意图 {IntentId}（流水 {Serial}）载荷 JSON 损坏，已暂缓", intent.Id, intent.SerialNo);
            return IntentOutcome.Deferred;
        }

        if (payload?.ActiveSession is null || string.IsNullOrWhiteSpace(payload.ActiveSession.PalletCode))
        {
            _logger.LogWarning("替换索引意图 {IntentId}（流水 {Serial}）载荷无法解析，已暂缓", intent.Id, intent.SerialNo);
            return IntentOutcome.Deferred;
        }

        // 新事件已提交但尚未切索引，或已被另一个更新的流水接管：旧事件意图不得覆盖新索引。
        if (current is not null
            && current.SerialNo != intent.SerialNo
            && current.SerialNo != payload.OldSerialNo)
        {
            return IntentOutcome.Voided;
        }

        try
        {
            if (_runtimeFactory.Exists(payload.OldMonthKey) && payload.OldSessionId > 0)
            {
                await using var oldDb = _runtimeFactory.Open(payload.OldMonthKey);
                var oldSession = await oldDb.PalletSessions.FindAsync([payload.OldSessionId], cancellationToken)
                    .ConfigureAwait(false);
                if (oldSession is not null
                    && (string.IsNullOrWhiteSpace(payload.OldSerialNo)
                        || string.Equals(oldSession.SerialNo, payload.OldSerialNo, StringComparison.Ordinal)))
                {
                    if (PalletSessionStateMachine.MarkAbnormal(
                            oldSession,
                            DateTime.Now,
                            PalletSessionCloseReasons.SupersededByNextPallet))
                    {
                        await oldDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "替换索引意图 {IntentId} 标记旧会话异常失败，保留待重试", intent.Id);
            return IntentOutcome.Deferred;
        }

        if (!_runtimeFactory.Exists(intent.MonthKey))
        {
            return IntentOutcome.Voided;
        }

        await using var newDb = _runtimeFactory.Open(intent.MonthKey);
        var newSession = await FindSessionAsync(newDb, intent, payload.ActiveSession, cancellationToken)
            .ConfigureAwait(false);
        if (newSession is null || newSession.Status == SessionStatus.Closed || newSession.EndTime is not null)
        {
            return IntentOutcome.Voided;
        }

        if (current?.SerialNo == intent.SerialNo)
        {
            return IntentOutcome.Applied;
        }

        payload.ActiveSession.SessionId = newSession.Id;
        await _activeSessions.UpsertAsync(payload.ActiveSession, cancellationToken).ConfigureAwait(false);
        return IntentOutcome.Applied;
    }

    /// <summary>
    /// 定位会话：优先按载荷里的 SessionId；历史意图（载荷生成于 SessionId 填充修复前）可能是 0
    /// 或指向已被重建的同 Id 会话 —— 流水号在月库有唯一索引，按它反查才是可靠的会话身份。
    /// </summary>
    private static async Task<PalletSession?> FindSessionAsync(
        RuntimeDbContext db,
        SessionIndexIntent intent,
        ActiveSessionIndex payload,
        CancellationToken cancellationToken)
    {
        if (payload.SessionId != 0)
        {
            var byId = await db.PalletSessions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == payload.SessionId, cancellationToken)
                .ConfigureAwait(false);
            if (byId is not null && byId.SerialNo == intent.SerialNo)
            {
                return byId;
            }
        }

        // Id 查不到、或查到但流水号对不上（自增 Id 被新会话复用）→ 按流水号反查。
        return await db.PalletSessions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.SerialNo == intent.SerialNo, cancellationToken)
            .ConfigureAwait(false);
    }
}
