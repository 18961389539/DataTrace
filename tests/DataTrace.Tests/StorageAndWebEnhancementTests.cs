using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Backup;
using DataTrace.Application.Runtime;
using DataTrace.Contracts;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Storage;

namespace DataTrace.Tests;

public class BackupEncryptionTests
{
    private static BackupKeyRing CreateRing(int version = 1)
        => new([new BackupEncryptionKey(version, RandomNumberGenerator.GetBytes(32), DateTimeOffset.UtcNow)], version);

    [Fact]
    public async Task Encrypt_decrypt_roundtrip_for_multi_chunk_file()
    {
        using var workspace = new TempWorkspace();
        var plain = workspace.Path("plain.bin");
        var encrypted = workspace.Path("plain.bin.dtbe");
        var restored = workspace.Path("restored.bin");
        var bytes = RandomNumberGenerator.GetBytes(20_000);
        await File.WriteAllBytesAsync(plain, bytes);
        var ring = CreateRing();

        var descriptor = await BackupFileEncryption.EncryptFileAsync(plain, encrypted, ring, chunkSize: 4096, originalRelativePath: "plain.bin");
        Assert.Equal(1, descriptor.KeyVersion);
        Assert.Equal(bytes.LongLength, descriptor.PlaintextSize);
        Assert.False((await File.ReadAllBytesAsync(encrypted)).AsSpan().SequenceEqual(bytes));

        await BackupFileEncryption.DecryptFileAsync(encrypted, restored, ring, descriptor);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(restored));
    }

    [Fact]
    public async Task Decrypt_fails_when_key_version_missing_or_ciphertext_tampered()
    {
        using var workspace = new TempWorkspace();
        var plain = workspace.Path("plain.bin");
        var encrypted = workspace.Path("plain.bin.dtbe");
        await File.WriteAllBytesAsync(plain, RandomNumberGenerator.GetBytes(5000));
        var ring = CreateRing(1);
        var descriptor = await BackupFileEncryption.EncryptFileAsync(plain, encrypted, ring, chunkSize: 4096);

        var wrongRing = new BackupKeyRing([new BackupEncryptionKey(2, RandomNumberGenerator.GetBytes(32), DateTimeOffset.UtcNow)], 2);
        await Assert.ThrowsAsync<BackupEncryptionException>(() =>
            BackupFileEncryption.DecryptFileAsync(encrypted, workspace.Path("out.bin"), wrongRing, descriptor));

        // 篡改密文尾部标签
        var raw = await File.ReadAllBytesAsync(encrypted);
        raw[^5] ^= 0xFF;
        await File.WriteAllBytesAsync(encrypted, raw);
        await Assert.ThrowsAsync<BackupEncryptionException>(() =>
            BackupFileEncryption.DecryptFileAsync(encrypted, workspace.Path("out2.bin"), ring, descriptor));
    }

    [Fact]
    public async Task Key_ring_file_load_save_and_rotation_preserves_old_versions()
    {
        using var workspace = new TempWorkspace();
        var keyFile = workspace.Path("keys", "ring.json");
        var ringV1 = CreateRing(1);
        ringV1.SaveToFile(keyFile);
        var loadedV1 = BackupKeyRing.LoadFromFile(keyFile);
        Assert.Equal(1, loadedV1.CurrentVersion);
        Assert.True(loadedV1.HasKey(1));

        var plain = workspace.Path("a.bin");
        await File.WriteAllBytesAsync(plain, Encoding.UTF8.GetBytes("v1 data"));
        var encV1 = workspace.Path("a.bin.v1.dtbe");
        var descV1 = await BackupFileEncryption.EncryptFileAsync(plain, encV1, loadedV1);

        var rotated = loadedV1.Rotate();
        Assert.Equal(2, rotated.CurrentVersion);
        Assert.True(rotated.HasKey(1));
        Assert.True(rotated.HasKey(2));
        rotated.SaveToFile(keyFile);
        var reloaded = BackupKeyRing.LoadFromFile(keyFile);
        Assert.Equal(2, reloaded.CurrentVersion);

        // 新加密使用版本 2，旧版本文件仍可解密
        var encV2 = workspace.Path("a.bin.v2.dtbe");
        var descV2 = await BackupFileEncryption.EncryptFileAsync(plain, encV2, reloaded);
        Assert.Equal(2, descV2.KeyVersion);
        var restored = workspace.Path("a.out");
        await BackupFileEncryption.DecryptFileAsync(encV1, restored, reloaded, descV1);
        Assert.Equal("v1 data", await File.ReadAllTextAsync(restored));
    }

    [Fact]
    public async Task Backup_set_encryption_and_pre_restore_validation()
    {
        using var workspace = new TempWorkspace();
        var setDir = workspace.Path("set");
        Directory.CreateDirectory(Path.Combine(setDir, "runtime"));
        await File.WriteAllTextAsync(Path.Combine(setDir, "manifest.json"), "{\"formatVersion\":2}");
        await File.WriteAllBytesAsync(Path.Combine(setDir, "runtime", "data_202612.db"), RandomNumberGenerator.GetBytes(12_000));
        var ring = CreateRing(1);

        var manifest = await BackupFileEncryption.EncryptBackupSetAsync(setDir, ring, chunkSize: 4096, removePlaintext: true);
        Assert.Equal(2, manifest.Files.Count);
        Assert.False(File.Exists(Path.Combine(setDir, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(setDir, "manifest.json.dtbe")));
        Assert.True(File.Exists(Path.Combine(setDir, BackupFileEncryption.ManifestFileName)));

        var validated = await BackupFileEncryption.ValidateBackupSetAsync(setDir, ring);
        Assert.True(validated.Success, string.Join(";", validated.Errors));
        Assert.Equal(2, validated.VerifiedFiles);

        var wrongRing = CreateRing(9);
        var badValidate = await BackupFileEncryption.ValidateBackupSetAsync(setDir, wrongRing);
        Assert.False(badValidate.Success);
        Assert.Contains(badValidate.Errors, e => e.Contains("密钥版本", StringComparison.Ordinal));

        var restored = workspace.Path("restored");
        var restoredFiles = await BackupFileEncryption.DecryptBackupSetAsync(setDir, ring, restored);
        Assert.Contains("manifest.json", restoredFiles);
        Assert.Equal("{\"formatVersion\":2}", await File.ReadAllTextAsync(Path.Combine(restored, "manifest.json")));

        // 篡改加密文件后完整性校验必须失败
        var runtimeEncrypted = Path.Combine(setDir, "runtime", "data_202612.db.dtbe");
        var raw = await File.ReadAllBytesAsync(runtimeEncrypted);
        raw[^1] ^= 0x01;
        await File.WriteAllBytesAsync(runtimeEncrypted, raw);
        var tampered = await BackupFileEncryption.ValidateBackupSetAsync(setDir, ring);
        Assert.False(tampered.Success);
    }
}

