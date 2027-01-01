using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.Time;
using DataTrace.Domain.ValueObjects;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

// 按职责拆成 partial 多文件：写入本文件，查询见 RuntimeStore.Queries.cs，
// 报表/统计见 RuntimeStore.Analytics.cs，按月保留见 RuntimeStore.Retention.cs。
public sealed partial class RuntimeStore : IRuntimeStore, ICollectStagedWriter
{
    public async Task CompleteSessionIndexAsync(CollectSaveRequest request, CollectCommitReceipt receipt, CancellationToken cancellationToken = default)
    {
        if (receipt.Duplicate)
        {
            // 重复事件未写入新记录：绝不能拿本次重算的会话/流水去覆盖原在制索引。
            return;
        }

        try
        {
            await UpdateActiveSessionAsync(request, replay: false, cancellationToken).ConfigureAwait(false);
            // 索引更新成功，意图完成使命。删除失败无害：重放时会按相同条件判定为已完成/作废。
            if (receipt.IndexIntentId is { } intentId)
            {
                await DeleteIndexIntentAsync(request.MonthKey, intentId, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new PostCommitStateUpdateException(ex);
        }
    }

    public async Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
    {
        var receipt = await CommitRecordAsync(request, cancellationToken).ConfigureAwait(false);
        await CompleteSessionIndexAsync(request, receipt, cancellationToken).ConfigureAwait(false);
    }

    private static RequestIdentitySnapshot CaptureRequestIdentity(CollectSaveRequest request)
    {
        var record = request.Record;
        var products = record.Products.Select(x => new EntityIdentity(x.Id, x.CollectRecordId)).ToArray();
        var tags = record.TagValues.Select(x => new EntityIdentity(x.Id, x.CollectRecordId)).ToArray();
        var curves = request.Curves.Select(x => new CurveIdentity(
            x.Record.Id,
            x.Record.CollectRecordId,
            x.Record.Features.ToArray(),
            x.Features.ToArray(),
            x.Features.Select(f => new FeatureIdentity(f.Id, f.CurveRecordId)).ToArray())).ToArray();
        return new RequestIdentitySnapshot(
            record.Id, record.PalletSessionId, record.PalletSession,
            request.UpsertSession?.Id,
            products, record.Products.ToArray(),
            tags, record.TagValues.ToArray(),
            curves,
            request.MesOutbox?.Id,
            request.MesOutbox?.PalletSessionId,
            request.ActiveSession?.SessionId,
            record.Curves.ToArray());
    }

    private static void RestoreRequestIdentity(CollectSaveRequest request, RequestIdentitySnapshot snapshot)
    {
        var record = request.Record;
        record.Id = snapshot.RecordId;
        record.PalletSessionId = snapshot.RecordPalletSessionId;
        record.PalletSession = snapshot.RecordPalletSession;
        if (request.UpsertSession is not null && snapshot.UpsertSessionId is { } sessionId)
            request.UpsertSession.Id = sessionId;
        for (var i = 0; i < snapshot.Products.Length; i++)
        {
            record.Products.ElementAt(i).Id = snapshot.Products[i].Id;
            record.Products.ElementAt(i).CollectRecordId = snapshot.Products[i].ForeignKey;
        }
        for (var i = 0; i < snapshot.Tags.Length; i++)
        {
            record.TagValues.ElementAt(i).Id = snapshot.Tags[i].Id;
            record.TagValues.ElementAt(i).CollectRecordId = snapshot.Tags[i].ForeignKey;
        }
        for (var i = 0; i < snapshot.Curves.Length; i++)
        {
            var curve = request.Curves[i].Record;
            curve.Id = snapshot.Curves[i].Id;
            curve.CollectRecordId = snapshot.Curves[i].ForeignKey;
            curve.Features = snapshot.Curves[i].OriginalFeatures.ToList();
            for (var j = 0; j < snapshot.Curves[i].FeatureEntities.Length; j++)
            {
                snapshot.Curves[i].FeatureEntities[j].Id = snapshot.Curves[i].FeatureIdentities[j].Id;
                snapshot.Curves[i].FeatureEntities[j].CurveRecordId = snapshot.Curves[i].FeatureIdentities[j].ForeignKey;
            }
        }
        record.Products = snapshot.OriginalProducts.ToList();
        record.TagValues = snapshot.OriginalTags.ToList();
        record.Curves = snapshot.OriginalRecordCurves.ToList();
        if (request.MesOutbox is not null)
        {
            request.MesOutbox.Id = snapshot.MesOutboxId ?? request.MesOutbox.Id;
            request.MesOutbox.PalletSessionId = snapshot.MesOutboxSessionId ?? request.MesOutbox.PalletSessionId;
        }
        if (request.ActiveSession is not null && snapshot.ActiveSessionId is { } activeId)
            request.ActiveSession.SessionId = activeId;
    }

    private sealed record EntityIdentity(long Id, long ForeignKey);
    private sealed record FeatureIdentity(long Id, long ForeignKey);
    private sealed record CurveIdentity(long Id, long ForeignKey, CurveFeature[] OriginalFeatures,
        CurveFeature[] FeatureEntities, FeatureIdentity[] FeatureIdentities);
    private sealed record RequestIdentitySnapshot(
        long RecordId,
        long RecordPalletSessionId,
        PalletSession? RecordPalletSession,
        long? UpsertSessionId,
        EntityIdentity[] Products,
        ProductRecord[] OriginalProducts,
        EntityIdentity[] Tags,
        TagValue[] OriginalTags,
        CurveIdentity[] Curves,
        long? MesOutboxId,
        long? MesOutboxSessionId,
        long? ActiveSessionId,
        CurveRecord[] OriginalRecordCurves);

    public async Task RepairPostCommitStateAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
    {
        await RepairEventRecordsAsync(request, cancellationToken).ConfigureAwait(false);
        await UpdateActiveSessionAsync(request, replay: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 补传按事件维度核对原记录、MES 意图与待设备确认留证：月库记录已存在时，
    /// 缺失的 MES 出站意图与待确认留证按原请求补齐，保证修复结果完整再删缓存。
    /// </summary>
    private async Task RepairEventRecordsAsync(CollectSaveRequest request, CancellationToken cancellationToken)
    {
        if (request.MesOutbox is null && !request.RequiresWriteBack)
        {
            return;
        }

        await using var db = _factory.Open(request.MonthKey);
        var changed = false;
        if (request.MesOutbox is { } mes && !string.IsNullOrWhiteSpace(mes.EventId))
        {
            var exists = await db.MesOutboxIntents.AsNoTracking()
                .AnyAsync(x => x.EventId == mes.EventId, cancellationToken).ConfigureAwait(false);
            if (!exists)
            {
                mes.PalletSessionId = request.Record.PalletSessionId;
                if (mes.Id > 0)
                {
                    // 原意图 Id 只在本月库内自增；若该 Id 已被别的记录占用，按新意图写入。
                    var idTaken = await db.MesOutboxIntents.AsNoTracking()
                        .AnyAsync(x => x.Id == mes.Id, cancellationToken).ConfigureAwait(false);
                    if (idTaken)
                    {
                        mes.Id = 0;
                    }
                }

                db.MesOutboxIntents.Add(mes);
                changed = true;
            }
        }

        if (request.RequiresWriteBack && request.Record.Id > 0)
        {
            var pendingExists = await db.PendingWriteBacks.AsNoTracking()
                .AnyAsync(x => x.CollectRecordId == request.Record.Id, cancellationToken).ConfigureAwait(false);
            if (!pendingExists)
            {
                var manual = request.RequiresManualReviewOnPersistence;
                db.PendingWriteBacks.Add(new PendingWriteBack
                {
                    CollectRecordId = request.Record.Id,
                    PalletCode = request.Record.PalletCode,
                    SerialNo = request.Record.SerialNo,
                    StationId = request.Record.StationId,
                    StationCode = request.Record.StationCode,
                    MonthKey = request.MonthKey,
                    PalletSessionId = request.Record.PalletSessionId,
                    ResultCode = request.Record.ResultCode,
                    PlcConnectionId = request.ConfirmationPlcConnectionId,
                    TriggerAddress = request.ConfirmationTriggerAddress,
                    TriggerValue = request.ConfirmationTriggerValue,
                    ConnectionFingerprint = request.ConfirmationConnectionFingerprint,
                    DeviceEventId = request.ConfirmationDeviceEventId,
                    EventIdAddress = request.ConfirmationEventIdAddress,
                    ConfirmationRequestAddress = request.ConfirmationRequestAddress,
                    ConfirmationAckAddress = request.ConfirmationAckAddress,
                    CreatedAt = _clock.GetUtcNow().UtcDateTime,
                    Attempts = 0,
                    NextAttemptAt = _clock.GetUtcNow().UtcDateTime,
                    ManualReviewRequired = manual,
                    ManualReviewRequiredAt = manual ? _clock.GetUtcNow().UtcDateTime : null,
                    ManualReviewReason = manual ? "月库与本地缓存曾同时不可用；设备事件身份未经确认，等待现场人工核对" : null
                });
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>索引更新成功后删除已完成的意图；重放对账见 <c>SessionIndexRelay</c>。</summary>
    private async Task DeleteIndexIntentAsync(string monthKey, long intentId, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = _factory.Open(monthKey);
            var intent = await db.SessionIndexIntents.FirstOrDefaultAsync(x => x.Id == intentId, cancellationToken)
                .ConfigureAwait(false);
            if (intent is not null)
            {
                db.SessionIndexIntents.Remove(intent);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 意图删不掉只会让对账器多做一次幂等重放，不影响业务正确性，不值得让本次保存报错。
        }
    }

    private async Task UpdateActiveSessionAsync(CollectSaveRequest request, bool replay, CancellationToken cancellationToken)
    {
        if (!request.RemoveActiveSession && request.ActiveSession is null)
        {
            return;
        }

        if (request.SessionReplacement is { } replacement)
        {
            await ApplySessionReplacementAsync(request, replacement, replay, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (replay)
        {
            var current = await _activeSessions.FindByPalletAsync(request.Record.PalletCode, cancellationToken).ConfigureAwait(false);
            if (current is not null && current.SerialNo != request.Record.SerialNo)
            {
                return;
            }

            if (request.RemoveActiveSession && current is null)
            {
                return;
            }

            if (!request.RemoveActiveSession)
            {
                await using var db = _factory.Open(request.MonthKey);
                var session = await db.PalletSessions.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == request.Record.PalletSessionId, cancellationToken).ConfigureAwait(false);
                if (session is null || session.Status == SessionStatus.Closed || session.EndTime is not null
                    || current?.LastActivityAt > request.ActiveSession!.LastActivityAt)
                {
                    return;
                }
            }
        }

        if (request.RemoveActiveSession)
        {
            await _activeSessions.RemoveByPalletAsync(request.Record.PalletCode, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            request.ActiveSession!.SessionId = request.Record.PalletSessionId;
            await _activeSessions.UpsertAsync(request.ActiveSession, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 首站替换旧会话：先在新记录已提交后把旧月库的旧会话标异常（幂等），再切新在制索引。
    /// 旧索引在新记录提交前始终保留，崩溃后由同事务的替换意图重放继续收敛。
    /// </summary>
    private async Task ApplySessionReplacementAsync(
        CollectSaveRequest request,
        SessionReplacement replacement,
        bool replay,
        CancellationToken cancellationToken)
    {
        if (request.ActiveSession is null)
        {
            return;
        }

        if (replay)
        {
            var current = await _activeSessions.FindByPalletAsync(request.Record.PalletCode, cancellationToken).ConfigureAwait(false);
            if (current is not null
                && current.SerialNo != request.Record.SerialNo
                && current.SerialNo != replacement.OldSerialNo)
            {
                return;
            }
        }

        if (_factory.Exists(replacement.OldMonthKey))
        {
            await using var oldDb = _factory.Open(replacement.OldMonthKey);
            var oldSession = await oldDb.PalletSessions.FindAsync([replacement.OldSessionId], cancellationToken)
                .ConfigureAwait(false);
            if (oldSession is not null
                && (string.IsNullOrWhiteSpace(replacement.OldSerialNo)
                    || string.Equals(oldSession.SerialNo, replacement.OldSerialNo, StringComparison.Ordinal)))
            {
                if (PalletSessionStateMachine.MarkAbnormal(
                        oldSession,
                        _clock.GetUtcNow().UtcDateTime,
                        PalletSessionCloseReasons.SupersededByNextPallet))
                {
                    await oldDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await using var db = _factory.Open(request.MonthKey);
        var newSession = await db.PalletSessions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == request.Record.PalletSessionId, cancellationToken)
            .ConfigureAwait(false);
        if (newSession is null || newSession.Status == SessionStatus.Closed || newSession.EndTime is not null)
        {
            return;
        }

        request.ActiveSession.SessionId = request.Record.PalletSessionId;
        await _activeSessions.UpsertAsync(request.ActiveSession, cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkSessionAbnormalAsync(string monthKey, long sessionId, DateTime endTime, CancellationToken cancellationToken = default)
    {
        if (!_factory.Exists(monthKey))
        {
            return;
        }

        await using var db = _factory.Open(monthKey);
        var session = await db.PalletSessions.FindAsync([sessionId], cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        // 正常完成是终态：迟到/重复的异常标记不再把正常末站会话降级为异常，也不抛状态机异常。
        if (PalletSessionStateMachine.MarkAbnormal(session, endTime, PalletSessionCloseReasons.SupersededByNextPallet))
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RecordSessionConfirmationAsync(
        string monthKey,
        long sessionId,
        short ackValue,
        DateTime confirmedAt,
        CancellationToken cancellationToken = default)
    {
        if (!_factory.Exists(monthKey) || sessionId <= 0)
        {
            return;
        }

        await using var db = _factory.Open(monthKey);
        var session = await db.PalletSessions.FindAsync([sessionId], cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        if (PalletSessionStateMachine.RecordConfirmation(session, ackValue, confirmedAt))
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ApplySessionTrace(PalletSession session, SessionEventTrace trace)
    {
        if (PalletSessionStateMachine.IsCompletedNormally(session)
            && session.EventIdentity is not null
            && session.EndTime is not null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(trace.PalletIdentity))
        {
            session.PalletIdentity ??= trace.PalletIdentity;
        }

        if (!string.IsNullOrWhiteSpace(trace.EventIdentity))
        {
            session.EventIdentity = trace.EventIdentity;
        }

        session.TriggerValue = trace.TriggerValue;
        if (trace.AckValue is { } ack)
        {
            session.AckValue = ack;
        }

        if (!string.IsNullOrWhiteSpace(trace.DeviceTargetFingerprint))
        {
            session.DeviceTargetFingerprint = trace.DeviceTargetFingerprint;
        }

        if (session.StartTime == default || (trace.StartedAt != default && trace.StartedAt < session.StartTime))
        {
            session.StartTime = trace.StartedAt;
        }
    }

    private static Judgement CombineSessionJudgements(IReadOnlyCollection<Judgement> judgements)
    {
        if (judgements.Count == 0 || judgements.All(judgement => judgement == Judgement.None))
        {
            return Judgement.None;
        }

        return judgements.Any(judgement => judgement == Judgement.Ng)
            ? Judgement.Ng
            : Judgement.Ok;
    }

    /// <summary>按件汇总：某件 NG 只标记该件；仍有良品在位时会话保持 OK，全部 NG 才记会话 NG。</summary>
    private static Judgement CombinePieceJudgements(
        IReadOnlyList<ProductRecord> products,
        IReadOnlyCollection<Judgement> recordJudgements)
    {
        if (products.Count == 0)
        {
            return CombineSessionJudgements(recordJudgements);
        }

        var latest = products
            .Where(product => product.Occupied && product.Judgement != Judgement.None)
            .GroupBy(product => product.PositionIndex)
            .Select(group => group.Last().Judgement)
            .ToList();
        if (latest.Count == 0)
        {
            return CombineSessionJudgements(recordJudgements);
        }

        if (latest.Any(judgement => judgement == Judgement.Ok))
        {
            return Judgement.Ok;
        }

        return latest.Any(judgement => judgement == Judgement.Ng) ? Judgement.Ng : Judgement.None;
    }

    /// <summary>
    /// 首因说明：先记采集/流程错误（跳站、校验失败都在这里），再接各不良品位的判定原因，
    /// 去重后拼成一句。不去重的话，一件上多个同样的不良原因会原样重复好几遍。
    /// 不做截断：这是判定时刻的审计事实，显示端要省略是显示端的事。
    /// </summary>
    private static string? ComposeFirstNgReason(string? errorMessage, IReadOnlyList<string> productReasons)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            parts.Add(errorMessage.Trim());
        }

        foreach (var reason in productReasons)
        {
            var text = reason.Trim();
            if (text.Length > 0 && !parts.Contains(text))
            {
                parts.Add(text);
            }
        }

        return parts.Count == 0 ? null : string.Join("；", parts);
    }
}
