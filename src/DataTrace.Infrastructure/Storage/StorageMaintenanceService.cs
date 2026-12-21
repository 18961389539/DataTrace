using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 文件存储维护：对齐磁盘文件、数据库引用与清单，提供孤儿/缺失/损坏扫描和人工修复动作。
/// </summary>
public sealed class StorageMaintenanceService : IStorageMaintenanceService
{
    private readonly DataRootPaths _paths;
    private readonly RuntimeDbFactory _runtime;
    private readonly StorageCapacityOptions _capacity;
    private readonly IDataMaintenanceBarrier? _barrier;
    private readonly IDbContextFactory<ConfigDbContext>? _configFactory;
    private readonly RootContext[] _roots;

    public StorageMaintenanceService(
        DataRootPaths paths,
        RuntimeDbFactory runtime,
        StorageCapacityOptions? capacity = null,
        IDataMaintenanceBarrier? barrier = null,
        IDbContextFactory<ConfigDbContext>? configFactory = null)
    {
        _paths = paths;
        _runtime = runtime;
        _capacity = (capacity ?? new StorageCapacityOptions()).Normalize();
        _barrier = barrier;
        _configFactory = configFactory;
        _roots =
        [
            new RootContext(StorageFileKind.Curve, paths.CurvesDirectory, _capacity.MaxCurveTotalBytes),
            new RootContext(StorageFileKind.Archive, paths.ArchiveDirectory, _capacity.MaxArchiveTotalBytes),
            new RootContext(StorageFileKind.Spool, paths.SpoolDirectory, _capacity.MaxSpoolTotalBytes)
        ];
    }

    public Task<StorageScanReport> ScanAsync(CancellationToken cancellationToken = default)
        => ScanCoreAsync(persistManifest: true, cancellationToken);

    public Task<StorageScanReport> ScanReadOnlyAsync(CancellationToken cancellationToken = default)
        => ScanCoreAsync(persistManifest: false, cancellationToken);

