using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

public sealed class CollectionEventReceiptTests
{
    [Fact]
    public void Boundary_catalog_maps_all_phases_to_five_processing_states()
    {
        Assert.Empty(CollectionBoundaryCatalog.Validate());
        foreach (var phase in Enum.GetValues<CollectionBoundaryPhase>())
        {
            var status = CollectionBoundaryCatalog.ToProcessingStatus(phase);
            Assert.True(Enum.IsDefined(status));
        }
    }

    [Fact]
    public async Task Event_receipt_store_enforces_unique_identity_and_five_stage_lifecycle_across_months()
    {
        var root = CreateTempRoot();
        try
        {
            var factory = new RuntimeDbFactory(Path.Combine(root, "runtime"), NullLogger<RuntimeDbFactory>.Instance);
            var store = new CollectionEventReceiptStore(factory);

            var triggerUtc = new DateTime(2026, 11, 30, 23, 59, 50, DateTimeKind.Utc);
            var identity = CollectionEventIdentityKey.Build(
                "site-a", 1, "192.168.1.10:502/D100", "fp-1", "batch-1", 1001, 17, "P001", triggerUtc);

            var first = await store.TryReceiveAsync(new CollectionEventReceipt
            {
                EventIdentity = identity,
                DeviceEventId = 1001,
                SiteId = "site-a",
                DeviceId = 1,
                DeviceBatch = "batch-1",
                PlcConnectionId = 1,
                PlcAddress = "192.168.1.10:502/D100",
                DeviceTargetFingerprint = "fp-1",
                StationId = 17,
                StationCode = "ST017",
                PalletCode = "P001",
                MonthKey = "202611",
                TriggerTime = triggerUtc.ToLocalTime(),
                TriggerTimeUtc = triggerUtc,
                ProtocolVersion = CollectionEventIdentityKey.DeviceEventProtocolVersion,
                ConfigurationVersion = 3
            });

            Assert.False(first.IsDuplicate);
            Assert.Equal(CollectionEventProcessingStatus.Received, first.Receipt.ProcessingStatus);

            // Simulate cross-month duplicate arrival in 202612 with same DeviceEventId & batch
            var crossMonthDup = await store.TryReceiveAsync(new CollectionEventReceipt
            {
                EventIdentity = identity,
                DeviceEventId = 1001,
                SiteId = "site-a",
                DeviceId = 1,
                DeviceBatch = "batch-1",
                PlcConnectionId = 1,
                PlcAddress = "192.168.1.10:502/D100",
                DeviceTargetFingerprint = "fp-1",
                StationId = 17,
                StationCode = "ST017",
                PalletCode = "P001",
                MonthKey = "202612",
                TriggerTime = triggerUtc.AddSeconds(20).ToLocalTime(),
                TriggerTimeUtc = triggerUtc.AddSeconds(20),
                ProtocolVersion = CollectionEventIdentityKey.DeviceEventProtocolVersion,
                ConfigurationVersion = 3
            });

            Assert.True(crossMonthDup.IsDuplicate);
            Assert.Equal("202611", crossMonthDup.Receipt.MonthKey);
            Assert.Equal(2, crossMonthDup.Receipt.Attempts);

            // Simulate device restart / batch reset: same DeviceEventId=1001 in batch-2 must be distinct
            var newBatchIdentity = CollectionEventIdentityKey.Build(
                "site-a", 1, "192.168.1.10:502/D100", "fp-1", "batch-2", 1001, 17, "P002", triggerUtc.AddMinutes(1));
            var afterRestart = await store.TryReceiveAsync(new CollectionEventReceipt
            {
                EventIdentity = newBatchIdentity,
                DeviceEventId = 1001,
                SiteId = "site-a",
                DeviceId = 1,
                DeviceBatch = "batch-2",
                PlcConnectionId = 1,
                PlcAddress = "192.168.1.10:502/D100",
                DeviceTargetFingerprint = "fp-1",
                StationId = 17,
                StationCode = "ST017",
                PalletCode = "P002",
                MonthKey = "202612",
                TriggerTime = triggerUtc.AddMinutes(1).ToLocalTime(),
                TriggerTimeUtc = triggerUtc.AddMinutes(1),
                ProtocolVersion = CollectionEventIdentityKey.DeviceEventProtocolVersion,
                ConfigurationVersion = 3
            });
            Assert.False(afterRestart.IsDuplicate);

            // Advance first event through Evaluated -> Persisted -> WriteBack -> Confirmed
            await store.MarkEvaluatedAsync("202611", identity, "P001", "SN-001", 1);
            var recoverable = await store.ListRecoverableAsync();
            Assert.Contains(recoverable, x => x.EventIdentity == identity && x.ProcessingStatus == CollectionEventProcessingStatus.Evaluated);

            await store.MarkPersistedAsync("202611", identity, 42, 7, "SN-001", 1);
            await store.MarkWriteBackAsync("202611", identity, CollectionEventConfirmationStatus.Failed, "timeout");
            var writeBackView = await store.FindByEventIdentityAsync(identity);
            Assert.NotNull(writeBackView);
            Assert.Equal(CollectionEventProcessingStatus.WriteBack, writeBackView!.ProcessingStatus);
            Assert.Equal(CollectionEventConfirmationStatus.Failed, writeBackView.ConfirmationStatus);

            await store.MarkConfirmedAsync("202611", identity, DateTime.UtcNow);
            var confirmed = await store.FindByEventIdentityAsync(identity);
            Assert.NotNull(confirmed);
            Assert.Equal(CollectionEventProcessingStatus.Confirmed, confirmed!.ProcessingStatus);
            Assert.Equal(CollectionEventConfirmationStatus.Confirmed, confirmed.ConfirmationStatus);

            var recent = await store.ListRecentAsync(10);
            Assert.Equal(2, recent.Count);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task Pending_write_back_cross_month_delete_does_not_affect_previous_month_same_id()
    {
        var root = CreateTempRoot();
        try
        {
            var factory = new RuntimeDbFactory(Path.Combine(root, "runtime"), NullLogger<RuntimeDbFactory>.Instance);
            var store = new PendingWriteBackStore(factory);

            await store.SaveAsync(new PendingWriteBack
            {
                CollectRecordId = 100,
                PalletCode = "P-NOV",
                SerialNo = "SN-NOV",
                StationId = 1,
                StationCode = "ST01",
                MonthKey = "202611",
                PalletSessionId = 1,
                ResultCode = 1,
                CreatedAt = new DateTime(2026, 11, 30, 23, 55, 0),
                NextAttemptAt = new DateTime(2026, 11, 30, 23, 55, 10)
            });

            await store.SaveAsync(new PendingWriteBack
            {
                CollectRecordId = 100,
                PalletCode = "P-DEC",
                SerialNo = "SN-DEC",
                StationId = 1,
                StationCode = "ST01",
                MonthKey = "202612",
                PalletSessionId = 1,
                ResultCode = 1,
                CreatedAt = new DateTime(2026, 12, 1, 0, 5, 0),
                NextAttemptAt = new DateTime(2026, 12, 1, 0, 5, 10)
            });

            await store.DeleteByRecordIdAsync("202612", 100);

            var nov = await store.FindByRecordIdAsync("202611", 100);
            var dec = await store.FindByRecordIdAsync("202612", 100);
            Assert.NotNull(nov);
            Assert.Null(dec);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"datatrace-p02-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
