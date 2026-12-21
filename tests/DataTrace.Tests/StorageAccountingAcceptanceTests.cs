using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;

namespace DataTrace.Tests;

/// <summary>任务 12：外置曲线与原始归档容量账本、锁外写入、核对重建、只读一致性检查与删除保护。</summary>
public class StorageAccountingAcceptanceTests
{
    private static CurvePayload CurvePayload() => new()
    {
        PointCount = 3,
        Series =
        [
            new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [1.5f, 2.5f, 3.5f] }
        ]
    };

    private static string TempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task Writes_use_ledger_reservations_and_deletes_or_failures_release_bytes()
    {
        var curvesRoot = TempDir("dt-curves-ledger");
        var archiveRoot = TempDir("dt-archive-ledger");
        try
        {
            var curveStore = new CurveFileStore(curvesRoot, new StorageCapacityOptions
            {
                MaxCurveTotalBytes = 1024 * 1024,
                MinFreeDiskBytes = 0
            });
            var curve = await curveStore.WriteAsync(DateTime.Now, "P0001", 7, 1, "ST007_PD", CurvePayload());
            var curveUsage = await curveStore.GetUsageAsync();
            Assert.True(curveUsage.Trusted);
            Assert.Equal(0, curveUsage.ReservedBytes);
            Assert.Equal(curve.FileSize, curveUsage.CommittedBytes);
            Assert.Equal(1, curveUsage.FileCount);
            Assert.NotNull(curveUsage.DiskFreeBytes);

            await curveStore.DeleteFileAsync(curve.RelativePath);
            var afterDelete = await curveStore.GetUsageAsync();
            Assert.Equal(0, afterDelete.CommittedBytes);
            Assert.Equal(0, afterDelete.FileCount);

            var archiveStore = new CollectArchiveFileStore(archiveRoot, new StorageCapacityOptions
            {
                MaxArchiveTotalBytes = 1024 * 1024,
                MinFreeDiskBytes = 0
            });
            var archive = await archiveStore.WriteAsync(DateTime.Now, "P0001", 7, Encoding.UTF8.GetBytes("{\"n\":1}"));
            var archiveUsage = await archiveStore.GetUsageAsync();
            Assert.Equal(archive.FileSize, archiveUsage.CommittedBytes);
            Assert.Equal(1, archiveUsage.FileCount);
            await archiveStore.DeleteFileAsync(archive.RelativePath);
            Assert.Equal(0, (await archiveStore.GetUsageAsync()).CommittedBytes);

            // 单文件/总容量失败与磁盘剩余保护都不能留下预留或临时文件。
            var tinyStore = new CollectArchiveFileStore(archiveRoot, new StorageCapacityOptions
            {
                MaxArchiveFileBytes = 4,
                MaxArchiveTotalBytes = 1024,
                MinFreeDiskBytes = 0
            });
            await Assert.ThrowsAsync<IOException>(() =>
                tinyStore.WriteAsync(DateTime.Now, "P0002", 7, Encoding.UTF8.GetBytes("12345")));
            Assert.Equal(0, (await tinyStore.GetUsageAsync()).ReservedBytes);

            var diskGuardStore = new CollectArchiveFileStore(archiveRoot, new StorageCapacityOptions
            {
                MaxArchiveTotalBytes = 1024,
                MinFreeDiskBytes = long.MaxValue / 2
            });
            await Assert.ThrowsAsync<IOException>(() =>
                diskGuardStore.WriteAsync(DateTime.Now, "P0003", 7, Encoding.UTF8.GetBytes("{}")));
            var guardUsage = await diskGuardStore.GetUsageAsync();
            Assert.Equal(0, guardUsage.ReservedBytes);
            Assert.Equal(0, guardUsage.CommittedBytes);
            Assert.Empty(Directory.GetFiles(archiveRoot, "*.json", SearchOption.AllDirectories));
        }
        finally
        {
            TryDelete(curvesRoot);
            TryDelete(archiveRoot);
        }
    }

    [Fact]
    public async Task Missing_corrupt_or_dirty_usage_manifest_rebuilds_to_actual_file_size_and_reconcile_detects_manual_changes()
    {
        var root = TempDir("dt-archive-rebuild");
        try
        {
            var capacity = new StorageCapacityOptions { MaxArchiveTotalBytes = 1024 * 1024, MinFreeDiskBytes = 0 };
            var store = new CollectArchiveFileStore(root, capacity);
            var a = await store.WriteAsync(new DateTime(2026, 9, 19, 10, 0, 0), "A", 1, Encoding.UTF8.GetBytes("{\"a\":1}"));
            var b = await store.WriteAsync(new DateTime(2026, 9, 19, 10, 0, 1), "B", 1, Encoding.UTF8.GetBytes("{\"b\":12345}"));
            var actual = a.FileSize + b.FileSize;
            Assert.Equal(actual, (await store.GetUsageAsync()).CommittedBytes);

            var usagePath = Path.Combine(root, "_meta", "usage.meta");

            // 清单缺失：启动后重建容量与磁盘实际文件一致。
            File.Delete(usagePath);
            var restarted = new CollectArchiveFileStore(root, capacity);
            var rebuilt = await restarted.GetUsageAsync();
            Assert.True(rebuilt.Trusted);
            Assert.True(rebuilt.Rebuilt);
            Assert.Equal(actual, rebuilt.CommittedBytes);
            Assert.Equal(2, rebuilt.FileCount);
            Assert.Equal(0, rebuilt.ReservedBytes);

            // 清单损坏：同样从磁盘重建。
            await File.WriteAllTextAsync(usagePath, "{not-json");
            var restarted2 = new CollectArchiveFileStore(root, capacity);
            var rebuilt2 = await restarted2.GetUsageAsync();
            Assert.True(rebuilt2.Rebuilt);
            Assert.Equal(actual, rebuilt2.CommittedBytes);

            // 上次异常退出遗留 Dirty 标记：即使校验和正确也必须从磁盘重建，不能信旧计数。
            var dirtyCommitted = 999999L;
            var dirtyChecksum = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"2|1|{dirtyCommitted}|0|0|1"))).ToLowerInvariant();
            await File.WriteAllTextAsync(usagePath, JsonSerializer.Serialize(new
            {
                Version = 2,
                Kind = 1,
                CommittedBytes = dirtyCommitted,
                ReservedBytes = 0,
                FileCount = 0,
                Dirty = true,
                Checksum = dirtyChecksum
            }));
            var restarted3 = new CollectArchiveFileStore(root, capacity);
            var rebuilt3 = await restarted3.GetUsageAsync();
            Assert.True(rebuilt3.Rebuilt);
            Assert.Equal(actual, rebuilt3.CommittedBytes);

            // 人工删除一个文件、复制另一个文件：后台核对发现漂移并按实际文件修正。
            var aFull = Path.Combine(root, a.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var bFull = Path.Combine(root, b.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Delete(aFull);
            File.Copy(bFull, Path.Combine(Path.GetDirectoryName(bFull)!, "manual-copy.json"));
            var reconciled = await restarted3.ReconcileUsageAsync();
            Assert.True(reconciled.Reconciled);
            Assert.NotEqual(0, reconciled.DriftBytes);
            Assert.Equal(b.FileSize * 2, reconciled.CommittedBytes);
            Assert.Equal(2, reconciled.FileCount);
            Assert.NotNull(reconciled.LastReconciledAt);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public async Task Read_only_consistency_check_does_not_touch_manifest_and_delete_builds_cleanup_manifest_and_respects_replay_protection()
    {
        var root = TempDir("dt-storage-consistency");
        try
        {
            var paths = new DataRootPaths(root);
            Directory.CreateDirectory(paths.CurvesDirectory);
            Directory.CreateDirectory(paths.ArchiveDirectory);
            Directory.CreateDirectory(paths.SpoolDirectory);
            var archiveStore = new CollectArchiveFileStore(paths.ArchiveDirectory, new StorageCapacityOptions
            {
                MaxArchiveTotalBytes = 1024 * 1024,
                MinFreeDiskBytes = 0
            });
            var orphan = await archiveStore.WriteAsync(new DateTime(2026, 9, 19, 10, 0, 0), "P-ORPHAN", 7,
                Encoding.UTF8.GetBytes("{\"n\":1}"));
            var orphanFull = Path.Combine(paths.ArchiveDirectory, orphan.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            await File.WriteAllBytesAsync(orphanFull, Encoding.UTF8.GetBytes("{\"n\":2}"));
            var deletable = await archiveStore.WriteAsync(new DateTime(2026, 9, 19, 10, 0, 2), "P-DELETE", 7,
                Encoding.UTF8.GetBytes("{\"d\":1}"));
            var deletableFull = Path.Combine(paths.ArchiveDirectory, deletable.RelativePath.Replace('/', Path.DirectorySeparatorChar));

            var tempFile = Path.Combine(paths.CurvesDirectory, "partial.curve.1.tmp");
            await File.WriteAllBytesAsync(tempFile, [1, 2, 3]);

            var manifestPath = Path.Combine(paths.ArchiveDirectory, "_meta", "storage-manifest.meta");
            var manifestBefore = await File.ReadAllBytesAsync(manifestPath);
            var runtime = new RuntimeDbFactory(paths.RuntimeDirectory);
            var service = new StorageMaintenanceService(paths, runtime, new StorageCapacityOptions
            {
                MaxCurveTotalBytes = 1024 * 1024,
                MaxArchiveTotalBytes = 1024 * 1024,
                MinFreeDiskBytes = 0
            });

            var readOnly = await service.ScanReadOnlyAsync();
            Assert.Contains(readOnly.CorruptedFiles, issue => issue.RelativePath == orphan.RelativePath);
            Assert.Contains(readOnly.OrphanFiles, issue => issue.RelativePath == deletable.RelativePath);
            Assert.Contains(readOnly.TemporaryFiles, issue => issue.RelativePath == "partial.curve.1.tmp");
            Assert.Equal(manifestBefore, await File.ReadAllBytesAsync(manifestPath));
            Assert.True(File.Exists(tempFile));
            Assert.True(File.Exists(orphanFull));

            // 补传队列仍引用该孤儿文件时必须保护不删，并先生成待删清单。
            var spoolPayload = Path.Combine(paths.SpoolDirectory, "pending.spool.json");
            await File.WriteAllTextAsync(spoolPayload, $"{{\"archivePath\":\"{deletable.RelativePath}\",\"pallet\":\"P-DELETE\"}}");
            var protectedRepair = await service.RepairAsync(new StorageRepairRequest
            {
                Action = StorageRepairAction.DeleteOrphan,
                RelativePaths = [deletable.RelativePath]
            });
            Assert.False(protectedRepair.Items.Single().Success);
            Assert.Contains(deletable.RelativePath, protectedRepair.ProtectedPaths);
            Assert.True(File.Exists(deletableFull));
            Assert.False(string.IsNullOrWhiteSpace(protectedRepair.CleanupManifestPath));
            Assert.True(File.Exists(protectedRepair.CleanupManifestPath!));

            File.Delete(spoolPayload);
            var beforeDelete = (await archiveStore.GetUsageAsync()).CommittedBytes;
            var deleted = await service.RepairAsync(new StorageRepairRequest
            {
                Action = StorageRepairAction.DeleteOrphan,
                RelativePaths = [deletable.RelativePath]
            });
            Assert.True(deleted.Items.Single().Success, deleted.Items.Single().Message);
            Assert.False(File.Exists(deletableFull));
            Assert.True(File.Exists(deleted.CleanupManifestPath!));
            var usage = await archiveStore.GetUsageAsync();
            Assert.Equal(beforeDelete - deletable.FileSize, usage.CommittedBytes);
        }
        finally
        {
            TryDelete(root);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
