using System.Net;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// 任务 14：MES 出站队列、结构化回执、异步回查/回调、目标版本锁定与工单/班次对账验收矩阵。
/// </summary>
public sealed class MesReceiptAndReconciliationTests
{
    [Fact]
    public async Task Structured_200_success_and_business_failure_split_booked_and_rejected()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.Structured);
        var okId = await AddPendingAsync(ctx, "SN-OK", "P-OK");
        var failId = await AddPendingAsync(ctx, "SN-FAIL", "P-FAIL");
        var handler = new ScriptedHandler((request, body) =>
        {
            if (body.Contains("SN-OK", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, """{"success":true,"code":"0","receiptNo":"R-OK","message":"ok"}""");
            }

            return Json(HttpStatusCode.OK, """{"success":false,"code":"E100","receiptNo":"R-FAIL","message":"配方不匹配","retryable":false}""");
        });

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, okId) == MesOutboxStatus.Booked && ReadStatus(ctx, failId) == MesOutboxStatus.BusinessRejected);

        var ok = ReadItem(ctx, okId);
        Assert.Equal(MesOutboxStatus.Booked, ok.Status);
        Assert.Equal("R-OK", ok.CustomerReceiptNo);
        Assert.Equal("0", ok.BusinessCode);
        Assert.Null(ok.LastError);
        Assert.NotNull(ok.FinalizedAt);

        var fail = ReadItem(ctx, failId);
        Assert.Equal(MesOutboxStatus.BusinessRejected, fail.Status);
        Assert.Equal("R-FAIL", fail.CustomerReceiptNo);
        Assert.Equal("E100", fail.BusinessCode);
        Assert.Contains("配方不匹配", fail.LastError);

        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetMesOutboxStatusAsync();
        Assert.Equal(1, snapshot.BookedCount);
        Assert.Equal(1, snapshot.BusinessRejectedCount);
        Assert.Equal(0, snapshot.SentCount);
    }

    [Fact]
    public async Task Structured_202_accepted_completes_by_callback_and_escalates_overdue()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.Structured, acceptedTimeoutMinutes: 30);
        var acceptedId = await AddPendingAsync(ctx, "SN-202", "P-202");
        var overdueId = await AddPendingAsync(ctx, "SN-OVERDUE", "P-OVERDUE");
        var handler = new ScriptedHandler((_, body) => Json(
            HttpStatusCode.Accepted,
            body.Contains("SN-OVERDUE", StringComparison.Ordinal)
                ? """{"success":false,"code":"PENDING","receiptNo":"R-OVERDUE","message":"处理中"}"""
                : """{"success":false,"code":"PENDING","receiptNo":"R-202","message":"已受理"}"""));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, acceptedId) == MesOutboxStatus.Accepted && ReadStatus(ctx, overdueId) == MesOutboxStatus.Accepted);

        var accepted = ReadItem(ctx, acceptedId);
        Assert.Equal("R-202", accepted.CustomerReceiptNo);
        Assert.NotNull(accepted.AcceptedAt);
        Assert.Null(accepted.NextAttemptAt);

        // 逾期口径：把受理时间改到超过时限，快照先报逾期，再由处理器转人工核对。
        await using (var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync())
        {
            var row = await db.MesOutbox.SingleAsync(x => x.Id == overdueId);
            row.AcceptedAt = DateTime.Now.AddMinutes(-90);
            await db.SaveChangesAsync();
        }

        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var before = await repo.GetMesOutboxStatusAsync();
        Assert.Equal(1, before.AcceptedOverdueCount);

        var queue = ctx.Provider.GetRequiredService<IMesOutboxQueue>();
        Assert.True(await queue.ApplyReceiptCallbackAsync(new MesOutboxReceiptCallback(
            IdempotencyKey: "event-SN-202",
            ReceiptNo: "R-202",
            Success: true,
            BusinessCode: "0",
            StatusCode: 200)));
        Assert.Equal(MesOutboxStatus.Booked, ReadStatus(ctx, acceptedId));

        // 不匹配的回执号不能确认完成，转人工核对。
        var mismatchId = await AddPendingAsync(ctx, "SN-MISMATCH", "P-MISMATCH");
        await using (var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync())
        {
            var row = await db.MesOutbox.SingleAsync(x => x.Id == mismatchId);
            row.Status = MesOutboxStatus.Accepted;
            row.CustomerReceiptNo = "R-ORIGINAL";
            row.AcceptedAt = DateTime.Now;
            await db.SaveChangesAsync();
        }

        Assert.True(await queue.ApplyReceiptCallbackAsync(new MesOutboxReceiptCallback(
            IdempotencyKey: "event-SN-MISMATCH",
            ReceiptNo: "R-OTHER",
            Success: true)));
        var mismatch = ReadItem(ctx, mismatchId);
        Assert.Equal(MesOutboxStatus.ManualReview, mismatch.Status);
        Assert.Contains("不一致", mismatch.LastError);

        // 逾期受理消息由处理器转人工核对。
        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, overdueId) == MesOutboxStatus.ManualReview);
        Assert.Contains("逾期", ReadItem(ctx, overdueId).LastError);
    }

    [Fact]
    public async Task Structured_202_is_completed_by_status_query_endpoint()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.Structured,
            queryEndpoint: "http://mes.local/status/{idempotencyKey}");
        var id = await AddPendingAsync(ctx, "SN-QUERY", "P-QUERY");
        var queryCount = 0;
        var handler = new ScriptedHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return Json(HttpStatusCode.Accepted, """{"success":false,"code":"ACCEPTED","receiptNo":"R-QUERY","message":"已受理"}""");
            }

            queryCount++;
            return queryCount == 1
                ? Json(HttpStatusCode.Accepted, """{"success":false,"code":"PENDING","receiptNo":"R-QUERY","message":"处理中"}""")
                : Json(HttpStatusCode.OK, """{"success":true,"code":"0","receiptNo":"R-QUERY","message":"已入账"}""");
        });
        var http = new ScriptedClientFactory(handler);

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, id) == MesOutboxStatus.Accepted);
        Assert.Equal(MesOutboxStatus.Accepted, ReadStatus(ctx, id));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, id) == MesOutboxStatus.Booked);

        var item = ReadItem(ctx, id);
        Assert.Equal(MesOutboxStatus.Booked, item.Status);
        Assert.Equal("R-QUERY", item.CustomerReceiptNo);
        Assert.Contains(handler.Requests, x => x.Method == HttpMethod.Get
                                               && x.Uri!.ToString().Contains("event-SN-QUERY", StringComparison.Ordinal)
                                               && x.IdempotencyKey == "event-SN-QUERY");
    }

    [Fact]
    public async Task Structured_409_requires_proof_of_same_event_or_manual_review()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.Structured);
        var dupId = await AddPendingAsync(ctx, "SN-DUP", "P-DUP");
        var conflictId = await AddPendingAsync(ctx, "SN-CONFLICT", "P-CONFLICT");
        var handler = new ScriptedHandler((_, body) => body.Contains("SN-DUP", StringComparison.Ordinal)
            ? Json(HttpStatusCode.Conflict, """{"success":false,"code":"DUP","receiptNo":"R-DUP","message":"重复提交","idempotencyKey":"event-SN-DUP"}""")
            : Json(HttpStatusCode.Conflict, """{"success":false,"code":"CONFLICT","message":"业务键冲突"}"""));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, dupId) == MesOutboxStatus.Booked && ReadStatus(ctx, conflictId) == MesOutboxStatus.ManualReview);

        var dup = ReadItem(ctx, dupId);
        Assert.Equal(MesOutboxStatus.Booked, dup.Status);
        Assert.Equal("R-DUP", dup.CustomerReceiptNo);

        var conflict = ReadItem(ctx, conflictId);
        Assert.Equal(MesOutboxStatus.ManualReview, conflict.Status);
        Assert.Contains("无法证明同一事件", conflict.LastError);
    }

    [Fact]
    public async Task Retry_429_5xx_timeout_reuses_idempotency_key_and_dead_letters_after_limit()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.Structured);
        var retryId = await AddPendingAsync(ctx, "SN-RETRY", "P-RETRY");
        var deadId = await AddPendingAsync(ctx, "SN-DEAD", "P-DEAD", attempts: 11);
        var lostId = await AddPendingAsync(ctx, "SN-LOST", "P-LOST");
        var lostAttempts = 0;
        var customerBookedKeys = new Dictionary<string, int>(StringComparer.Ordinal);
        var handler = new ScriptedHandler((_, body) =>
        {
            if (body.Contains("SN-RETRY", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            }

            if (body.Contains("SN-DEAD", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            // 客户已写入但响应丢失：第一次超时，第二次按同一幂等键重试只计一件。
            lostAttempts++;
            if (lostAttempts == 1)
            {
                throw new TaskCanceledException("MES response lost after write");
            }

            customerBookedKeys["event-SN-LOST"] = 1;
            return Json(HttpStatusCode.OK, """{"success":true,"code":"0","receiptNo":"R-LOST","message":"已入账"}""");
        });
        var http = new ScriptedClientFactory(handler);

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, retryId) == MesOutboxStatus.RetryWaiting
                  && ReadStatus(ctx, deadId) == MesOutboxStatus.DeadLetter
                  && ReadStatus(ctx, lostId) == MesOutboxStatus.RetryWaiting);

        var retry = ReadItem(ctx, retryId);
        Assert.Equal(429, retry.LastResponseStatusCode);
        Assert.Equal(retry.LastAttemptAt!.Value.AddSeconds(2), retry.NextAttemptAt);

        var dead = ReadItem(ctx, deadId);
        Assert.Equal(MesOutboxStatus.DeadLetter, dead.Status);
        Assert.NotNull(dead.DeadLetteredAt);

        // 放行退避窗口后重试：幂等键不变，最终入账，客户只计一件。
        await using (var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync())
        {
            var row = await db.MesOutbox.SingleAsync(x => x.Id == lostId);
            row.NextAttemptAt = DateTime.Now.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, lostId) == MesOutboxStatus.Booked);

        Assert.Equal(MesOutboxStatus.Booked, ReadStatus(ctx, lostId));
        Assert.Equal(1, customerBookedKeys["event-SN-LOST"]);
        var lostRequests = handler.Requests.Where(x => x.Body.Contains("SN-LOST", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lostRequests.Count);
        Assert.All(lostRequests, x => Assert.Equal("event-SN-LOST", x.IdempotencyKey));
    }

    [Fact]
    public async Task Legacy_mode_keeps_2xx_as_sent_even_with_business_failure_body()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.LegacyHttp2xx);
        var id = await AddPendingAsync(ctx, "SN-LEGACY", "P-LEGACY");
        var handler = new ScriptedHandler((_, _) =>
            Json(HttpStatusCode.OK, """{"success":false,"code":"E100","message":"rejected"}"""));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, id) == MesOutboxStatus.Sent);

        Assert.Equal(MesOutboxStatus.Sent, ReadStatus(ctx, id));
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await repo.GetMesOutboxStatusAsync();
        Assert.Equal(1, snapshot.SentCount);
        Assert.Equal(0, snapshot.BusinessRejectedCount);
    }

    [Fact]
    public async Task Enqueue_locks_target_version_schema_and_endpoint_for_existing_messages()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/old", MesReceiptMode.Structured);
        var runtime = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        await using (var db = runtime.Open("202610"))
        {
            db.MesOutboxIntents.Add(new MesOutboxIntent
            {
                EventId = "event-old",
                MonthKey = "202610",
                PalletSessionId = 11,
                SerialNo = "SN-OLD",
                PalletCode = "P-OLD",
                CreatedAt = DateTime.Now.AddMinutes(-2),
                PayloadJson = "{}"
            });
            await db.SaveChangesAsync();
        }

        var relay = ctx.Provider.GetRequiredService<IMesOutboxRelay>();
        Assert.Equal(1, await relay.RelayPendingAsync(10));
        var oldRow = await ReadSingleAsync(ctx, "event-old");
        Assert.NotNull(oldRow.TargetConfigVersion);
        Assert.Equal(MesContractVersions.DataSchemaVersion, oldRow.MessageSchemaVersion);
        Assert.Equal(MesContractVersions.InterfaceVersion, oldRow.InterfaceVersion);
        Assert.Equal("http://mes.local/old", oldRow.TargetEndpoint);

        // 切换目标到新地址后，存量消息仍发往旧地址；新入队消息锁定新地址与新配置版本。
        await EnableMesAsync(ctx, "http://mes.local/new", MesReceiptMode.Structured);
        await using (var db = runtime.Open("202610"))
        {
            db.MesOutboxIntents.Add(new MesOutboxIntent
            {
                EventId = "event-new",
                MonthKey = "202610",
                PalletSessionId = 12,
                SerialNo = "SN-NEW",
                PalletCode = "P-NEW",
                CreatedAt = DateTime.Now.AddMinutes(-1),
                PayloadJson = "{}"
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, await relay.RelayPendingAsync(10));
        var newRow = await ReadSingleAsync(ctx, "event-new");
        Assert.Equal("http://mes.local/new", newRow.TargetEndpoint);
        Assert.True(newRow.TargetConfigVersion >= oldRow.TargetConfigVersion);

        var handler = new ScriptedHandler((_, _) =>
            Json(HttpStatusCode.OK, """{"success":true,"code":"0","receiptNo":"R-VER","message":"ok"}"""));
        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, oldRow.Id) == MesOutboxStatus.Booked && ReadStatus(ctx, newRow.Id) == MesOutboxStatus.Booked);

        Assert.Contains(handler.Requests, x => x.Body.Contains("SN-OLD", StringComparison.Ordinal)
                                               && x.Uri!.ToString() == "http://mes.local/old");
        Assert.Contains(handler.Requests, x => x.Body.Contains("SN-NEW", StringComparison.Ordinal)
                                               && x.Uri!.ToString() == "http://mes.local/new");
    }

    [Fact]
    public async Task Reconciliation_groups_by_work_order_and_shift_with_product_detail_and_resend_audit()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var runtime = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        var day = new DateTime(2026, 10, 12, 10, 0, 0);
        await using (var db = runtime.Open("202610"))
        {
            var sessions = new[]
            {
                NewSession("SN-R1", "P-R1", "WO-1", day),
                NewSession("SN-R2", "P-R2", "WO-1", day.AddMinutes(5)),
                NewSession("SN-R3", "P-R3", "WO-1", day.AddMinutes(10)),
                NewSession("SN-R4", "P-R4", "WO-1", day.AddMinutes(15)),
                NewSession("SN-R5", "P-R5", "WO-1", day.AddMinutes(20))
            };
            db.PalletSessions.AddRange(sessions);
            await db.SaveChangesAsync();

            foreach (var session in sessions)
            {
                db.CollectRecords.Add(new CollectRecord
                {
                    SerialNo = session.SerialNo,
                    PalletCode = session.PalletCode,
                    PalletSessionId = session.Id,
                    StationId = 17,
                    StationCode = "ST017",
                    TriggerTime = session.StartTime.AddSeconds(5),
                    CompleteTime = session.StartTime.AddSeconds(6),
                    DurationMs = 1000,
                    ResultCode = ResultCodes.Success,
                    Judgement = Judgement.Ok
                });
            }

            await db.SaveChangesAsync();
        }

        await using (var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync())
        {
            await using var runtimeDb = runtime.Open("202610");
            var sessions = await runtimeDb.PalletSessions.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
            AddOutbox(db, "SN-R1", "P-R1", sessions[0].Id, MesOutboxStatus.Sent);
            AddOutbox(db, "SN-R2", "P-R2", sessions[1].Id, MesOutboxStatus.BusinessRejected, "配方不匹配");
            AddOutbox(db, "SN-R3", "P-R3", sessions[2].Id, MesOutboxStatus.DeadLetter, "超过重试上限");
            AddOutbox(db, "SN-R5", "P-R5", sessions[4].Id, MesOutboxStatus.Accepted, "等待回调");
            await db.SaveChangesAsync();
        }

        var service = ctx.Scope.ServiceProvider.GetRequiredService<IMesReconciliationService>();
        var report = await service.BuildAsync(new MesReconciliationFilter(WorkOrderCode: "WO-1"));
        var summary = Assert.Single(report.Summary, x => x.WorkOrderCode == "WO-1");
        Assert.Equal(5, summary.LocalOutput);
        Assert.Equal(5, summary.ShouldUpload);
        Assert.Equal(1, summary.Booked);
        Assert.Equal(2, summary.PendingConfirm);
        Assert.Equal(1, summary.Rejected);
        Assert.Equal(1, summary.DeadLetter);

        Assert.Equal(4, report.Differences.Count);
        var noOutbox = Assert.Single(report.Differences, x => x.Kind == MesReconciliationDifferenceKind.LocalWithoutOutbox);
        Assert.Equal("SN-R4", noOutbox.SerialNo);
        Assert.Equal("202610", noOutbox.MonthKey);
        Assert.NotNull(noOutbox.RecordId);
        var rejected = Assert.Single(report.Differences, x => x.Kind == MesReconciliationDifferenceKind.BusinessRejected);
        Assert.Equal("SN-R2", rejected.SerialNo);
        Assert.Contains("配方不匹配", rejected.LastError);
        Assert.True(rejected.CanResend);

        var queue = ctx.Provider.GetRequiredService<IMesOutboxQueue>();
        Assert.True(await queue.ResendAsync(rejected.OutboxId!.Value, "operator-1", "客户确认可重发"));
        var resent = await ReadSingleAsync(ctx, "event-SN-R2");
        Assert.Equal(MesOutboxStatus.Pending, resent.Status);
        Assert.Equal("event-SN-R2", resent.IdempotencyKey);
        Assert.Equal("operator-1", resent.ResolvedBy);
        Assert.Equal("客户确认可重发", resent.ResolveReason);

        var reportAfter = await service.BuildAsync(new MesReconciliationFilter(WorkOrderCode: "WO-1"));
        var pending = Assert.Single(reportAfter.Differences, x => x.SerialNo == "SN-R2");
        Assert.Equal(MesReconciliationDifferenceKind.PendingUpload, pending.Kind);
        Assert.Equal("operator-1", pending.ResendActor);
        Assert.Equal("客户确认可重发", pending.ResendReason);
    }

    [Fact]
    public async Task Legacy_backlog_keeps_legacy_receipt_mode_while_new_message_uses_structured_custom_mapping()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var settings = (await repo.GetSnapshotAsync()).Settings;
        settings.MesEnabled = true;
        settings.MesEndpoint = "http://mes.local/old-push";
        settings.MesReceiptMode = MesReceiptMode.LegacyHttp2xx;
        settings.MesTimeoutSeconds = 12;
        settings.MesAcceptedTimeoutMinutes = 40;
        settings.MesQueryEndpoint = null;
        await repo.SaveSettingsAsync(settings);

        var runtime = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        await AddIntentAsync(runtime, "event-old-msg", "SN-OLD-LEGACY", "P-OLD", DateTime.Now.AddMinutes(-2));
        var relay = ctx.Provider.GetRequiredService<IMesOutboxRelay>();
        Assert.Equal(1, await relay.RelayPendingAsync(10));
        var oldRow = await ReadSingleAsync(ctx, "event-old-msg");
        var oldSnapshot = MesInterfaceConfigSnapshot.TryParse(oldRow.InterfaceConfigSnapshotJson);
        Assert.NotNull(oldSnapshot);
        Assert.Equal("http://mes.local/old-push", oldSnapshot!.Endpoint);
        Assert.Equal(MesReceiptMode.LegacyHttp2xx, oldSnapshot.ReceiptMode);
        Assert.Null(oldSnapshot.QueryEndpoint);
        Assert.Equal(12, oldSnapshot.TimeoutSeconds);
        Assert.Equal(40, oldSnapshot.AcceptedTimeoutMinutes);
        Assert.Equal(SystemDefaults.MesOutboxMaxAttempts, oldSnapshot.MaxAttempts);
        Assert.Equal(SystemDefaults.MesOutboxMaxAgeHours, oldSnapshot.MaxMessageAgeHours);
        Assert.Equal(SystemDefaults.MesOutboxBackoffCapSeconds, oldSnapshot.BackoffCapSeconds);
        Assert.Equal(MesContractVersions.InterfaceVersion, oldSnapshot.InterfaceVersion);
        Assert.Equal(MesContractVersions.DataSchemaVersion, oldSnapshot.MessageSchemaVersion);
        Assert.Equal("success", oldSnapshot.ReceiptMapping.SuccessField);

        // 客户切换 MES：地址、模式、映射、成功值、回查地址、超时全部变化。
        var changed = (await repo.GetSnapshotAsync()).Settings;
        changed.MesEndpoint = "http://mes.local/new-push";
        changed.MesReceiptMode = MesReceiptMode.Structured;
        changed.MesTimeoutSeconds = 5;
        changed.MesAcceptedTimeoutMinutes = 3;
        changed.MesSuccessField = "ok";
        changed.MesBusinessCodeField = "result";
        changed.MesReceiptNoField = "receiptNo";
        changed.MesErrorMessageField = "msg";
        changed.MesRetryableField = "retry";
        changed.MesSuccessValues = "OK,0";
        changed.MesAcceptedValues = "QUEUED";
        changed.MesQueryEndpoint = "http://mes.local/new-query";
        await repo.SaveSettingsAsync(changed);

        await AddIntentAsync(runtime, "event-new-msg", "SN-NEW-STRUCTURED", "P-NEW", DateTime.Now.AddMinutes(-1));
        Assert.Equal(1, await relay.RelayPendingAsync(10));
        var newRow = await ReadSingleAsync(ctx, "event-new-msg");
        var newSnapshot = MesInterfaceConfigSnapshot.TryParse(newRow.InterfaceConfigSnapshotJson);
        Assert.NotNull(newSnapshot);
        Assert.Equal("http://mes.local/new-push", newSnapshot!.Endpoint);
        Assert.Equal(MesReceiptMode.Structured, newSnapshot.ReceiptMode);
        Assert.Equal("ok", newSnapshot.ReceiptMapping.SuccessField);
        Assert.Equal("OK,0", newSnapshot.ReceiptMapping.SuccessValues);
        Assert.Equal("http://mes.local/new-query", newSnapshot.QueryEndpoint);
        Assert.Equal(5, newSnapshot.TimeoutSeconds);
        Assert.Equal(3, newSnapshot.AcceptedTimeoutMinutes);
        Assert.True(newRow.TargetConfigVersion > oldRow.TargetConfigVersion);

        var handler = new ScriptedHandler((request, body) =>
        {
            if (request.RequestUri!.ToString().StartsWith("http://mes.local/old-push", StringComparison.Ordinal))
            {
                // 按旧协议 HTTP 2xx 即成功；若误用新结构化映射，ok=NO/result=E42 会被判业务失败。
                return Json(HttpStatusCode.OK, """{"ok":"NO","result":"E42","receiptNo":"R-OLD","msg":"legacy body","retry":false}""");
            }

            if (request.RequestUri!.ToString().StartsWith("http://mes.local/new-push", StringComparison.Ordinal))
            {
                // 只有新配置的自定义映射才能把 ok=OK/result=0 判为成功。
                return Json(HttpStatusCode.OK, """{"ok":"OK","result":"0","receiptNo":"R-NEW","msg":"ok"}""");
            }

            return Json(HttpStatusCode.NotFound, "{}");
        });

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, oldRow.Id) == MesOutboxStatus.Sent
                  && ReadStatus(ctx, newRow.Id) == MesOutboxStatus.Booked);

        var oldAfter = ReadItem(ctx, oldRow.Id);
        Assert.Equal(MesOutboxStatus.Sent, oldAfter.Status);
        Assert.Null(oldAfter.LastError);
        var newAfter = ReadItem(ctx, newRow.Id);
        Assert.Equal(MesOutboxStatus.Booked, newAfter.Status);
        Assert.Equal("R-NEW", newAfter.CustomerReceiptNo);
        Assert.Equal("http://mes.local/old-push", oldRow.TargetEndpoint);
        Assert.Equal("http://mes.local/new-push", newRow.TargetEndpoint);
        Assert.Contains(handler.Requests, x => x.Uri!.ToString().StartsWith("http://mes.local/old-push", StringComparison.Ordinal)
                                               && x.Body.Contains("SN-OLD-LEGACY", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, x => x.Uri!.ToString().StartsWith("http://mes.local/new-push", StringComparison.Ordinal)
                                               && x.Body.Contains("SN-NEW-STRUCTURED", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Structured_accepted_backlog_keeps_bound_query_endpoint_mapping_and_timeout_after_switch_to_legacy()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var settings = (await repo.GetSnapshotAsync()).Settings;
        settings.MesEnabled = true;
        settings.MesEndpoint = "http://mes.local/old-push";
        settings.MesReceiptMode = MesReceiptMode.Structured;
        settings.MesTimeoutSeconds = 12;
        settings.MesAcceptedTimeoutMinutes = 45;
        settings.MesQueryEndpoint = "http://mes.local/old-query";
        settings.MesSuccessField = "success";
        settings.MesBusinessCodeField = "code";
        settings.MesSuccessValues = "true,0";
        settings.MesAcceptedValues = "202,ACCEPTED,PENDING,PROCESSING";
        await repo.SaveSettingsAsync(settings);

        var runtime = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        await AddIntentAsync(runtime, "event-acc-final", "SN-ACC-FINAL", "P-ACC-1", DateTime.Now.AddMinutes(-10));
        await AddIntentAsync(runtime, "event-acc-timeout", "SN-ACC-TIMEOUT", "P-ACC-2", DateTime.Now.AddMinutes(-9));
        var relay = ctx.Provider.GetRequiredService<IMesOutboxRelay>();
        Assert.Equal(2, await relay.RelayPendingAsync(10));
        var finalRow = await ReadSingleAsync(ctx, "event-acc-final");
        var timeoutRow = await ReadSingleAsync(ctx, "event-acc-timeout");
        Assert.NotNull(finalRow.InterfaceConfigSnapshotJson);
        Assert.NotNull(timeoutRow.InterfaceConfigSnapshotJson);

        // 模拟两条历史消息已在旧结构化协议下拿到 202 受理。
        await SetAcceptedAsync(ctx, finalRow.Id, "R-ACC-FINAL", DateTime.Now.AddMinutes(-5));
        await SetAcceptedAsync(ctx, timeoutRow.Id, "R-ACC-TIMEOUT", DateTime.Now.AddMinutes(-5));

        // 切换到完全不兼容的新系统：旧普通模式、新地址、新回查地址、已受理超时缩短到 1 分钟。
        var changed = (await repo.GetSnapshotAsync()).Settings;
        changed.MesEndpoint = "http://mes.local/new-legacy";
        changed.MesReceiptMode = MesReceiptMode.LegacyHttp2xx;
        changed.MesTimeoutSeconds = 4;
        changed.MesAcceptedTimeoutMinutes = 1;
        changed.MesQueryEndpoint = "http://mes.local/new-query";
        changed.MesSuccessField = "ok";
        changed.MesBusinessCodeField = "result";
        changed.MesSuccessValues = "OK";
        await repo.SaveSettingsAsync(changed);

        var handler = new ScriptedHandler((request, _) =>
        {
            var uri = request.RequestUri!.ToString();
            if (request.Method == HttpMethod.Get
                && uri.StartsWith("http://mes.local/old-query", StringComparison.Ordinal))
            {
                return uri.Contains("event-acc-final", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, """{"success":true,"code":"0","receiptNo":"R-ACC-FINAL","message":"done"}""")
                    : Json(HttpStatusCode.Accepted, """{"success":false,"code":"PENDING","receiptNo":"R-ACC-TIMEOUT","message":"processing"}""");
            }

            return Json(HttpStatusCode.InternalServerError, "{}");
        });

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, finalRow.Id) == MesOutboxStatus.Booked);

        Assert.Contains(handler.Requests, x => x.Method == HttpMethod.Get
                                               && x.Uri!.ToString().StartsWith("http://mes.local/old-query", StringComparison.Ordinal)
                                               && x.Uri.ToString().Contains("event-acc-final", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, x => x.Uri!.ToString().StartsWith("http://mes.local/new-", StringComparison.Ordinal));
        Assert.Equal(MesOutboxStatus.Accepted, ReadStatus(ctx, timeoutRow.Id));

        // 旧消息的已受理超时是 45 分钟：受理 5 分钟的旧消息不应因当前配置改成 1 分钟而被误判逾期。
        var statusWhileFresh = await repo.GetMesOutboxStatusAsync();
        Assert.Equal(0, statusWhileFresh.AcceptedOverdueCount);

        await using (var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync())
        {
            var row = await db.MesOutbox.SingleAsync(x => x.Id == timeoutRow.Id);
            row.AcceptedAt = DateTime.Now.AddMinutes(-50);
            await db.SaveChangesAsync();
        }

        var statusOverdue = await repo.GetMesOutboxStatusAsync();
        Assert.Equal(1, statusOverdue.AcceptedOverdueCount);
        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, timeoutRow.Id) == MesOutboxStatus.ManualReview);

        var escalated = ReadItem(ctx, timeoutRow.Id);
        Assert.Equal(MesOutboxStatus.ManualReview, escalated.Status);
        Assert.Contains("已受理逾期", escalated.LastError);
    }

    [Fact]
    public void Mes_interface_change_impact_reports_bound_and_unbound_backlog()
    {
        var before = new SystemSettings
        {
            MesEnabled = true,
            MesEndpoint = "http://mes.local/a",
            MesReceiptMode = MesReceiptMode.LegacyHttp2xx,
            MesTimeoutSeconds = 10,
            MesAcceptedTimeoutMinutes = 30
        };
        var after = before.Clone();
        after.MesEndpoint = "http://mes.local/b";
        after.MesReceiptMode = MesReceiptMode.Structured;
        after.MesSuccessField = "ok";
        after.MesSuccessValues = "OK";
        after.MesQueryEndpoint = "http://mes.local/query";
        after.MesTimeoutSeconds = 5;
        after.MesAcceptedTimeoutMinutes = 5;
        var status = new MesOutboxSnapshot
        {
            PendingCount = 2,
            RetryWaitingCount = 1,
            AcceptedCount = 2,
            UnboundBacklogCount = 1
        };

        var impact = MesInterfaceChangeImpact.Evaluate(before, after, status);

        Assert.True(impact.Changed);
        Assert.Equal(5, impact.OpenBacklogCount);
        Assert.Equal(4, impact.BoundBacklogCount);
        Assert.Equal(1, impact.UnboundBacklogCount);
        Assert.Contains("目标地址", impact.ChangedItems);
        Assert.Contains("回执解析模式", impact.ChangedItems);
        Assert.Contains("回执字段映射", impact.ChangedItems);
        Assert.Contains("成功/受理状态码集合", impact.ChangedItems);
        Assert.Contains("异步回查地址", impact.ChangedItems);
        Assert.Contains("请求超时", impact.ChangedItems);
        Assert.Contains("已受理超时", impact.ChangedItems);
        Assert.Contains("5 条未完成 MES 消息", impact.Summary);
        Assert.Contains("4 条已锁定", impact.Summary);
        Assert.Contains("1 条为旧版本消息", impact.Summary);

        var unchanged = MesInterfaceChangeImpact.Evaluate(before, before.Clone(), status);
        Assert.False(unchanged.Changed);
        Assert.Empty(unchanged.ChangedItems);
        Assert.Equal("", unchanged.Summary);
    }

    private static async Task AddIntentAsync(RuntimeDbFactory runtime, string eventId, string serial, string pallet, DateTime createdAt)
    {
        await using var db = runtime.Open("202610");
        db.MesOutboxIntents.Add(new MesOutboxIntent
        {
            EventId = eventId,
            MonthKey = "202610",
            PalletSessionId = 21,
            SerialNo = serial,
            PalletCode = pallet,
            CreatedAt = createdAt,
            PayloadJson = "{}"
        });
        await db.SaveChangesAsync();
    }

    private static async Task SetAcceptedAsync(InfrastructureContext ctx, long id, string receiptNo, DateTime acceptedAt)
    {
        await using var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync();
        var row = await db.MesOutbox.SingleAsync(x => x.Id == id);
        row.Status = MesOutboxStatus.Accepted;
        row.CustomerReceiptNo = receiptNo;
        row.AcceptedAt = acceptedAt;
        row.AttemptCount = 1;
        row.LastAttemptAt = acceptedAt.AddMinutes(-1);
        await db.SaveChangesAsync();
    }

    private static PalletSession NewSession(string serial, string pallet, string workOrder, DateTime start)
        => new()
        {
            SerialNo = serial,
            PalletCode = pallet,
            WorkOrderCodeSnapshot = workOrder,
            StartTime = start,
            EndTime = start.AddMinutes(2),
            Status = SessionStatus.Closed,
            ShiftCode = "Day"
        };

    private static void AddOutbox(ConfigDbContext db, string serial, string pallet, long sessionId, MesOutboxStatus status, string? error = null)
    {
        db.MesOutbox.Add(new MesOutboxItem
        {
            EventId = $"event-{serial}",
            IdempotencyKey = $"event-{serial}",
            MonthKey = "202610",
            PalletSessionId = sessionId,
            SerialNo = serial,
            PalletCode = pallet,
            PayloadJson = "{}",
            Status = status,
            CreatedAt = DateTime.Now.AddMinutes(-10),
            LastAttemptAt = DateTime.Now.AddMinutes(-9),
            LastError = error,
            FailureKind = error is null ? MesOutboxFailureKind.None : MesOutboxFailureKind.Rejected
        });
    }

    private static async Task EnableMesAsync(
        InfrastructureContext ctx,
        string endpoint,
        MesReceiptMode mode,
        int timeoutSeconds = 10,
        int acceptedTimeoutMinutes = 30,
        string? queryEndpoint = null)
    {
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var settings = (await repo.GetSnapshotAsync()).Settings;
        settings.MesEnabled = true;
        settings.MesEndpoint = endpoint;
        settings.MesTimeoutSeconds = timeoutSeconds;
        settings.MesReceiptMode = mode;
        settings.MesAcceptedTimeoutMinutes = acceptedTimeoutMinutes;
        settings.MesQueryEndpoint = queryEndpoint;
        await repo.SaveSettingsAsync(settings);
    }

    private static MesOutboxProcessor CreateMesProcessor(
        InfrastructureContext ctx,
        IHttpClientFactory http,
        MesOutboxProcessorOptions? options = null)
        => new(
            ctx.ScopeFactory,
            http,
            ctx.Provider.GetRequiredService<IMesOutboxRelay>(),
            ctx.Logger<MesOutboxProcessor>(),
            options);

    private static async Task<long> AddPendingAsync(
        InfrastructureContext ctx,
        string serialNo,
        string palletCode,
        int attempts = 0)
    {
        await using var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync();
        var item = new MesOutboxItem
        {
            MonthKey = RuntimeDbFactory.MonthKey(DateTime.Now),
            EventId = $"event-{serialNo}",
            IdempotencyKey = $"event-{serialNo}",
            PalletSessionId = 1,
            SerialNo = serialNo,
            PalletCode = palletCode,
            PayloadJson = "{\"ok\":true}",
            Status = MesOutboxStatus.Pending,
            AttemptCount = attempts,
            LastAttemptAt = attempts > 0 ? DateTime.Now.AddMinutes(-1) : null,
            CreatedAt = DateTime.Now
        };
        db.MesOutbox.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private static MesOutboxItem ReadItem(InfrastructureContext ctx, long id)
    {
        using var db = ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContext();
        return db.MesOutbox.AsNoTracking().Single(x => x.Id == id);
    }

    private static MesOutboxStatus ReadStatus(InfrastructureContext ctx, long id) => ReadItem(ctx, id).Status;

    private static async Task<MesOutboxItem> ReadSingleAsync(InfrastructureContext ctx, string eventId)
    {
        await using var db = await ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>().CreateDbContextAsync();
        return await db.MesOutbox.AsNoTracking().SingleAsync(x => x.EventId == eventId);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Delivery_and_status_query_enforce_streaming_body_limit_without_false_success()
    {
        const int limit = SystemDefaults.MesOutboxMaxResponseBytes;
        const int oneMiB = 1024 * 1024;

        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.Structured,
            queryEndpoint: "http://mes.local/status/{idempotencyKey}");

        var normalId = await AddPendingAsync(ctx, "SN-NORM", "P-NORM");
        var exactId = await AddPendingAsync(ctx, "SN-EXACT", "P-EXACT");
        var oversizeId = await AddPendingAsync(ctx, "SN-BIG-DELIVERY", "P-BIG-DELIVERY");
        var afterBigId = await AddPendingAsync(ctx, "SN-AFTER-BIG", "P-AFTER-BIG");
        var queryOversizeId = await AddPendingAsync(ctx, "SN-BIG-QUERY", "P-BIG-QUERY");
        var queryExactId = await AddPendingAsync(ctx, "SN-EXACT-QUERY", "P-EXACT-QUERY");

        var trackedStreams = new Dictionary<string, TrackingReadStream>(StringComparer.Ordinal);
        var handler = new ScriptedHandler((request, body) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                var uri = request.RequestUri?.ToString() ?? "";
                if (uri.Contains("SN-BIG-QUERY", StringComparison.Ordinal))
                {
                    var bigJson = BuildPaddedJsonSuccess("R-QBIG", oneMiB);
                    var content = new NoLengthStreamingContent(bigJson);
                    trackedStreams["query-oversize"] = content.Stream;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                }

                if (uri.Contains("SN-EXACT-QUERY", StringComparison.Ordinal))
                {
                    var exactJson = BuildPaddedJsonSuccess("R-QEXACT", limit);
                    Assert.Equal(limit, exactJson.Length);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new NoLengthStreamingContent(exactJson) };
                }
            }

            if (body.Contains("SN-EXACT\"", StringComparison.Ordinal))
            {
                var exactJson = BuildPaddedJsonSuccess("R-EXACT", limit);
                Assert.Equal(limit, exactJson.Length);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new NoLengthStreamingContent(exactJson) };
            }

            if (body.Contains("SN-BIG-DELIVERY", StringComparison.Ordinal))
            {
                var bigJson = BuildPaddedJsonSuccess("R-BIG", oneMiB);
                var content = new NoLengthStreamingContent(bigJson);
                trackedStreams["delivery-oversize"] = content.Stream;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            if (body.Contains("SN-BIG-QUERY", StringComparison.Ordinal)
                || body.Contains("SN-EXACT-QUERY", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.Accepted, """{"success":false,"code":"ACCEPTED","receiptNo":"R-WAIT","message":"已受理"}""");
            }

            return Json(HttpStatusCode.OK, """{"success":true,"code":"0","receiptNo":"R-NORM","message":"ok"}""");
        });

        // 1) 首轮投递：正常、恰好 64 KiB、无长度头 1 MiB 超限、后续正常消息、202 受理消息。
        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, normalId) == MesOutboxStatus.Booked
                  && ReadStatus(ctx, exactId) == MesOutboxStatus.Booked
                  && ReadStatus(ctx, oversizeId) == MesOutboxStatus.ManualReview
                  && ReadStatus(ctx, afterBigId) == MesOutboxStatus.Booked
                  && ReadStatus(ctx, queryOversizeId) != MesOutboxStatus.Pending
                  && ReadStatus(ctx, queryExactId) != MesOutboxStatus.Pending);

        Assert.Equal(MesOutboxStatus.Booked, ReadStatus(ctx, normalId));
        Assert.Equal("R-EXACT", ReadItem(ctx, exactId).CustomerReceiptNo);
        Assert.Equal(MesOutboxStatus.Booked, ReadStatus(ctx, afterBigId));

        var bigDelivery = ReadItem(ctx, oversizeId);
        Assert.Equal(MesOutboxStatus.ManualReview, bigDelivery.Status);
        Assert.Contains("回执过大", bigDelivery.LastError);
        Assert.Contains("需核对", bigDelivery.LastError);
        Assert.NotNull(bigDelivery.LastResponseSummary);
        Assert.True(bigDelivery.LastResponseSummary!.Length <= SystemDefaults.MesOutboxResponseSummaryLimit);
        Assert.True(trackedStreams["delivery-oversize"].TotalBytesRead <= limit + 1);
        Assert.Equal(limit + 1, trackedStreams["delivery-oversize"].TotalBytesRead);

        // 2) 回查路径：恰好 64 KiB 正常入账，无长度头 1 MiB 超限转人工核对且最多读取 limit + 1 字节。
        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler)),
            () => ReadStatus(ctx, queryExactId) == MesOutboxStatus.Booked
                  && ReadStatus(ctx, queryOversizeId) == MesOutboxStatus.ManualReview);

        Assert.Equal("R-QEXACT", ReadItem(ctx, queryExactId).CustomerReceiptNo);
        var bigQuery = ReadItem(ctx, queryOversizeId);
        Assert.Equal(MesOutboxStatus.ManualReview, bigQuery.Status);
        Assert.Contains("回执过大", bigQuery.LastError);
        Assert.Contains("需核对", bigQuery.LastError);
        Assert.True(trackedStreams["query-oversize"].TotalBytesRead <= limit + 1);
        Assert.Equal(limit + 1, trackedStreams["query-oversize"].TotalBytesRead);
    }

    [Fact]
    public async Task Legacy_mode_keeps_2xx_success_with_bounded_summary_on_oversize_response()
    {
        const int limit = 512;
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", MesReceiptMode.LegacyHttp2xx);

        var legacyBigId = await AddPendingAsync(ctx, "SN-LEGACY-BIG", "P-LEGACY-BIG");
        var legacyNextId = await AddPendingAsync(ctx, "SN-LEGACY-NEXT", "P-LEGACY-NEXT");

        TrackingReadStream? bigStream = null;
        var handler = new ScriptedHandler((_, body) =>
        {
            if (body.Contains("SN-LEGACY-BIG", StringComparison.Ordinal))
            {
                var content = new NoLengthStreamingContent(Encoding.UTF8.GetBytes(new string('X', 256 * 1024)));
                bigStream = content.Stream;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("OK", Encoding.UTF8, "text/plain") };
        });

        await ctx.RunAsync(
            CreateMesProcessor(ctx, new ScriptedClientFactory(handler), new MesOutboxProcessorOptions { MaxResponseBytes = limit }),
            () => ReadStatus(ctx, legacyBigId) == MesOutboxStatus.Sent
                  && ReadStatus(ctx, legacyNextId) == MesOutboxStatus.Sent);

        var big = ReadItem(ctx, legacyBigId);
        Assert.Equal(MesOutboxStatus.Sent, big.Status);
        Assert.NotNull(big.LastResponseSummary);
        Assert.Equal(SystemDefaults.MesOutboxResponseSummaryLimit, big.LastResponseSummary!.Length);
        Assert.NotNull(bigStream);
        Assert.Equal(limit + 1, bigStream!.TotalBytesRead);
    }

    private static byte[] BuildPaddedJsonSuccess(string receiptNo, int exactByteLength)
    {
        var prefix = $$"""{"success":true,"code":"0","receiptNo":"{{receiptNo}}","message":"ok","pad":""";
        var suffix = "\"}";
        var padLength = exactByteLength - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix) - 1;
        if (padLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(exactByteLength));
        }

        return Encoding.UTF8.GetBytes(prefix + "\"" + new string('a', padLength) + suffix);
    }

    private sealed class NoLengthStreamingContent(byte[] payload) : HttpContent
    {
        public TrackingReadStream Stream { get; } = new(payload);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(payload, 0, payload.Length);

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(Stream);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private sealed class TrackingReadStream(byte[] payload) : Stream
    {
        private readonly MemoryStream _inner = new(payload, writable: false);
        public int TotalBytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            TotalBytesRead += n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            var n = _inner.Read(buffer);
            TotalBytesRead += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await _inner.ReadAsync(buffer, cancellationToken);
            TotalBytesRead += n;
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var n = await _inner.ReadAsync(buffer, offset, count, cancellationToken);
            TotalBytesRead += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ScriptedClientFactory(ScriptedHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri? Uri, string Body, string? IdempotencyKey, string? TargetVersion, string? SchemaVersion)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.SingleOrDefault() : null;
            var targetVersion = request.Headers.TryGetValues("X-Target-Config-Version", out var versions) ? versions.SingleOrDefault() : null;
            var schemaVersion = request.Headers.TryGetValues("X-Message-Schema-Version", out var schemas) ? schemas.SingleOrDefault() : null;
            lock (Requests)
            {
                Requests.Add((request.Method, request.RequestUri, body, idempotencyKey, targetVersion, schemaVersion));
            }

            return responder(request, body);
        }
    }
}
