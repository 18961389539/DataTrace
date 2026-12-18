using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>文件存储模块：原子写入、哈希清单、容量上限、路径守卫与一致性状态。</summary>
public class StorageFoundationTests
{
    private static readonly DateTime TriggerTime = new(2026, 9, 19, 10, 30, 0, DateTimeKind.Local);

    private static CurvePayload Payload() => new()
    {
        PointCount = 3,
        Series =
        [
            new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [1.5f, 2.5f, 3.5f] }
        ]
    };

    private static CollectSaveRequest SpoolRequest() => new()
    {
        MonthKey = "202609",
        Record = new CollectRecord
        {
            SerialNo = "P0001",
            PalletCode = "P0001",
            StationId = 7,
            StationCode = "ST007",
            TriggerTime = TriggerTime
        }
    };

    [Fact]
    public async Task File_names_include_business_id_and_time_and_leave_no_temp_files()
    {
        using var workspace = new TempWorkspace();
        var curves = new CurveFileStore(workspace.Path("curves"));
        var archives = new CollectArchiveFileStore(workspace.Path("archive"));
        var spool = new FileSpoolStore(workspace.Path("spool"));

        var curve = await curves.WriteAsync(TriggerTime, "P0001", 3, 1, "ST003_PD", Payload());
        var archive = await archives.WriteAsync(TriggerTime, "P0001", 3, Encoding.UTF8.GetBytes("""{"n":1}"""));
        var spoolName = await spool.SaveAsync(SpoolRequest());

        Assert.Contains("20260919103000000", Path.GetFileName(curve.RelativePath));
        Assert.Contains("P0001", Path.GetFileName(curve.RelativePath));
        Assert.Contains("20260919103000000", Path.GetFileName(archive.RelativePath));
        Assert.Contains("P0001", Path.GetFileName(archive.RelativePath));
        Assert.True(DateTime.TryParseExact(
            spoolName[..17], "yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _));
        Assert.Contains("P0001", spoolName);
        Assert.Contains("_7_", spoolName);

        Assert.Empty(Directory.GetFiles(workspace.Path("curves"), "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Path("archive"), "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Path("spool"), "*.tmp", SearchOption.AllDirectories));

        var curveBytes = await File.ReadAllBytesAsync(Path.Combine(workspace.Path("curves"),
            curve.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var expectedHash = Convert.ToHexString(SHA256.HashData(curveBytes)).ToLowerInvariant();
        var manifest = await File.ReadAllTextAsync(workspace.Path("curves", "_meta", "storage-manifest.meta"));
        Assert.Contains(expectedHash, manifest);
        Assert.Contains("\"State\":0", manifest); // Pending，等待数据库提交
    }

    [Fact]
    public async Task Capacity_limits_reject_writes_without_leaving_business_or_temp_files()
    {
        using var workspace = new TempWorkspace();
        var tinyCurve = new StorageCapacityOptions { MaxCurveFileBytes = 8 };
        var curves = new CurveFileStore(workspace.Path("curves"), tinyCurve);
        await Assert.ThrowsAsync<IOException>(() =>
            curves.WriteAsync(TriggerTime, "P0001", 3, 1, "ST003_PD", Payload()));
        Assert.Empty(Directory.GetFiles(workspace.Path("curves"), "*.curve", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Path("curves"), "*.tmp", SearchOption.AllDirectories));

        var totalCurve = new StorageCapacityOptions { MaxCurveFileBytes = 1024, MaxCurveTotalBytes = 8 };
        var totalCurves = new CurveFileStore(workspace.Path("curves-total"), totalCurve);
        await Assert.ThrowsAsync<IOException>(() =>
            totalCurves.WriteAsync(TriggerTime, "P0001", 3, 1, "ST003_PD", Payload()));
        Assert.Empty(Directory.GetFiles(workspace.Path("curves-total"), "*.curve", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Path("curves-total"), "*.tmp", SearchOption.AllDirectories));

        var tinyArchive = new StorageCapacityOptions { MaxArchiveFileBytes = 4, MaxArchiveTotalBytes = 6 };
        var archives = new CollectArchiveFileStore(workspace.Path("archive"), tinyArchive);
        await Assert.ThrowsAsync<IOException>(() =>
            archives.WriteAsync(TriggerTime, "P0001", 3, Encoding.UTF8.GetBytes("12345")));
        await archives.WriteAsync(TriggerTime, "P0001", 3, Encoding.UTF8.GetBytes("1234"));
        await Assert.ThrowsAsync<IOException>(() =>
            archives.WriteAsync(TriggerTime, "P0001", 3, Encoding.UTF8.GetBytes("5678")));
        Assert.Single(Directory.GetFiles(workspace.Path("archive"), "*.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(workspace.Path("archive"), "*.tmp", SearchOption.AllDirectories));

        var spool = new FileSpoolStore(workspace.Path("spool"), FileSpoolStore.DefaultMaxBacklogBytes, maxEntryBytes: 16);
        await Assert.ThrowsAsync<IOException>(() => spool.SaveAsync(SpoolRequest()));
        Assert.Empty(Directory.GetFiles(workspace.Path("spool"), "*.spool.json"));
        Assert.Empty(Directory.GetFiles(workspace.Path("spool"), "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Path_traversal_is_rejected_by_stores()
    {
        using var workspace = new TempWorkspace();
        var curves = new CurveFileStore(workspace.Path("curves"));
        var archives = new CollectArchiveFileStore(workspace.Path("archive"));
        var spool = new FileSpoolStore(workspace.Path("spool"));

        await Assert.ThrowsAsync<InvalidDataException>(() => curves.ReadAsync("../escape.curve"));
        await Assert.ThrowsAsync<InvalidDataException>(() => archives.ReadAsync("../../escape.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => curves.DeleteFileAsync("../escape.curve"));
        Assert.Null(await spool.ReadOneAsync("../escape.spool.json"));
        await spool.DeleteAsync("../escape.spool.json");
        await Assert.ThrowsAsync<InvalidDataException>(() => spool.NoteFailureAsync("../escape", "boom"));
    }

    [Fact]
    public async Task Consistency_tracker_moves_written_files_from_pending_to_committed()
    {
        using var workspace = new TempWorkspace();
        var paths = new DataRootPaths(workspace.Root);
        var tracker = new StorageConsistencyTracker(paths);
        var curves = new CurveFileStore(paths.CurvesDirectory);
        var archives = new CollectArchiveFileStore(paths.ArchiveDirectory);

        var curve = await curves.WriteAsync(TriggerTime, "P0001", 3, 1, "ST003_PD", Payload());
        var archive = await archives.WriteAsync(TriggerTime, "P0001", 3, Encoding.UTF8.GetBytes("{}"));

        Assert.Equal(StorageConsistencyState.Pending,
            await tracker.GetStateAsync(StorageFileKind.Curve, curve.RelativePath));
        Assert.Equal(StorageConsistencyState.Pending,
            await tracker.GetStateAsync(StorageFileKind.Archive, archive.RelativePath));

        await tracker.MarkCommittedAsync([curve.RelativePath], [archive.RelativePath]);

        Assert.Equal(StorageConsistencyState.Committed,
            await tracker.GetStateAsync(StorageFileKind.Curve, curve.RelativePath));
        Assert.Equal(StorageConsistencyState.Committed,
            await tracker.GetStateAsync(StorageFileKind.Archive, archive.RelativePath));
    }
}

/// <summary>存储维护：孤儿/缺失/损坏扫描与人工修复工具。</summary>
public class StorageMaintenanceTests
{
    private static readonly DateTime TriggerTime = new(2026, 9, 19, 10, 30, 0, DateTimeKind.Local);

    private sealed class MaintenanceEnv : IAsyncDisposable
    {
        private readonly TempWorkspace _workspace;

        private MaintenanceEnv(TempWorkspace workspace, DataRootPaths paths, RuntimeDbFactory factory)
        {
            _workspace = workspace;
            Paths = paths;
            Factory = factory;
            Curves = new CurveFileStore(paths.CurvesDirectory);
            Archives = new CollectArchiveFileStore(paths.ArchiveDirectory);
            Spool = new FileSpoolStore(paths.SpoolDirectory);
            Service = new StorageMaintenanceService(paths, factory);
        }

        public DataRootPaths Paths { get; }
        public RuntimeDbFactory Factory { get; }
        public CurveFileStore Curves { get; }
        public CollectArchiveFileStore Archives { get; }
        public FileSpoolStore Spool { get; }
        public StorageMaintenanceService Service { get; }

        public static async Task<MaintenanceEnv> CreateAsync()
        {
            var workspace = new TempWorkspace();
            var paths = new DataRootPaths(workspace.Root);
            Directory.CreateDirectory(paths.RuntimeDirectory);
            var factory = new RuntimeDbFactory(paths.RuntimeDirectory);
            await using var db = factory.Open("202609");
            var session = new PalletSession
            {
                SerialNo = "S-0001",
                PalletCode = "P0001",
                StartTime = TriggerTime,
                Status = SessionStatus.Closed,
                Judgement = Judgement.Ok
            };
            db.PalletSessions.Add(session);
            await db.SaveChangesAsync();
            return new MaintenanceEnv(workspace, paths, factory);
        }

        public async Task SaveReferencesAsync(
            string curvePath,
            long curveSize,
            uint curveCrc,
            string archivePath,
            long archiveSize,
            uint archiveCrc)
        {
            await using var db = Factory.Open("202609");
            var session = await db.PalletSessions.FirstAsync();
            db.CollectRecords.Add(new CollectRecord
            {
                PalletSessionId = session.Id,
                SerialNo = "S-0001",
                PalletCode = "P0001",
                StationId = 7,
                StationCode = "ST007",
                TriggerTime = TriggerTime,
                CompleteTime = TriggerTime.AddMilliseconds(100),
                DurationMs = 100,
                ResultCode = 1,
                Judgement = Judgement.Ok,
                ArchivePath = archivePath,
                ArchiveFileSize = archiveSize,
                ArchiveCrc32 = archiveCrc
            });
            await db.SaveChangesAsync();
            var parent = await db.CollectRecords.FirstAsync();
            db.CurveRecords.Add(new CurveRecord
            {
                CollectRecordId = parent.Id,
                CurveDefinitionId = 1,
                CurveCode = "ST007_PD",
                CurveName = "曲线",
                PositionIndex = 1,
                PointCount = 3,
                RelativePath = curvePath,
                FileSize = curveSize,
                Crc32 = curveCrc
            });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            _workspace.Dispose();
        }
    }

    private static CurvePayload Payload() => new()
    {
        PointCount = 3,
        Series =
        [
            new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [1.5f, 2.5f, 3.5f] }
        ]
    };

    [Fact]
    public async Task Scan_reports_orphan_missing_corrupt_and_temporary_files_against_database()
    {
        await using var env = await MaintenanceEnv.CreateAsync();
        var curve = await env.Curves.WriteAsync(TriggerTime, "S-0001", 7, 1, "ST007_PD", Payload());
        var archive = await env.Archives.WriteAsync(TriggerTime, "P0001", 7, Encoding.UTF8.GetBytes("""{"n":1}"""));
        await env.SaveReferencesAsync(
            curve.RelativePath, curve.FileSize, curve.Crc32,
            archive.RelativePath, archive.FileSize, archive.Crc32);

        var clean = await env.Service.ScanAsync();
        Assert.True(clean.IsClean, $"expected clean scan but got orphans={clean.OrphanFiles.Count}, missing={clean.MissingFiles.Count}, corrupt={clean.CorruptedFiles.Count}, temp={clean.TemporaryFiles.Count}");
        Assert.Equal(2, clean.Roots.Sum(root => root.FileCount));

        // 孤儿：磁盘上有、数据库没有引用（清单 Pending/未提交也按孤儿暴露）。
        var orphan = await env.Curves.WriteAsync(TriggerTime.AddMinutes(1), "ORPHAN", 7, 1, "ST007_PD", Payload());

        // 缺失：数据库引用的曲线文件被删除。
        var curveFull = Path.Combine(env.Paths.CurvesDirectory, curve.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Delete(curveFull);

        // 损坏：归档字节被改写，与数据库 CRC 及清单 SHA 不一致。
        var archiveFull = Path.Combine(env.Paths.ArchiveDirectory, archive.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        await File.WriteAllBytesAsync(archiveFull, Encoding.UTF8.GetBytes("""{"n":9}"""));

        // 损坏：补传缓存不是合法 JSON。
        var badSpool = Path.Combine(env.Paths.SpoolDirectory, "20260919110000000_bad.spool.json");
        await File.WriteAllTextAsync(badSpool, "{ not-json");

        // 临时文件：中断写入遗留。
        var tempFile = Path.Combine(env.Paths.CurvesDirectory, "partial.curve.123.tmp");
        await File.WriteAllBytesAsync(tempFile, [1, 2, 3]);

        var report = await env.Service.ScanAsync();

        Assert.False(report.IsClean);
        Assert.Contains(report.OrphanFiles, issue => issue.RelativePath == orphan.RelativePath);
        Assert.Contains(report.MissingFiles, issue => issue.RelativePath == curve.RelativePath);
        Assert.Contains(report.CorruptedFiles, issue => issue.RelativePath == archive.RelativePath);
        Assert.Contains(report.CorruptedFiles, issue => issue.RelativePath == "20260919110000000_bad.spool.json");
        Assert.Contains(report.TemporaryFiles, issue => issue.RelativePath.EndsWith("partial.curve.123.tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Repair_tool_quarantines_deletes_and_purges_with_dry_run_support()
    {
        await using var env = await MaintenanceEnv.CreateAsync();
        var orphan = await env.Curves.WriteAsync(TriggerTime, "ORPHAN", 7, 1, "ST007_PD", Payload());
        var orphanFull = Path.Combine(env.Paths.CurvesDirectory, orphan.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        var dryRun = await env.Service.RepairAsync(new StorageRepairRequest
        {
            Action = StorageRepairAction.QuarantineOrphan,
            DryRun = true
        });
        Assert.True(dryRun.Items.Single().Success);
        Assert.True(dryRun.Items.Single().DryRun);
        Assert.True(File.Exists(orphanFull));

        var quarantined = await env.Service.RepairAsync(new StorageRepairRequest
        {
            Action = StorageRepairAction.QuarantineOrphan
        });
        Assert.True(quarantined.Items.Single().Success);
        Assert.False(File.Exists(orphanFull));
        Assert.NotEmpty(Directory.GetFiles(env.Paths.CurvesDirectory, "*.curve", SearchOption.AllDirectories));

        var temp = Path.Combine(env.Paths.CurvesDirectory, "partial.curve.1.tmp");
        await File.WriteAllBytesAsync(temp, [1]);
        var purged = await env.Service.RepairAsync(new StorageRepairRequest
        {
            Action = StorageRepairAction.PurgeTemporaryFiles
        });
        Assert.True(purged.Items.Single().Success);
        Assert.False(File.Exists(temp));

        var corrupt = await env.Archives.WriteAsync(TriggerTime, "P0001", 7, Encoding.UTF8.GetBytes("""{"n":1}"""));
        var corruptFull = Path.Combine(env.Paths.ArchiveDirectory, corrupt.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        await File.WriteAllBytesAsync(corruptFull, Encoding.UTF8.GetBytes("""{"n":2}"""));

        // 无数据库引用的归档被改写后同时属于孤儿与损坏；损坏修复只针对损坏清单。
        var corruptRepair = await env.Service.RepairAsync(new StorageRepairRequest
        {
            Action = StorageRepairAction.QuarantineCorrupted,
            RelativePaths = [corrupt.RelativePath]
        });
        Assert.True(corruptRepair.Items.Single().Success);
        Assert.False(File.Exists(corruptFull));

        // 指定不在孤儿清单中的路径不能误删。
        var rejected = await env.Service.RepairAsync(new StorageRepairRequest
        {
            Action = StorageRepairAction.DeleteOrphan,
            RelativePaths = ["2026/09/19/not-orphan.curve"]
        });
        Assert.False(rejected.Items.Single().Success);
    }

    [Fact]
    public async Task Rehash_manifest_clears_false_corruption_after_external_change()
    {
        await using var env = await MaintenanceEnv.CreateAsync();
        var orphan = await env.Curves.WriteAsync(TriggerTime, "ORPHAN", 7, 1, "ST007_PD", Payload());
        var full = Path.Combine(env.Paths.CurvesDirectory, orphan.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        // 在清单不变的情况下改写文件，模拟清单哈希过期。
        var bytes = await File.ReadAllBytesAsync(full);
        await File.WriteAllBytesAsync(full, [.. bytes, 0x00]);

        var before = await env.Service.ScanAsync();
        Assert.Contains(before.CorruptedFiles, issue => issue.RelativePath == orphan.RelativePath);

        var rehash = await env.Service.RepairAsync(new StorageRepairRequest
        {
            Action = StorageRepairAction.RehashManifest
        });
        Assert.True(rehash.Items.Single(item => item.RelativePath == orphan.RelativePath).Success);

        var after = await env.Service.ScanAsync();
        Assert.DoesNotContain(after.CorruptedFiles, issue => issue.RelativePath == orphan.RelativePath);
        // 未被数据库引用这一点没有变化，仍是孤儿。
        Assert.Contains(after.OrphanFiles, issue => issue.RelativePath == orphan.RelativePath);
    }
}