public class RemoteBackupTests
{
    private sealed class FakeEndpoint : IRemoteBackupEndpoint
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int FailuresRemaining { get; set; }
        public Task UploadAsync(RemoteBackupTarget target, string relativePath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("模拟网络失败");
            }

            Files[relativePath] = content.ToArray();
            return Task.CompletedTask;
        }

        public Task<byte[]?> DownloadAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult(Files.TryGetValue(relativePath, out var bytes) ? bytes : null);

        public Task<bool> ExistsAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult(Files.ContainsKey(relativePath));

        public Task DeleteAsync(RemoteBackupTarget target, string relativePath, CancellationToken cancellationToken = default)
        {
            Files.Remove(relativePath);
            return Task.CompletedTask;
        }

        public Task<bool> ProbeAsync(RemoteBackupTarget target, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    [Fact]
    public async Task Local_offsite_directory_replicates_and_verifies_sha256()
    {
        using var workspace = new TempWorkspace();
        var setDir = workspace.Path("backup-set");
        Directory.CreateDirectory(Path.Combine(setDir, "runtime"));
        await File.WriteAllTextAsync(Path.Combine(setDir, "manifest.json"), "{\"a\":1}");
        await File.WriteAllBytesAsync(Path.Combine(setDir, "runtime", "data_202612.db"), RandomNumberGenerator.GetBytes(2048));
        var remoteRoot = workspace.Path("nas-mounted");
        var journal = workspace.Path("journal.jsonl");
        var replicator = new RemoteBackupReplicator([new LocalDirectoryRemoteTransport()], journal);
        var target = new RemoteBackupTarget("nas1", "车间NAS", RemoteBackupTargetKind.NasShare, remoteRoot);

        var results = await replicator.ReplicateAsync(setDir, [target]);
        Assert.Single(results);
        Assert.True(results[0].Success, results[0].Error);
        Assert.Equal(2, results[0].UploadedFiles);
        Assert.True(File.Exists(Path.Combine(remoteRoot, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(remoteRoot, "runtime", "data_202612.db")));
        Assert.Single(replicator.Journal);
        Assert.True(File.Exists(journal));
    }

    [Fact]
    public async Task Object_storage_transport_retries_and_uses_external_credential_reference()
    {
        using var workspace = new TempWorkspace();
        var setDir = workspace.Path("set");
        Directory.CreateDirectory(setDir);
        await File.WriteAllTextAsync(Path.Combine(setDir, "manifest.json"), "{}");
        var endpoint = new FakeEndpoint { FailuresRemaining = 1 };
        var replicator = new RemoteBackupReplicator([new EndpointRemoteTransport(RemoteBackupTargetKind.ObjectStorage, endpoint)]);
        var target = new RemoteBackupTarget(
            "s3", "对象存储", RemoteBackupTargetKind.ObjectStorage,
            "https://oss.example.test/bucket", CredentialReference: "env:DT_OSS_CREDENTIAL", MaxRetries: 2, RequireTls: true);

        Assert.Empty(RemoteBackupReplicator.ValidateTarget(target, workspace.Path("data")));
        var results = await replicator.ReplicateAsync(setDir, [target]);
        Assert.True(results[0].Success);
        Assert.Equal(2, results[0].Items.Single().Attempts);
        Assert.True(endpoint.Files.ContainsKey("manifest.json"));
    }

    [Fact]
    public void Same_drive_local_target_is_rejected_as_offsite()
    {
        using var workspace = new TempWorkspace();
        var dataRoot = workspace.Path("data");
        var sameDrive = workspace.Path("same-disk-backup");
        var target = new RemoteBackupTarget("local", "同盘目录", RemoteBackupTargetKind.OffsiteDirectory, sameDrive, Offsite: true);

        var errors = RemoteBackupReplicator.ValidateTarget(target, dataRoot);
        Assert.Contains(errors, e => e.Contains("同盘", StringComparison.Ordinal));
    }
}

public class SpoolQueueMaintenanceTests
{
    private static CollectSaveRequest BuildRequest(string serialNo)
    {
        var trigger = new DateTime(2026, 9, 19, 11, 0, 0, DateTimeKind.Local);
        return new CollectSaveRequest
        {
            MonthKey = "202609",
            Record = new CollectRecord
            {
                SerialNo = serialNo,
                PalletCode = "P001",
                StationId = 30,
                StationCode = "ST030",
                TriggerTime = trigger,
                CompleteTime = trigger.AddMilliseconds(100),
                DurationMs = 100,
                ResultCode = ResultCodes.Success,
                Judgement = Judgement.Ok,
                Products = [],
                TagValues = []
            }
        };
    }

    [Fact]
    public async Task Scan_quarantines_poison_and_corrupt_files_and_exports_failure_list()
    {
        using var workspace = new TempWorkspace();
        var spoolRoot = workspace.Path("spool");
        var store = new FileSpoolStore(spoolRoot);
        var poisonName = await store.SaveAsync(BuildRequest("SN-POISON"));
        await store.NoteFailureAsync(poisonName, "PLC 不可达");
        await store.NoteFailureAsync(poisonName, "PLC 不可达");
        var goodName = await store.SaveAsync(BuildRequest("SN-GOOD"));
        var corruptName = "corrupt.spool.json";
        await File.WriteAllTextAsync(Path.Combine(spoolRoot, corruptName), "{not valid json");

        var service = new SpoolQueueMaintenanceService(spoolRoot, store, new SpoolMaintenancePolicy(MaxFailureCount: 2));
        var report = await service.ScanAndQuarantineAsync();

        Assert.Equal(1, report.PendingEntries);
        Assert.Equal(2, report.QuarantinedThisRun);
        Assert.Contains(report.Quarantined, q => q.FileName == poisonName && q.Kind == SpoolQuarantineKind.PoisonPill);
        Assert.Contains(report.Quarantined, q => q.FileName == corruptName && q.Kind == SpoolQuarantineKind.CorruptFile);
        Assert.False(File.Exists(Path.Combine(spoolRoot, poisonName)));
        Assert.False(File.Exists(Path.Combine(spoolRoot, corruptName)));
        Assert.NotEmpty(service.ListQuarantined());
        Assert.Contains(report.Alerts, a => a.Kind == "SpoolPoisonPillQuarantined");

        var csv = workspace.Path("failures.csv");
        await service.ExportFailureListAsync(csv);
        var text = await File.ReadAllTextAsync(csv);
        Assert.Contains("FileName,CreatedAt", text);
        Assert.Contains("QUARANTINED", text);
        Assert.Contains(poisonName, text);

        // 正常条目仍可手动重放，成功后被删除
        var replay = await service.ReplayAsync(goodName, (_, _) => Task.CompletedTask);
        Assert.True(replay.Success);
        Assert.False(File.Exists(Path.Combine(spoolRoot, goodName)));
    }

    [Fact]
    public async Task Manual_replay_failure_reaching_limit_quarantines_and_manual_delete_works()
    {
        using var workspace = new TempWorkspace();
        var spoolRoot = workspace.Path("spool");
        var store = new FileSpoolStore(spoolRoot);
        var service = new SpoolQueueMaintenanceService(spoolRoot, store, new SpoolMaintenancePolicy(MaxFailureCount: 2));
        var failingName = await store.SaveAsync(BuildRequest("SN-FAIL"));
        var deleteName = await store.SaveAsync(BuildRequest("SN-DEL"));

        var first = await service.ReplayAsync(failingName, (_, _) => throw new IOException("模拟写库失败"));
        Assert.False(first.Success);
        Assert.False(first.Quarantined);
        Assert.Equal(1, first.Attempts);

        var second = await service.ReplayAsync(failingName, (_, _) => throw new IOException("模拟写库失败"));
        Assert.False(second.Success);
        Assert.True(second.Quarantined);
        Assert.Equal(2, second.Attempts);
        Assert.False(File.Exists(Path.Combine(spoolRoot, failingName)));

        Assert.True(await service.DeleteAsync(deleteName));
        Assert.False(File.Exists(Path.Combine(spoolRoot, deleteName)));
    }
}

public class RetentionPreviewTests
{
    [Fact]
    public void Preview_lists_expired_items_protected_references_and_estimated_space()
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Path("data");
        Directory.CreateDirectory(Path.Combine(root, "runtime"));
        Directory.CreateDirectory(Path.Combine(root, "curves", "2019", "01"));
        Directory.CreateDirectory(Path.Combine(root, "curves", "2019", "02"));
        Directory.CreateDirectory(Path.Combine(root, "archive", "2019", "01"));
        Directory.CreateDirectory(Path.Combine(root, "archive", "2019", "03"));
        Directory.CreateDirectory(Path.Combine(root, "audit-archive", "2019-01"));
        Directory.CreateDirectory(Path.Combine(root, "curves", "2026", "11"));

        File.WriteAllBytes(Path.Combine(root, "runtime", "data_201901.db"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(root, "runtime", "data_201902.db"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(root, "curves", "2019", "01", "a.curve"), new byte[100]);
        File.WriteAllBytes(Path.Combine(root, "curves", "2019", "02", "b.curve"), new byte[200]);
        File.WriteAllBytes(Path.Combine(root, "archive", "2019", "01", "a.json"), new byte[300]);
        File.WriteAllBytes(Path.Combine(root, "archive", "2019", "03", "protected.json"), new byte[400]);
        File.WriteAllBytes(Path.Combine(root, "audit-archive", "2019-01", "audit.jsonl"), new byte[500]);
        File.WriteAllBytes(Path.Combine(root, "curves", "2026", "11", "fresh.curve"), new byte[600]);

        var service = new RetentionPreviewService(root);
        var report = service.Preview(new RetentionPreviewOptions
        {
            RetentionDays = 365,
            NowUtc = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero),
            ProtectedMonths = ["2019-02"],
            ProtectedPaths = ["protected.json"]
        });

        Assert.Contains(report.MonthsToDelete, m => m.MonthKey == "2019-01" && m.SizeBytes == 1024);
        Assert.DoesNotContain(report.MonthsToDelete, m => m.MonthKey == "2019-02");
        Assert.Contains(report.CurvesToDelete, c => c.MonthKey == "2019-01");
        Assert.DoesNotContain(report.CurvesToDelete, c => c.MonthKey == "2019-02");
        Assert.Contains(report.ArchivesToDelete, a => a.Kind == RetentionItemKind.Archive && a.MonthKey == "2019-01");
        Assert.Contains(report.ArchivesToDelete, a => a.Kind == RetentionItemKind.AuditArchive && a.MonthKey == "2019-01");
        Assert.DoesNotContain(report.ArchivesToDelete, a => a.MonthKey == "2019-03");
        Assert.Contains(report.ReferencedSkipped, p => p.MonthKey == "2019-02" && p.Kind == RetentionItemKind.MonthDatabase);
        Assert.Contains(report.ReferencedSkipped, p => p.Kind == RetentionItemKind.Curves && p.MonthKey == "2019-02");
        Assert.Contains(report.ReferencedSkipped, p => p.Reason.Contains("被引用", StringComparison.Ordinal));
        Assert.Equal(1024 + 100 + 300 + 500, report.EstimatedFreedBytes);
        Assert.True(report.EstimatedDuration > TimeSpan.Zero);
    }
}

public class RestoreDrillTrendTests
{
    [Fact]
    public void Trend_summarizes_rpo_rto_backup_size_and_failure()
    {
        var now = DateTimeOffset.UtcNow;
        var reports = new[]
        {
            new RestoreDrillReport { Success = true, StartedAt = now.AddHours(-4), RtoSeconds = 10, RpoSeconds = 100, BackupSizeBytes = 1000, BackupFileCount = 3 },
            new RestoreDrillReport { Success = false, StartedAt = now.AddHours(-2), RtoSeconds = 30, RpoSeconds = 300, BackupSizeBytes = 2000, BackupFileCount = 4, FailureReason = "健康检查失败" }
        };

        var trend = RestoreDrillTrendCalculator.FromReports(reports);
        Assert.Equal(2, trend.DrillCount);
        Assert.Equal(1, trend.SuccessCount);
        Assert.Equal(0.5, trend.SuccessRate);
        Assert.Equal(20, trend.AverageRtoSeconds);
        Assert.Equal(30, trend.MaxRtoSeconds);
        Assert.Equal(200, trend.AverageRpoSeconds);
        Assert.Equal(300, trend.MaxRpoSeconds);
        Assert.Equal(2000, trend.LatestBackupSizeBytes);
        Assert.Equal("健康检查失败", trend.LatestFailureReason);
        Assert.Equal(300, trend.DataLossWindowSeconds);
    }
}

