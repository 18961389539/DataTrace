using DataTrace.Application.Mes;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

public class MesOutboxEnhancementTests
{
    [Fact]
    public void Hmac_Signer_Signs_And_Detects_Tampering()
    {
        var (ts, sig) = MesRequestSigner.Sign("my-secret", "IDEMP-1", "v2.0", "{\"ok\":true}");

        Assert.True(MesRequestSigner.Verify("my-secret", ts, "IDEMP-1", "v2.0", "{\"ok\":true}", sig));
        Assert.False(MesRequestSigner.Verify("my-secret", ts, "IDEMP-1", "v2.0", "{\"ok\":false}", sig));
        Assert.False(MesRequestSigner.Verify("wrong-secret", ts, "IDEMP-1", "v2.0", "{\"ok\":true}", sig));
    }

    [Fact]
    public async Task Business_Ordering_Holds_Later_Message_For_Same_Serial_Until_Earlier_Delivered()
    {
        using var workspace = new TempWorkspace();
        await using var db = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = TestDatabase.FactoryFor(db);
        var queue = new MesOutboxQueue(factory);

        var t0 = DateTime.Now.AddMinutes(-5);
        var snapshotJson = new MesInterfaceConfigSnapshot
        {
            Endpoint = "http://mes.local/v2/collect",
            InterfaceVersion = "v2.0",
            EnforceBusinessOrder = true
        }.ToJson();

        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "EVT-1",
            IdempotencyKey = "IDEMP-1",
            MonthKey = "202612",
            PalletSessionId = 1,
            SerialNo = "SN-ORDER-1",
            PalletCode = "P-1",
            CreatedAt = t0,
            PayloadJson = "{\"step\":1}",
            InterfaceVersion = "v2.0",
            TargetEndpoint = "http://mes.local/v2/collect",
            InterfaceConfigSnapshotJson = snapshotJson
        });
        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "EVT-2",
            IdempotencyKey = "IDEMP-2",
            MonthKey = "202612",
            PalletSessionId = 2,
            SerialNo = "SN-ORDER-1",
            PalletCode = "P-1",
            CreatedAt = t0.AddSeconds(5),
            PayloadJson = "{\"step\":2}",
            InterfaceVersion = "v2.0",
            TargetEndpoint = "http://mes.local/v2/collect",
            InterfaceConfigSnapshotJson = snapshotJson
        });

        var firstBatch = await queue.TakePendingAsync(10);
        Assert.Single(firstBatch);
        Assert.Equal("EVT-1", firstBatch[0].EventId);

        await queue.SaveAttemptsAsync(
        [
            new MesOutboxAttempt
            {
                Id = firstBatch[0].Id,
                AttemptCount = 1,
                AttemptedAt = DateTime.Now,
                Succeeded = true,
                Outcome = MesOutboxAttemptOutcome.Delivered,
                ResponseStatusCode = 200,
                ResponseSummary = "OK"
            }
        ]);

        var secondBatch = await queue.TakePendingAsync(10);
        Assert.Single(secondBatch);
        Assert.Equal("EVT-2", secondBatch[0].EventId);
    }

    [Fact]
    public async Task DeadLetter_ReplayPreview_And_Safe_Resend_Preserve_Idempotency()
    {
        using var workspace = new TempWorkspace();
        await using var db = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = TestDatabase.FactoryFor(db);
        var tracker = new MesInterfaceMetricsTracker();
        var queue = new MesOutboxQueue(factory, metrics: tracker);

        var t0 = DateTime.Now.AddMinutes(-10);
        var snapshotJson = new MesInterfaceConfigSnapshot
        {
            Endpoint = "http://mes.local/v2/collect",
            InterfaceVersion = "v2.1",
            HmacSecret = "hmac-key-1",
            MaxAttempts = 2
        }.ToJson();

        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "EVT-DLQ-1",
            IdempotencyKey = "IDEMP-DLQ-1",
            MonthKey = "202612",
            PalletSessionId = 10,
            SerialNo = "SN-DLQ-1",
            PalletCode = "P-10",
            CreatedAt = t0,
            PayloadJson = "{\"value\":42}",
            InterfaceVersion = "v2.1",
            TargetEndpoint = "http://mes.local/v2/collect",
            InterfaceConfigSnapshotJson = snapshotJson
        });

        // 重复入队同一幂等键不会产生重复行
        await queue.EnqueueIfMissingAsync(new MesOutboxMessage
        {
            EventId = "EVT-DLQ-1",
            IdempotencyKey = "IDEMP-DLQ-1",
            MonthKey = "202612",
            PalletSessionId = 10,
            SerialNo = "SN-DLQ-1",
            PalletCode = "P-10",
            CreatedAt = t0,
            PayloadJson = "{\"value\":42}"
        });
        Assert.Equal(1, await db.MesOutbox.CountAsync());

        var pending = await queue.TakePendingAsync(10);
        var id = pending.Single().Id;
        await queue.SaveAttemptsAsync(
        [
            new MesOutboxAttempt
            {
                Id = id,
                AttemptCount = 2,
                AttemptedAt = DateTime.Now,
                Succeeded = false,
                Outcome = MesOutboxAttemptOutcome.DeadLetter,
                Error = "HTTP 500",
                ResponseStatusCode = 500,
                ResponseSummary = "Internal Server Error",
                FailureKind = MesOutboxFailureKind.HttpServer,
                ShouldDeadLetter = true
            }
        ]);
        tracker.Record("http://mes.local/v2/collect", "v2.1", 125.5, false);

        var deadLetters = await queue.GetDeadLettersAsync(0, 10);
        Assert.Single(deadLetters);
        Assert.Equal("IDEMP-DLQ-1", deadLetters[0].IdempotencyKey);

        var preview = await queue.GetReplayPreviewAsync(id);
        Assert.NotNull(preview);
        Assert.Equal("v2.1", preview!.InterfaceVersion);
        Assert.Equal("IDEMP-DLQ-1", preview.IdempotencyKey);
        Assert.True(preview.HasHmacSignature);
        Assert.Equal(500, preview.LastResponseStatusCode);
        Assert.Contains("Internal Server Error", preview.LastResponseSummary);

        var metrics = await queue.GetInterfaceMetricsAsync();
        Assert.Single(metrics);
        Assert.Equal(1, metrics[0].DeadLetterCount);
        Assert.Equal(125.5, metrics[0].AverageLatencyMs);

        Assert.True(await queue.ResendAsync(id, "admin", "修复MES服务端后重放"));
        var afterResend = await db.MesOutbox.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal(MesOutboxStatus.Pending, afterResend.Status);
        Assert.Equal("IDEMP-DLQ-1", afterResend.IdempotencyKey);
    }
}