    private async Task<StorageScanReport> ScanCoreAsync(bool persistManifest, CancellationToken cancellationToken)
    {
        var (references, databaseIssues) = await CollectDatabaseReferencesAsync(!persistManifest, cancellationToken).ConfigureAwait(false);
        var orphanFiles = new List<StorageFileIssue>();
        var missingFiles = new List<StorageFileIssue>();
        var corruptedFiles = new List<StorageFileIssue>();
        var temporaryFiles = new List<StorageFileIssue>();
        var roots = new List<StorageRootUsage>();

        foreach (var root in _roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (persistManifest)
            {
                Directory.CreateDirectory(root.Path);
            }

            var manifest = new StorageManifestStore(root.Path, root.Kind);
            var manifestEntries = await manifest.LoadAsync(cancellationToken).ConfigureAwait(false);
            var dbRefs = references[root.Kind];
            var diskFiles = new List<DiskFile>();
            var spoolPayloadNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in EnumerateRootFiles(root, temporaryFiles))
            {
                diskFiles.Add(file);
                if (root.Kind == StorageFileKind.Spool)
                {
                    spoolPayloadNames.Add(file.RelativePath);
                }
            }

            if (root.Kind == StorageFileKind.Spool)
            {
                CollectOrphanSpoolSidecars(root, spoolPayloadNames, orphanFiles);
            }

            var presentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var file in diskFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                presentPaths.Add(file.RelativePath);
                totalBytes += file.SizeBytes;
                manifestEntries.TryGetValue(file.RelativePath, out var manifestEntry);
                StorageHash hash;
                try
                {
                    hash = await StorageIo.ComputeHashAsync(file.FullPath, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    corruptedFiles.Add(new StorageFileIssue(
                        root.Kind, file.RelativePath, manifestEntry?.BusinessKey, $"文件无法读取：{ex.Message}"));
                    UpsertManifest(manifestEntries, root.Kind, file.RelativePath, file.SizeBytes, 0, "", StorageConsistencyState.Corrupted, manifestEntry);
                    continue;
                }

                dbRefs.TryGetValue(file.RelativePath, out var dbRef);
                var reasons = new List<string>();
                string? expectedSha = null;

                if (!string.IsNullOrWhiteSpace(manifestEntry?.Sha256)
                    && !string.Equals(manifestEntry.Sha256, hash.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    reasons.Add("SHA-256 与清单初始值不一致");
                    expectedSha = manifestEntry.Sha256;
                }

                if (dbRef is not null)
                {
                    if (dbRef.Crc32 != 0 && dbRef.Crc32 != hash.Crc32)
                    {
                        reasons.Add("CRC32 与数据库记录不一致");
                    }

                    if (dbRef.SizeBytes > 0 && dbRef.SizeBytes != hash.SizeBytes)
                    {
                        reasons.Add("文件大小与数据库记录不一致");
                    }
                }

                if (root.Kind == StorageFileKind.Spool)
                {
                    var error = await ValidateSpoolPayloadAsync(file.FullPath, cancellationToken).ConfigureAwait(false);
                    if (error is not null)
                    {
                        reasons.Add(error);
                    }
                }

                if (reasons.Count > 0)
                {
                    var businessKey = dbRef?.BusinessKey ?? manifestEntry?.BusinessKey;
                    corruptedFiles.Add(new StorageFileIssue(
                        root.Kind,
                        file.RelativePath,
                        businessKey,
                        string.Join("；", reasons),
                        expectedSha,
                        hash.Sha256,
                        dbRef?.SizeBytes,
                        hash.SizeBytes));
                    if (manifestEntry is null)
                    {
                        manifestEntries[file.RelativePath] = new StorageFileManifestEntry(
                            file.RelativePath,
                            root.Kind,
                            businessKey ?? "",
                            file.LastWriteTime,
                            hash.SizeBytes,
                            hash.Crc32,
                            hash.Sha256,
                            StorageConsistencyState.Corrupted,
                            DateTime.Now);
                    }
                    else
                    {
                        manifestEntries[file.RelativePath] = manifestEntry with
                        {
                            State = StorageConsistencyState.Corrupted,
                            UpdatedAt = DateTime.Now
                        };
                    }

                    continue;
                }

                if (root.Kind == StorageFileKind.Spool)
                {
                    manifestEntries[file.RelativePath] = BuildManifestEntry(
                        root.Kind, file, hash, manifestEntry, dbRef, StorageConsistencyState.Pending);
                    continue;
                }

                if (dbRef is null)
                {
                    orphanFiles.Add(new StorageFileIssue(
                        root.Kind,
                        file.RelativePath,
                        manifestEntry?.BusinessKey,
                        "数据库中没有对应记录引用此文件"));
                    manifestEntries[file.RelativePath] = BuildManifestEntry(
                        root.Kind, file, hash, manifestEntry, null, StorageConsistencyState.Orphaned);
                    continue;
                }

                manifestEntries[file.RelativePath] = BuildManifestEntry(
                    root.Kind, file, hash, manifestEntry, dbRef, StorageConsistencyState.Committed);
            }

            // 数据库有记录但磁盘缺失。
            foreach (var pair in dbRefs)
            {
                if (presentPaths.Contains(pair.Key))
                {
                    continue;
                }

                var dbRef = pair.Value;
                missingFiles.Add(new StorageFileIssue(
                    root.Kind,
                    pair.Key,
                    dbRef.BusinessKey,
                    "数据库记录引用的文件不存在",
                    ExpectedSize: dbRef.SizeBytes > 0 ? dbRef.SizeBytes : null));
                if (manifestEntries.TryGetValue(pair.Key, out var existing))
                {
                    manifestEntries[pair.Key] = existing with
                    {
                        State = StorageConsistencyState.Missing,
                        UpdatedAt = DateTime.Now
                    };
                }
                else
                {
                    manifestEntries[pair.Key] = new StorageFileManifestEntry(
                        pair.Key,
                        root.Kind,
                        dbRef.BusinessKey,
                        DateTime.Now,
                        dbRef.SizeBytes,
                        dbRef.Crc32,
                        "",
                        StorageConsistencyState.Missing,
                        DateTime.Now);
                }
            }

            // 清单登记但磁盘没有、数据库也没有引用的残留条目。
            foreach (var pair in manifestEntries)
            {
                if (pair.Value.State == StorageConsistencyState.Quarantined
                    || presentPaths.Contains(pair.Key)
                    || dbRefs.ContainsKey(pair.Key))
                {
                    continue;
                }

                if (pair.Value.State != StorageConsistencyState.Missing)
                {
                    manifestEntries[pair.Key] = pair.Value with
                    {
                        State = StorageConsistencyState.Missing,
                        UpdatedAt = DateTime.Now
                    };
                }

                missingFiles.Add(new StorageFileIssue(
                    root.Kind,
                    pair.Key,
                    pair.Value.BusinessKey,
                    "清单记录的文件不存在"));
            }

            if (persistManifest)
            {
                try
                {
                    await manifest.SaveAsync(manifestEntries, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            roots.Add(new StorageRootUsage(root.Kind, diskFiles.Count, totalBytes, root.TotalLimitBytes));
        }

        return new StorageScanReport
        {
            ScannedAt = DateTime.Now,
            OrphanFiles = orphanFiles,
            MissingFiles = missingFiles,
            CorruptedFiles = corruptedFiles,
            TemporaryFiles = temporaryFiles,
            DatabaseIssues = databaseIssues,
            Roots = roots
        };
    }

    public async Task<StorageRepairResult> RepairAsync(StorageRepairRequest request, CancellationToken cancellationToken = default)
    {
        IAsyncDisposable? lease = null;
        if (_barrier is not null)
        {
            lease = await _barrier.EnterWriteAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return request.Action switch
            {
                StorageRepairAction.PurgeTemporaryFiles => await PurgeTemporaryFilesAsync(request, cancellationToken).ConfigureAwait(false),
                StorageRepairAction.DeleteOrphan => await QuarantineOrDeleteAsync(request, corrupted: false, delete: true, cancellationToken).ConfigureAwait(false),
                StorageRepairAction.QuarantineOrphan => await QuarantineOrDeleteAsync(request, corrupted: false, delete: false, cancellationToken).ConfigureAwait(false),
                StorageRepairAction.QuarantineCorrupted => await QuarantineOrDeleteAsync(request, corrupted: true, delete: false, cancellationToken).ConfigureAwait(false),
                StorageRepairAction.RehashManifest => await RehashManifestAsync(request, cancellationToken).ConfigureAwait(false),
                _ => new StorageRepairResult()
            };
        }
        finally
        {
            if (lease is not null)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<StorageRepairResult> PurgeTemporaryFilesAsync(
        StorageRepairRequest request,
        CancellationToken cancellationToken)
    {
        var scan = await ScanAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<StorageRepairItem>();
        foreach (var issue in Filter(scan.TemporaryFiles, request.RelativePaths))
        {
            var root = RootFor(issue.Kind);
            var full = StorageIo.ResolveUnderRoot(root.Path, issue.RelativePath);
            if (request.DryRun)
            {
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, true, true, "将删除临时文件"));
                continue;
            }

            try
            {
                if (File.Exists(full))
                {
                    File.Delete(full);
                }

                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, true, false, "临时文件已删除"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, false, false, $"删除失败：{ex.Message}"));
            }
        }

        return new StorageRepairResult { Items = items };
    }

    private async Task<StorageRepairResult> QuarantineOrDeleteAsync(
        StorageRepairRequest request,
        bool corrupted,
        bool delete,
        CancellationToken cancellationToken)
    {
        var scan = await ScanAsync(cancellationToken).ConfigureAwait(false);
        var source = corrupted ? scan.CorruptedFiles : scan.OrphanFiles;
        var targets = Filter(source, request.RelativePaths).ToList();
        var items = new List<StorageRepairItem>();
        var protectedPaths = new List<string>();
        string? cleanupManifestPath = null;

        // 自动删除前先核实补传队列与质量事件证据，并生成待删清单。
        var protectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (delete && !request.DryRun && targets.Count > 0)
        {
            foreach (var issue in targets)
            {
                if (await IsProtectedByReplayOrEvidenceAsync(issue, cancellationToken).ConfigureAwait(false))
                {
                    protectedSet.Add(issue.RelativePath);
                    protectedPaths.Add(issue.RelativePath);
                }
            }

            cleanupManifestPath = await WriteCleanupManifestAsync(targets, protectedSet, cancellationToken).ConfigureAwait(false);
        }

        foreach (var issue in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = RootFor(issue.Kind);
            string full;
            try
            {
                full = StorageIo.ResolveUnderRoot(root.Path, issue.RelativePath);
            }
            catch (InvalidDataException ex)
            {
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, false, request.DryRun, ex.Message));
                continue;
            }

            if (!File.Exists(full))
            {
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, false, request.DryRun, "文件已不存在"));
                continue;
            }

            if (delete && protectedSet.Contains(issue.RelativePath))
            {
                items.Add(new StorageRepairItem(
                    issue.Kind,
                    issue.RelativePath,
                    request.Action,
                    false,
                    false,
                    "补传队列或质量事件证据仍引用该文件，已保护未删除"));
                continue;
            }

            if (request.DryRun)
            {
                var message = delete ? "将永久删除孤儿文件" : corrupted ? "将把损坏文件移入隔离目录" : "将把孤儿文件移入隔离目录";
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, true, true, message));
                continue;
            }

            try
            {
                var tracked = issue.Kind is StorageFileKind.Curve or StorageFileKind.Archive or StorageFileKind.Spool;
                StorageUsageLedger? ledger = null;
                long fileBytes = new FileInfo(full).Length;
                if (tracked)
                {
                    ledger = new StorageUsageLedger(root.Path, root.Kind, root.TotalLimitBytes, _capacity.MinFreeDiskBytes);
                    await ledger.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
                }

                if (delete)
                {
                    File.Delete(full);
                }
                else
                {
                    var bucket = corrupted ? "corrupted" : "orphan";
                    var destinationBase = Path.Combine(root.Path, "_quarantine", bucket, DateTime.Now.ToString("yyyyMMdd_HHmmss"), issue.RelativePath);
                    var destination = StorageIo.AvailablePath(destinationBase);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Move(full, destination, overwrite: false);
                }

                if (ledger is not null)
                {
                    await ledger.AdjustDeleteAsync(fileBytes, fileBytes > 0 ? 1 : 0, cancellationToken).ConfigureAwait(false);
                }

                var manifest = new StorageManifestStore(root.Path, issue.Kind);
                await manifest.RemoveAsync(issue.RelativePath, cancellationToken).ConfigureAwait(false);
                var successMessage = delete ? "孤儿文件已删除" : corrupted ? "损坏文件已移入隔离目录" : "孤儿文件已移入隔离目录";
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, true, false, successMessage));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                items.Add(new StorageRepairItem(issue.Kind, issue.RelativePath, request.Action, false, false, $"处理失败：{ex.Message}"));
            }
        }

        // 请求中指定、但扫描结果里不存在的路径如实报告失败，避免人工误以为已处理。
        if (request.RelativePaths is { Count: > 0 } requested)
        {
            foreach (var path in requested)
            {
                var normalized = StorageIo.NormalizeRelativePath(path);
                if (!targets.Any(issue => string.Equals(issue.RelativePath, normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    items.Add(new StorageRepairItem(
                        StorageFileKind.Curve,
                        normalized,
                        request.Action,
                        false,
                        request.DryRun,
                        corrupted ? "该文件不在损坏文件清单中" : "该文件不在孤儿文件清单中"));
                }
            }
        }

        return new StorageRepairResult
        {
            Items = items,
            CleanupManifestPath = cleanupManifestPath,
            ProtectedPaths = protectedPaths
        };
    }

    private async Task<bool> IsProtectedByReplayOrEvidenceAsync(
        StorageFileIssue issue,
        CancellationToken cancellationToken)
    {
        var tokens = ExtractBusinessTokens(issue);
        if (tokens.Count == 0)
        {
            return false;
        }

        // 1) 补传队列中仍存在引用该文件/托盘的待补传载荷。
        var spoolDir = _paths.SpoolDirectory;
        if (Directory.Exists(spoolDir))
        {
            foreach (var file in Directory.EnumerateFiles(spoolDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var text = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
                    if (tokens.Any(token => text.Contains(token, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        // 2) 质量事件证据仍引用该序列号/托盘码。
        if (_configFactory is not null)
        {
            try
            {
                await using var db = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                if (await db.QualityIncidentEvidence.AsNoTracking()
                        .AnyAsync(evidence => tokens.Contains(evidence.SerialNo) || tokens.Contains(evidence.PalletCode), cancellationToken)
                        .ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
            }
        }

        return false;
    }

    private static HashSet<string> ExtractBusinessTokens(StorageFileIssue issue)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(issue.BusinessKey))
        {
            var first = issue.BusinessKey.Split('|', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first))
            {
                tokens.Add(first);
            }
        }

        var fileName = Path.GetFileNameWithoutExtension(issue.RelativePath);
        foreach (var part in fileName.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length >= 3)
            {
                tokens.Add(part);
            }
        }

        return tokens;
    }

    private async Task<string?> WriteCleanupManifestAsync(
        IReadOnlyList<StorageFileIssue> targets,
        HashSet<string> protectedSet,
        CancellationToken cancellationToken)
    {
        try
        {
            var metaDir = Path.Combine(_paths.Root, "_meta");
            Directory.CreateDirectory(metaDir);
            var path = Path.Combine(metaDir, $"deletion-manifest-{DateTime.Now:yyyyMMddHHmmssfff}.json");
            var payload = targets.Select(issue => new
            {
                Kind = issue.Kind.ToString(),
                issue.RelativePath,
                issue.BusinessKey,
                issue.Reason,
                Protected = protectedSet.Contains(issue.RelativePath)
            }).ToList();
            await File.WriteAllTextAsync(
                path,
                JsonSerializer.Serialize(new
                {
                    GeneratedAt = DateTime.Now,
                    Targets = payload
                }, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<StorageRepairResult> RehashManifestAsync(
        StorageRepairRequest request,
        CancellationToken cancellationToken)
    {
        var scan = await ScanAsync(cancellationToken).ConfigureAwait(false);
        var orphanSet = scan.OrphanFiles
            .Select(issue => $"{issue.Kind}:{issue.RelativePath}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = new List<StorageRepairItem>();

        foreach (var root in _roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = new StorageManifestStore(root.Path, root.Kind);
            var entries = await manifest.LoadAsync(cancellationToken).ConfigureAwait(false);
            var changed = false;
            foreach (var file in EnumerateBusinessFilesOnly(root, cancellationToken))
            {
                if (!MatchesFilter(request.RelativePaths, file.RelativePath))
                {
                    continue;
                }

                try
                {
                    var hash = await StorageIo.ComputeHashAsync(file.FullPath, cancellationToken).ConfigureAwait(false);
                    entries.TryGetValue(file.RelativePath, out var existing);
                    var isOrphan = orphanSet.Contains($"{root.Kind}:{file.RelativePath}");
                    var state = root.Kind == StorageFileKind.Spool
                        ? StorageConsistencyState.Pending
                        : isOrphan ? StorageConsistencyState.Orphaned : StorageConsistencyState.Committed;
                    entries[file.RelativePath] = BuildManifestEntry(root.Kind, file, hash, existing, null, state);
                    changed = true;
                    items.Add(new StorageRepairItem(
                        root.Kind,
                        file.RelativePath,
                        request.Action,
                        true,
                        request.DryRun,
                        request.DryRun ? $"将刷新清单哈希（{hash.Sha256[..12]}…）" : "清单哈希已刷新"));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    items.Add(new StorageRepairItem(root.Kind, file.RelativePath, request.Action, false, request.DryRun, $"计算哈希失败：{ex.Message}"));
                }
            }

            if (changed && !request.DryRun)
            {
                try
                {
                    await manifest.SaveAsync(entries, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    items.Add(new StorageRepairItem(root.Kind, "", request.Action, false, false, $"清单保存失败：{ex.Message}"));
                }
            }
        }

        return new StorageRepairResult { Items = items };
    }

    private IEnumerable<DiskFile> EnumerateBusinessFilesOnly(RootContext root, CancellationToken cancellationToken)
    {
        var sink = new List<StorageFileIssue>();
        return EnumerateRootFiles(root, sink);
    }

    private async Task<(Dictionary<StorageFileKind, Dictionary<string, DbReference>> References, List<string> Issues)>
        CollectDatabaseReferencesAsync(bool readOnly, CancellationToken cancellationToken)
    {
        var references = new Dictionary<StorageFileKind, Dictionary<string, DbReference>>
        {
            [StorageFileKind.Curve] = new(StringComparer.OrdinalIgnoreCase),
            [StorageFileKind.Archive] = new(StringComparer.OrdinalIgnoreCase),
            [StorageFileKind.Spool] = new(StringComparer.OrdinalIgnoreCase)
        };
        var issues = new List<string>();

        foreach (var monthKey in _runtime.ListMonthKeys())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (readOnly)
                {
                    await CollectDatabaseReferencesReadOnlyAsync(monthKey, references, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await using var db = _runtime.Open(monthKey);
                var curves = await db.CurveRecords.AsNoTracking()
                    .Select(record => new { record.RelativePath, record.FileSize, record.Crc32 })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var curve in curves)
                {
                    var path = NormalizeReference(curve.RelativePath);
                    if (path.Length == 0)
                    {
                        continue;
                    }

                    references[StorageFileKind.Curve].TryAdd(
                        path,
                        new DbReference(path, "", curve.FileSize, curve.Crc32));
                }

                var archives = await db.CollectRecords.AsNoTracking()
                    .Where(record => record.ArchivePath != "")
                    .Select(record => new { record.ArchivePath, record.ArchiveFileSize, record.ArchiveCrc32, record.SerialNo })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var archive in archives)
                {
                    var path = NormalizeReference(archive.ArchivePath);
                    if (path.Length == 0)
                    {
                        continue;
                    }

                    references[StorageFileKind.Archive].TryAdd(
                        path,
                        new DbReference(path, archive.SerialNo ?? "", archive.ArchiveFileSize, archive.ArchiveCrc32));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                issues.Add($"月库 {monthKey} 无法读取：{ex.Message}");
            }
        }

        return (references, issues);
    }

    /// <summary>只读一致性检查不打开 EF 迁移路径，避免老月库在检查时被升级或改写。</summary>
    private async Task CollectDatabaseReferencesReadOnlyAsync(
        string monthKey,
        Dictionary<StorageFileKind, Dictionary<string, DbReference>> references,
        CancellationToken cancellationToken)
    {
        var path = _runtime.GetPath(monthKey);
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        async Task<bool> TableExistsAsync(string table)
        {
            await using var check = connection.CreateCommand();
            check.CommandText = """SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name""";
            check.Parameters.AddWithValue("$name", table);
            return Convert.ToInt64(await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0) > 0;
        }

        if (await TableExistsAsync("CurveRecords").ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """SELECT "RelativePath", "FileSize", "Crc32" FROM "CurveRecords" """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }

                var referencePath = NormalizeReference(reader.GetString(0));
                if (referencePath.Length == 0)
                {
                    continue;
                }

                var size = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                var crc = reader.IsDBNull(2) ? 0 : unchecked((uint)reader.GetInt64(2));
                references[StorageFileKind.Curve].TryAdd(referencePath, new DbReference(referencePath, "", size, crc));
            }
        }

        if (await TableExistsAsync("CollectRecords").ConfigureAwait(false))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """SELECT "ArchivePath", "ArchiveFileSize", "ArchiveCrc32", "SerialNo" FROM "CollectRecords" """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }

                var referencePath = NormalizeReference(reader.GetString(0));
                if (referencePath.Length == 0)
                {
                    continue;
                }

                var size = reader.IsDBNull(1) ? 0 : reader.GetInt64(1);
                var crc = reader.IsDBNull(2) ? 0 : unchecked((uint)reader.GetInt64(2));
                var serial = reader.IsDBNull(3) ? "" : reader.GetString(3);
                references[StorageFileKind.Archive].TryAdd(referencePath, new DbReference(referencePath, serial, size, crc));
            }
        }
    }

    private IEnumerable<DiskFile> EnumerateRootFiles(RootContext root, List<StorageFileIssue> temporaryFiles)
    {
        if (!Directory.Exists(root.Path))
        {
            yield break;
        }

        foreach (var full in Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories))
        {
            var relative = StorageIo.NormalizeRelativePath(Path.GetRelativePath(root.Path, full));
            if (relative.Equals("_meta", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("_meta/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("_quarantine/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("quarantine/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                long size = 0;
                try
                {
                    size = new FileInfo(full).Length;
                }
                catch (IOException)
                {
                }

                temporaryFiles.Add(new StorageFileIssue(root.Kind, relative, null, "中断写入遗留的临时文件", ActualSize: size));
                continue;
            }

            var isBusiness = root.Kind switch
            {
                StorageFileKind.Curve => relative.EndsWith(".curve", StringComparison.OrdinalIgnoreCase),
                StorageFileKind.Archive => relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase),
                StorageFileKind.Spool => !relative.Contains('/') && relative.EndsWith(".spool.json", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (!isBusiness)
            {
                continue;
            }

            var info = new FileInfo(full);
            if (!info.Exists)
            {
                continue;
            }

            yield return new DiskFile(full, relative, info.Length, info.LastWriteTime);
        }
    }

    private static void CollectOrphanSpoolSidecars(
        RootContext root,
        HashSet<string> payloadNames,
        List<StorageFileIssue> orphanFiles)
    {
        if (!Directory.Exists(root.Path))
        {
            return;
        }

        foreach (var full in Directory.GetFiles(root.Path, "*.err.json", SearchOption.TopDirectoryOnly))
        {
            var fileName = Path.GetFileName(full);
            var payloadName = fileName[..^".err.json".Length];
            if (!payloadNames.Contains(payloadName))
            {
                orphanFiles.Add(new StorageFileIssue(
                    StorageFileKind.Spool,
                    fileName,
                    null,
                    "失败原因旁车没有对应的补传文件"));
            }
        }
    }

    private static async Task<string?> ValidateSpoolPayloadAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("Record", out _)
                || !document.RootElement.TryGetProperty("MonthKey", out _))
            {
                return "补传缓存缺少必要字段";
            }

            return null;
        }
        catch (JsonException)
        {
            return "补传缓存 JSON 无法解析";
        }
        catch (IOException ex)
        {
            return $"补传缓存无法读取：{ex.Message}";
        }
    }

    private static StorageFileManifestEntry BuildManifestEntry(
        StorageFileKind kind,
        DiskFile file,
        StorageHash hash,
        StorageFileManifestEntry? existing,
        DbReference? dbRef,
        StorageConsistencyState state)
    {
        var businessKey = !string.IsNullOrWhiteSpace(dbRef?.BusinessKey)
            ? dbRef!.BusinessKey
            : existing?.BusinessKey ?? "";
        return new StorageFileManifestEntry(
            file.RelativePath,
            kind,
            businessKey,
            existing?.Timestamp ?? file.LastWriteTime,
            hash.SizeBytes,
            hash.Crc32,
            hash.Sha256,
            state,
            DateTime.Now);
    }

    private static void UpsertManifest(
        Dictionary<string, StorageFileManifestEntry> entries,
        StorageFileKind kind,
        string relativePath,
        long size,
        uint crc,
        string sha256,
        StorageConsistencyState state,
        StorageFileManifestEntry? existing)
    {
        if (existing is null)
        {
            entries[relativePath] = new StorageFileManifestEntry(
                relativePath, kind, "", DateTime.Now, size, crc, sha256, state, DateTime.Now);
        }
        else
        {
            entries[relativePath] = existing with { State = state, UpdatedAt = DateTime.Now };
        }
    }

    private RootContext RootFor(StorageFileKind kind)
        => _roots.First(root => root.Kind == kind);

    private static IEnumerable<StorageFileIssue> Filter(
        IReadOnlyList<StorageFileIssue> issues,
        IReadOnlyList<string>? relativePaths)
    {
        if (relativePaths is null or { Count: 0 })
        {
            return issues;
        }

        var wanted = relativePaths
            .Select(StorageIo.NormalizeRelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return issues.Where(issue => wanted.Contains(issue.RelativePath));
    }

    private static bool MatchesFilter(IReadOnlyList<string>? relativePaths, string relativePath)
    {
        if (relativePaths is null or { Count: 0 })
        {
            return true;
        }

        return relativePaths.Any(path =>
            string.Equals(StorageIo.NormalizeRelativePath(path), relativePath, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeReference(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        return StorageIo.NormalizeRelativePath(path.Trim());
    }

    private sealed record RootContext(StorageFileKind Kind, string Path, long TotalLimitBytes);

    private sealed record DiskFile(string FullPath, string RelativePath, long SizeBytes, DateTime LastWriteTime);

    private sealed record DbReference(string RelativePath, string BusinessKey, long SizeBytes, uint Crc32);
}
