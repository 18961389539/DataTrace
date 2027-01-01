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
    public async Task<CollectCommitReceipt> CommitRecordAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
    {
        request.Record.ConfigurationRevisionId ??= request.ConfigurationRevisionId;
        var generatedIdentitySnapshot = CaptureRequestIdentity(request);
        var writtenFiles = new List<string>();
        var databaseCommitted = false;
        var dbAttemptWatch = new System.Diagnostics.Stopwatch();
        try
        {
            var curveSw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var curve in request.Curves)
            {
                var written = await _curves.WriteAsync(
                    request.Record.TriggerTime,
                    request.Record.SerialNo,
                    request.Record.StationId,
                    curve.Record.PositionIndex,
                    curve.Record.CurveCode,
                    curve.Payload,
                    cancellationToken).ConfigureAwait(false);
                curve.Record.RelativePath = written.RelativePath;
                curve.Record.FileSize = written.FileSize;
                curve.Record.Crc32 = written.Crc32;
                writtenFiles.Add(written.RelativePath);
            }

            PersistenceMetrics.RecordCurveWrite(curveSw.Elapsed.TotalMilliseconds, request.Curves.Count);

            dbAttemptWatch.Restart();
            await using var db = _factory.Open(request.MonthKey);
            var beginWatch = System.Diagnostics.Stopwatch.StartNew();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            beginWatch.Stop();
            PersistenceMetrics.RecordLockWaitObserved("runtime.save.begin", beginWatch.Elapsed.TotalMilliseconds);
            var txSw = System.Diagnostics.Stopwatch.StartNew();

            // 统一事件唯一性检查：同一事件（PLC 重复触发、进程重启、spool 补传、并发线程）
            // 在落库前先判重；数据库唯一索引作为最后一道防线。
            var duplicateRecordId = await FindDuplicateRecordIdAsync(db, request.Record, cancellationToken)
                .ConfigureAwait(false);
            if (duplicateRecordId is not null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                await DeleteWrittenCurvesAsync(writtenFiles).ConfigureAwait(false);
                RestoreRequestIdentity(request, generatedIdentitySnapshot);
                request.Record.Id = duplicateRecordId.Value;
                return await BuildDuplicateReceiptAsync(db, request.MonthKey, duplicateRecordId.Value, cancellationToken)
                    .ConfigureAwait(false);
            }

            request.Record.PalletSession = null;
            PalletSession? upsertTarget = null;
            if (request.UpsertSession is not null)
            {
                if (request.UpsertSession.Id == 0)
                {
                    request.Record.PalletSession = request.UpsertSession;
                    upsertTarget = request.UpsertSession;
                }
                else
                {
                    var existing = await db.PalletSessions.FindAsync([request.UpsertSession.Id], cancellationToken)
                        .ConfigureAwait(false);
                    if (existing is not null)
                    {
                        upsertTarget = existing;
                        if (existing.Status != request.UpsertSession.Status)
                        {
                            if (request.UpsertSession.Status == SessionStatus.Closed)
                            {
                                PalletSessionStateMachine.CompleteLastStation(
                                    existing,
                                    request.UpsertSession.EndTime ?? _clock.GetUtcNow().UtcDateTime,
                                    closeReason: PalletSessionCloseReasons.LastStationCompleted);
                            }
                            else if (request.UpsertSession.Status == SessionStatus.Abnormal)
                            {
                                PalletSessionStateMachine.MarkAbnormal(
                                    existing,
                                    request.UpsertSession.EndTime ?? _clock.GetUtcNow().UtcDateTime,
                                    PalletSessionCloseReasons.ProcessAbnormal);
                            }
                        }

                        existing.EndTime = request.UpsertSession.EndTime ?? existing.EndTime;
                        existing.EndTimeUtc ??= request.UpsertSession.EndTimeUtc;
                        existing.StartTimeUtc ??= request.UpsertSession.StartTimeUtc;
                        if (string.IsNullOrWhiteSpace(existing.BusinessTimeZoneId))
                        {
                            existing.BusinessTimeZoneId = request.UpsertSession.BusinessTimeZoneId;
                            existing.ShiftCode = request.UpsertSession.ShiftCode;
                            existing.UtcOffsetMinutes ??= request.UpsertSession.UtcOffsetMinutes;
                            existing.DstAdjustmentMinutes ??= request.UpsertSession.DstAdjustmentMinutes;
                        }

                        existing.Judgement = request.UpsertSession.Judgement;
                        existing.RecipeSnapshot ??= request.UpsertSession.RecipeSnapshot;
                        existing.WorkOrderId ??= request.UpsertSession.WorkOrderId;
                        existing.WorkOrderCodeSnapshot ??= request.UpsertSession.WorkOrderCodeSnapshot;
                        existing.WorkOrderModelSnapshot ??= request.UpsertSession.WorkOrderModelSnapshot;
                        existing.WorkOrderRecipeCodeSnapshot ??= request.UpsertSession.WorkOrderRecipeCodeSnapshot;
                        existing.WorkOrderBoundAt ??= request.UpsertSession.WorkOrderBoundAt;
                    }

                    request.Record.PalletSessionId = request.UpsertSession.Id;
                }
            }

            // 会话级事件身份/触发值/确认值/设备目标指纹与记录同事务落库：
            // 断电后恢复屏障据此还原会话，而不是只看托盘码或时间。
            if (request.SessionTrace is { } sessionTrace)
            {
                var traceTarget = upsertTarget;
                if (traceTarget is null && sessionTrace.SessionId > 0)
                {
                    traceTarget = await db.PalletSessions.FindAsync([sessionTrace.SessionId], cancellationToken)
                        .ConfigureAwait(false);
                }

                if (traceTarget is not null)
                {
                    ApplySessionTrace(traceTarget, sessionTrace);
                }

                if (string.IsNullOrWhiteSpace(request.Record.EventIdentity))
                {
                    request.Record.EventIdentity = sessionTrace.EventIdentity;
                }
            }

            // 工单快照以首站会话为准：后续站/补传请求即使未重复携带，也从会话补齐同一组值。
            if (request.Record.WorkOrderId is null && request.UpsertSession is { WorkOrderId: not null } bound)
            {
                request.Record.WorkOrderId = bound.WorkOrderId;
                request.Record.WorkOrderCodeSnapshot = bound.WorkOrderCodeSnapshot;
                request.Record.WorkOrderModelSnapshot = bound.WorkOrderModelSnapshot;
                request.Record.WorkOrderRecipeCodeSnapshot = bound.WorkOrderRecipeCodeSnapshot;
                request.Record.WorkOrderBoundAt = bound.WorkOrderBoundAt;
            }

            request.Record.Curves = request.Curves.Select(c => c.Record).ToList();
            // 特征行随曲线记录级联写入，与曲线文件同属一次采集的产物。
            foreach (var write in request.Curves)
            {
                if (write.Features.Count > 0)
                {
                    write.Record.Features = write.Features.ToList();
                }
            }

            db.CollectRecords.Add(request.Record);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            // 在制索引更新意图与业务数据同事务落库：commit 之后、config.db 索引更新之前
            // 硬退出（断电/杀进程）不会走任何 catch，索引会永久错位。有了这条意图，
            // 重启后的对账器能重放这次索引更新，窗口收敛为"索引晚一点追上"。
            // 放在首次 SaveChanges 之后：新会话（首站）的 PalletSessionId 要等它生成；
            // ActiveSession.SessionId 也要在这里填上 —— 它原本要到提交后的 UpdateActiveSessionAsync
            // 才赋值，序列化进载荷的就会是 0，重放时查不到会话、意图被误作废。
            SessionIndexIntent? indexIntent = null;
            if (request.RemoveActiveSession || request.ActiveSession is not null)
            {
                if (request.ActiveSession is not null)
                {
                    request.ActiveSession.SessionId = request.Record.PalletSessionId;
                }

                indexIntent = new SessionIndexIntent
                {
                    PalletCode = request.Record.PalletCode,
                    SerialNo = request.Record.SerialNo,
                    MonthKey = request.MonthKey,
                    Operation = request.SessionReplacement is not null ? 2 : request.RemoveActiveSession ? 1 : 0,
                    PayloadJson = request.ActiveSession is null
                        ? ""
                        : request.SessionReplacement is { } replacement
                            ? JsonSerializer.Serialize(
                                new SessionIndexReplacementPayload(
                                    replacement.OldMonthKey,
                                    replacement.OldSessionId,
                                    replacement.OldSerialNo,
                                    request.ActiveSession),
                                IndexIntentJsonOptions)
                            : JsonSerializer.Serialize(request.ActiveSession, IndexIntentJsonOptions),
                    CreatedAt = _clock.GetUtcNow().UtcDateTime
                };
                db.SessionIndexIntents.Add(indexIntent);
            }

            // 提交即登记"待回写确认"（与业务数据同事务）：回写发生在落库之后，
            // 留证晚于提交的话，提交后到留证前的硬退出会让同一件被重新采集 ——
            // 首站把旧会话标异常、新建流水，其他站新增重复记录。登记后回写成功销账
            // （StationCollectPipeline.finally）；协议没有事件号时，后续会转持久人工核对，
            // 不会自动把旧结果重写到可能已变化的触发事件。
            if (request.RequiresWriteBack)
            {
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
                    ManualReviewRequired = request.RequiresManualReviewOnPersistence,
                    ManualReviewRequiredAt = request.RequiresManualReviewOnPersistence ? _clock.GetUtcNow().UtcDateTime : null,
                    ManualReviewReason = request.RequiresManualReviewOnPersistence
                        ? "月库与本地缓存曾同时不可用；设备事件身份未经确认，等待现场人工核对"
                        : null
                });
            }

            if (request.MesOutbox is not null)
            {
                request.MesOutbox.PalletSessionId = request.Record.PalletSessionId;
                // 幂等由稳定 EventId + 唯一索引保证：同一事件重放已在入口被 CollectRecords 判重拦截；
                // 不同的业务事件复用 EventId 属于调用错误，必须抛唯一约束并回滚整笔事务。
                db.MesOutboxIntents.Add(request.MesOutbox);
            }

            if (request.CloseSession && request.Record.PalletSessionId != 0)
            {
                var session = await db.PalletSessions.FindAsync([request.Record.PalletSessionId], cancellationToken)
                    .ConfigureAwait(false);
                if (session is not null)
                {
                    // 末站正常结束：状态机明确写入 Closed + CloseReason + 采集结束时间。
                    // 已正常结束的会话重复进入是幂等空操作，不会被误判为无效。
                    PalletSessionStateMachine.CompleteLastStation(
                        session,
                        request.Record.CompleteTime,
                        ackValue: request.SessionTrace?.AckValue ?? request.Record.ResultCode,
                        confirmedAt: null,
                        eventIdentity: request.SessionTrace?.EventIdentity,
                        closeReason: PalletSessionCloseReasons.LastStationCompleted);
                    if (request.SessionTrace is { } closeTrace)
                    {
                        ApplySessionTrace(session, closeTrace);
                    }

                    session.EndTime = request.Record.CompleteTime;
                    session.EndTimeUtc ??= request.Record.CompleteTimeUtc;
                    if (string.IsNullOrWhiteSpace(session.BusinessTimeZoneId))
                    {
                        session.BusinessTimeZoneId = request.Record.BusinessTimeZoneId;
                        session.ShiftCode = request.Record.ShiftCode;
                        session.UtcOffsetMinutes ??= request.Record.UtcOffsetMinutes;
                        session.DstAdjustmentMinutes ??= request.Record.DstAdjustmentMinutes;
                    }

                    var records = await db.CollectRecords.AsNoTracking()
                        .Where(record => record.PalletSessionId == session.Id)
                        .OrderBy(record => record.TriggerTime)
                        .ThenBy(record => record.Id)
                        .Select(record => new
                        {
                            record.Id,
                            record.Judgement,
                            record.StationCode,
                            record.TriggerTime,
                            record.ResultCode,
                            record.ErrorMessage
                        })
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                    var recordIds = records.Select(record => record.Id).ToList();
                    var products = await db.ProductRecords.AsNoTracking()
                        .Where(product => recordIds.Contains(product.CollectRecordId))
                        .OrderBy(product => product.CollectRecordId)
                        .ThenBy(product => product.PositionIndex)
                        .ToListAsync(cancellationToken)
                        .ConfigureAwait(false);
                    session.Judgement = CombinePieceJudgements(products, records.Select(record => record.Judgement).ToList());

                    // 判定是"任一站 NG 即 NG"，光有这个判定，事后只知道废了、不知道从哪一站开始废。
                    // 首因钉在最前面那条 NG 记录上：先按触发时刻，再按 Id 定先后。
                    var firstNg = records.FirstOrDefault(record => record.Judgement == Judgement.Ng);
                    if (firstNg is null)
                    {
                        session.FirstNgStationCode = null;
                        session.FirstNgAt = null;
                        session.FirstNgResultCode = null;
                        session.FirstNgReason = null;
                    }
                    else
                    {
                        var reasons = await db.ProductRecords.AsNoTracking()
                            .Where(product => product.CollectRecordId == firstNg.Id
                                              && product.Judgement == Judgement.Ng
                                              && product.NgReason != null
                                              && product.NgReason != "")
                            .OrderBy(product => product.PositionIndex)
                            .Select(product => product.NgReason!)
                            .ToListAsync(cancellationToken)
                            .ConfigureAwait(false);
                        session.FirstNgStationCode = firstNg.StationCode;
                        session.FirstNgAt = firstNg.TriggerTime;
                        session.FirstNgResultCode = firstNg.ResultCode;
                        session.FirstNgReason = ComposeFirstNgReason(firstNg.ErrorMessage, reasons);
                    }
                }
            }

            // 合并提交（性能审查 P2）：意图、留证、MES、会话收尾都只依赖首次 SaveChanges
            // 生成的 Id（Record.Id / PalletSessionId），同事务里合成一次批量写入 ——
            // 最坏情况（末站 + 意图 + 留证 + MES）从 4 次往返降到 2 次。
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            InvalidateQueryCountCache();
            PersistenceMetrics.RecordDbCommit(txSw.Elapsed.TotalMilliseconds);
            databaseCommitted = true;
            if (_consistencyTracker is not null)
            {
                try
                {
                    var archivePaths = string.IsNullOrWhiteSpace(request.Record.ArchivePath)
                        ? Array.Empty<string>()
                        : new[] { request.Record.ArchivePath };
                    await _consistencyTracker.MarkCommittedAsync(writtenFiles, archivePaths, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // 一致性清单是审计/修复辅助，提交后更新失败不能把已提交记录报成失败。
                }
            }

            return new CollectCommitReceipt(indexIntent?.Id);
        }
        catch (Exception ex)
        {
            if (databaseCommitted)
            {
                throw;
            }

            // 并发写入竞争唯一索引：按同一事件的已入库记录幂等收尾，不把重复写报成存储故障。
            if (IsCollectRecordDuplicateViolation(ex))
            {
                var existingId = await TryFindExistingRecordIdAsync(request, CancellationToken.None).ConfigureAwait(false);
                await DeleteWrittenCurvesAsync(writtenFiles).ConfigureAwait(false);
                RestoreRequestIdentity(request, generatedIdentitySnapshot);
                if (existingId is { } id)
                {
                    request.Record.Id = id;
                    try
                    {
                        await using var duplicateDb = _factory.Open(request.MonthKey);
                        return await BuildDuplicateReceiptAsync(duplicateDb, request.MonthKey, id, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        return new CollectCommitReceipt(Duplicate: true, ExistingRecordId: id, ExistingMonthKey: request.MonthKey);
                    }
                }

                return new CollectCommitReceipt(Duplicate: true, ExistingRecordId: existingId);
            }

            SqliteResilience.RecordBusyFailure("runtime.save", ex, dbAttemptWatch.Elapsed.TotalMilliseconds);

            // EF populates SQLite/DB-generated identities after the first SaveChanges even though
            // the surrounding transaction may still roll back. The request is serialized to spool
            // by the caller, so restore only pre-commit failures to the exact caller-visible IDs.
            RestoreRequestIdentity(request, generatedIdentitySnapshot);

            // 曲线文件必须由写它的那个存储来删：只有它知道自己的根目录。
            // 以前这里自己拼 cwd + "data/curves"，Windows 服务的工作目录是 System32，
            // 而且 DataRoot 也可能指到别处，两种情况下回滚都静默失效、留下孤儿文件。
            // 删的必须是 WriteAsync 返回的路径：它撞名会让开一格，因此只会删掉本次写的那个文件，
            // 不会连带删掉之前记录在同名路径上的波形。
            await DeleteWrittenCurvesAsync(writtenFiles).ConfigureAwait(false);

            throw;
        }
    }

    /// <summary>
    /// 按统一事件唯一性模型查重：事件身份、设备事件号、站点+托盘+触发时刻、托盘+站点+流水号。
    /// 仅对带事件身份的新记录启用复合键判重，兼容历史无事件身份数据。
    /// </summary>
    private static async Task<long?> FindDuplicateRecordIdAsync(
        RuntimeDbContext db,
        CollectRecord record,
        CancellationToken cancellationToken)
    {
        var hasIdentity = !string.IsNullOrWhiteSpace(record.EventIdentity);
        if (hasIdentity)
        {
            var byIdentity = await db.CollectRecords.AsNoTracking()
                .Where(x => x.EventIdentity == record.EventIdentity)
                .OrderBy(x => x.Id)
                .Select(x => (long?)x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (byIdentity is not null)
            {
                return byIdentity;
            }

            var byTrigger = await db.CollectRecords.AsNoTracking()
                .Where(x => x.EventIdentity != null
                            && x.StationId == record.StationId
                            && x.PalletCode == record.PalletCode
                            && x.TriggerTime == record.TriggerTime)
                .OrderBy(x => x.Id)
                .Select(x => (long?)x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (byTrigger is not null)
            {
                return byTrigger;
            }

            var bySerial = await db.CollectRecords.AsNoTracking()
                .Where(x => x.EventIdentity != null
                            && x.PalletCode == record.PalletCode
                            && x.StationId == record.StationId
                            && x.SerialNo == record.SerialNo)
                .OrderBy(x => x.Id)
                .Select(x => (long?)x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (bySerial is not null)
            {
                return bySerial;
            }
        }

        if (record.DeviceEventId is { } deviceEventId)
        {
            var byDeviceEventQuery = db.CollectRecords.AsNoTracking()
                .Where(x => x.StationId == record.StationId && x.DeviceEventId == deviceEventId);
            byDeviceEventQuery = record.DeviceBatch is not null
                ? byDeviceEventQuery.Where(x =>
                    x.SiteId == record.SiteId
                    && x.DeviceId == record.DeviceId
                    && x.DeviceBatch == record.DeviceBatch)
                : byDeviceEventQuery.Where(x => x.DeviceBatch == null);
            var byDeviceEvent = await byDeviceEventQuery
                .OrderBy(x => x.Id)
                .Select(x => (long?)x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (byDeviceEvent is not null)
            {
                return byDeviceEvent;
            }
        }

        return null;
    }

    private static async Task<CollectCommitReceipt> BuildDuplicateReceiptAsync(
        RuntimeDbContext db,
        string monthKey,
        long existingRecordId,
        CancellationToken cancellationToken)
    {
        var existing = await db.CollectRecords.AsNoTracking()
            .Include(x => x.TagValues)
            .Include(x => x.Products)
            .FirstOrDefaultAsync(x => x.Id == existingRecordId, cancellationToken)
            .ConfigureAwait(false);
        var pending = await db.PendingWriteBacks.AsNoTracking()
            .Where(x => x.CollectRecordId == existingRecordId)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var confirmed = pending is null || pending.ConfirmedAt is not null;
        var status = pending is null
            ? "已确认/无待确认"
            : pending.ManualReviewRequired
                ? "人工核对"
                : pending.ConfirmedAt is not null ? "已确认" : "待确认";
        return new CollectCommitReceipt(
            Duplicate: true,
            ExistingRecordId: existingRecordId,
            ExistingMonthKey: monthKey,
            ExistingSerialNo: existing?.SerialNo,
            ExistingResultCode: existing?.ResultCode,
            ExistingJudgement: existing?.Judgement,
            ExistingConfirmed: confirmed,
            ExistingConfirmationStatus: status,
            ExistingRecord: existing);
    }

    private async Task<long?> TryFindExistingRecordIdAsync(CollectSaveRequest request, CancellationToken cancellationToken)
    {
        try
        {
            if (!_factory.Exists(request.MonthKey))
            {
                return null;
            }

            await using var db = _factory.Open(request.MonthKey);
            return await FindDuplicateRecordIdAsync(db, request.Record, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsCollectRecordDuplicateViolation(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException { SqliteErrorCode: 19 } sqlite
                && (sqlite.Message.Contains("CollectRecords", StringComparison.OrdinalIgnoreCase)
                    || sqlite.Message.Contains("IX_CollectRecords_", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task DeleteWrittenCurvesAsync(IReadOnlyList<string> writtenFiles)
    {
        foreach (var relative in writtenFiles)
        {
            try
            {
                await _curves.DeleteFileAsync(relative, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 孤儿文件由清理任务处理
            }
        }
    }
}
