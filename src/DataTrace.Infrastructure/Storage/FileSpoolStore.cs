using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Operations;
using DataTrace.Infrastructure.Persistence;

namespace DataTrace.Infrastructure.Storage;

public sealed class FileSpoolStore : ISpoolStore, IStorageUsageStore
{
    private const string PayloadSuffix = ".spool.json";
    private const string SidecarSuffix = ".spool.json.err.json";
    public const long DefaultMaxBacklogBytes = 2L * 1024 * 1024 * 1024;
    public const long MaxPayloadBytes = 256L * 1024 * 1024;

    private readonly string _root;
    private readonly long _maxBacklogBytes;
    private readonly long _maxEntryBytes;
    private readonly long _perStationMaxBytes;
    private readonly StorageManifestStore _manifest;
    private readonly StorageUsageLedger _usage;
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    // 工位→待处理位置的轻量索引（性能审查 P1）：HasPendingForStation / HasMonthEntries
    // 过去要逐文件解析含曲线的完整 JSON 才能回答"这个工站/月库有没有积压"，
    // 现在只查内存索引；目录与索引不一致时只解析新增/指纹变化的文件。
    // 索引是"快路径"，不是事实源：损坏、指纹对不上、旁车缺失时一律回退全量解析，
    // 且解析不了的条目对所有工站/月库都报"有积压"—— 绝不因缓存遗漏待处理任务。
    private const string IndexFileName = "spool.index.json";
    private readonly SemaphoreSlim _indexGate = new(1, 1);
    private Dictionary<string, SpoolIndexEntry>? _index;
    private bool _indexReady;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        WriteIndented = false
    };

    public FileSpoolStore(
        string root,
        long maxBacklogBytes = DefaultMaxBacklogBytes,
        long maxEntryBytes = MaxPayloadBytes,
        long minFreeDiskBytes = 0,
        long? perStationMaxBytes = null)
    {
        if (maxBacklogBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBacklogBytes));
        if (maxEntryBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxEntryBytes));
        _root = root;
        _maxBacklogBytes = maxBacklogBytes;
        _maxEntryBytes = maxEntryBytes;
        _perStationMaxBytes = perStationMaxBytes is { } cap && cap > 0
            ? Math.Min(cap, maxBacklogBytes)
            : Math.Max(1, maxBacklogBytes * 3 / 4);
        Directory.CreateDirectory(_root);
        CleanupOrphanedTempFiles();
        _manifest = new StorageManifestStore(_root, StorageFileKind.Spool);
        _usage = new StorageUsageLedger(_root, StorageFileKind.Spool, maxBacklogBytes, minFreeDiskBytes);
        _usage.Initialize();
        // 容量守卫（改进项 5）：补传队列按字节计量，上限就是磁盘配额；
        // 条数超 SystemDefaults.SpoolQueueCapacity 时同样进 Warn，让"条数涨得快"在打满磁盘前先可见。
        Capacity = new QueueCapacityGuard(
            QueueCapacityKeys.Spool,
            "补传队列",
            maxBacklogBytes,
            warnThreshold: Math.Max(1, maxBacklogBytes - maxBacklogBytes / 5));
        RestoreCapacityState();
        DescribeSnapshot();
    }

    /// <summary>补传队列容量守卫：深度按字节，与磁盘配额同口径。</summary>
    public QueueCapacityGuard Capacity { get; }

    Task<StorageUsageSnapshot> IStorageUsageStore.GetUsageAsync(CancellationToken cancellationToken)
        => _usage.GetSnapshotAsync(cancellationToken);

    Task<StorageUsageSnapshot> IStorageUsageStore.ReconcileUsageAsync(CancellationToken cancellationToken)
        => _usage.ReconcileAsync(cancellationToken);

    public async Task<string> SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_root);
        var now = DateTime.Now;
        var serialPart = Truncate(Sanitize(request.Record.SerialNo), 48);
        if (serialPart.Length == 0)
        {
            serialPart = "nosn";
        }

        var name = $"{now:yyyyMMddHHmmssfff}_{serialPart}_{request.Record.StationId}_{Guid.NewGuid():N}{PayloadSuffix}";
        var path = Path.Combine(_root, name);
        var temporaryPath = StorageIo.TempPathFor(path);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var reserved = false;
        long payloadLength = 0;
        try
        {
            await using (var stream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                using var bounded = new BoundedWriteStream(stream, _maxEntryBytes);
                await JsonSerializer.SerializeAsync(bounded, request, JsonOptions, cancellationToken).ConfigureAwait(false);
                await bounded.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            payloadLength = new FileInfo(temporaryPath).Length;
            if (payloadLength > _maxEntryBytes)
            {
                throw new IOException($"Spool request exceeds the {_maxEntryBytes} byte per-entry limit");
            }

            // 容量账本与真实磁盘余量保护：不再递归枚举全部历史缓存文件，预留成功后才发布。
            try
            {
                await _usage.ReserveAsync(payloadLength, tempAlreadyOnDisk: true, cancellationToken).ConfigureAwait(false);
                reserved = true;
            }
            catch (IOException ex)
            {
                var currentBytes = _usage.GetSnapshot().CommittedBytes;
                Capacity.ReportRejected(now, $"{request.Record.SerialNo}@{request.Record.StationId}");
                Capacity.SetBacklogReason($"补传队列容量不足：{ex.Message}");
                Capacity.ReportDepth(currentBytes);
                throw;
            }

            // 背压闸门：饱和后暂停接收新的补传缓存；单工站超过配额时只隔离该工站，不阻塞同线其它工站。
            var stationKey = request.Record.StationId.ToString(CultureInfo.InvariantCulture);
            var stationName = string.IsNullOrWhiteSpace(request.Record.StationCode) ? stationKey : request.Record.StationCode;
            if (!Capacity.TryAdmit())
            {
                Capacity.ReportStationRejected(stationKey, stationName, now, $"{request.Record.SerialNo}@{stationName}",
                    "补传队列饱和，已暂停接收新的缓存写入，等待补传消化");
                Capacity.ReportDepth(_usage.GetSnapshot().CommittedBytes);
                PersistCapacityState();
                throw new IOException($"Spool backlog saturated, intake paused (depth {_usage.GetSnapshot().CommittedBytes} bytes)");
            }

            if (!Capacity.TryAdmitStation(stationKey, _perStationMaxBytes))
            {
                Capacity.ReportStationRejected(stationKey, stationName, now, $"{request.Record.SerialNo}@{stationName}",
                    $"工站 {stationName} 补传积压达到单站隔离上限（{_perStationMaxBytes} 字节），已暂停接收该工站新缓存");
                Capacity.ReportDepth(_usage.GetSnapshot().CommittedBytes);
                PersistCapacityState();
                throw new IOException($"Station {stationName} spool quota reached ({_perStationMaxBytes} bytes)");
            }

            var hash = await StorageIo.ComputeHashAsync(temporaryPath, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: false);
            await RecordManifestAsync(
                name,
                $"{request.Record.SerialNo}|{request.Record.StationId}",
                request.Record.TriggerTime,
                hash).ConfigureAwait(false);
            await _usage.CommitAsync(payloadLength, CancellationToken.None).ConfigureAwait(false);
            reserved = false;
            NoteIndexAdd(name, request);
            Capacity.OnStationEnqueued(stationKey, stationName, now, $"{request.Record.SerialNo}@{stationName}", payloadLength);
            Capacity.ReportDepth(_usage.GetSnapshot().CommittedBytes);
            PersistCapacityState();
            return name;
        }
        catch
        {
            if (reserved)
            {
                await _usage.ReleaseAsync(payloadLength, CancellationToken.None).ConfigureAwait(false);
            }

            StorageIo.TryDelete(temporaryPath);
            throw;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task RecordManifestAsync(string fileName, string businessKey, DateTime timestamp, StorageHash hash)
    {
        try
        {
            await _manifest.RecordWrittenAsync(new StorageFileManifestEntry(
                fileName,
                StorageFileKind.Spool,
                businessKey,
                timestamp,
                hash.SizeBytes,
                hash.Crc32,
                hash.Sha256,
                StorageConsistencyState.Pending,
                DateTime.Now)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        // 逐文件读取：调用方若仍要完整清单，峰值也只叠加已读条目，不再额外复制整队曲线。
        var result = new List<(string, CollectSaveRequest)>();
        foreach (var file in PayloadFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = await ReadPayloadAsync(file, cancellationToken).ConfigureAwait(false);
            if (request is not null)
            {
                result.Add((Path.GetFileName(file), request));
            }
        }

        return result;
    }

    public Task<IReadOnlyList<string>> ListFileNamesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        IReadOnlyList<string> names = PayloadFiles().Select(Path.GetFileName).Where(name => name is not null).Cast<string>().ToList();
        return Task.FromResult(names);
    }

    public async Task<IReadOnlyList<(string FileName, CollectSaveRequest Request)>> ListPageAsync(
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        if (skip < 0) throw new ArgumentOutOfRangeException(nameof(skip));
        if (take is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(take), "Spool page size must be between 1 and 256");
        if (!Directory.Exists(_root)) return [];

        var result = new List<(string, CollectSaveRequest)>();
        foreach (var file in PayloadFiles().Skip(skip).Take(take))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = await ReadPayloadAsync(file, cancellationToken).ConfigureAwait(false);
            if (request is not null) result.Add((Path.GetFileName(file), request));
        }

        return result;
    }

    public async Task<bool> HasMonthEntriesAsync(string monthKey, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_root)) return false;
        var index = await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in index.Values)
        {
            // 损坏条目的引用关系未知：所有候选月库都按"有积压"处理，数据留到修复为止。
            if (entry.StationId is null
                || string.Equals(entry.MonthKey, monthKey, StringComparison.Ordinal)
                || string.Equals(entry.ArchiveMonth, monthKey, StringComparison.Ordinal)
                || Array.IndexOf(entry.CurveMonths, monthKey) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> HasPendingForStationAsync(int stationId, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_root)) return false;
        var index = await EnsureIndexAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in index.Values)
        {
            // 与旧实现同一套 fail-safe：解析不了的文件引用关系未知，
            // 对任何工站的"是否有待补传"都回答"有"，宁可阻塞也不放行重复采集。
            if (entry.StationId is null || entry.StationId == stationId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>按文件名读一条：手动补传单条用它，不给整队做无谓的反序列化。</summary>
    public async Task<CollectSaveRequest?> ReadOneAsync(string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            StorageIo.EnsureSafeFileName(fileName);
        }
        catch (InvalidDataException)
        {
            return null;
        }

        var path = Path.Combine(_root, fileName);
        return File.Exists(path)
            ? await ReadPayloadAsync(path, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<IReadOnlyList<SpoolEntry>> ListEntriesAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_root))
        {
            return [];
        }

        var entries = new List<SpoolEntry>();
        foreach (var file in PayloadFiles())
        {
            var name = Path.GetFileName(file);
            var request = await ReadPayloadAsync(file, cancellationToken).ConfigureAwait(false);
            var failure = await ReadFailureAsync(name, cancellationToken).ConfigureAwait(false);

            // 反序列化失败的文件不跳过：它本身就是一条"这里有问题"的线索，
            // 从诊断页消失只会让人以为补传队列已经空了。
            var record = request?.Record;
            var attempts = failure?.Attempts ?? 0;
            var stage = request?.PostCommitRepairPending == true
                ? "post_commit_index"
                : request?.RequiresManualReviewOnPersistence == true
                    ? "persistence_unavailable"
                    : attempts > 0 ? "replay" : "database_write";
            var repairResult = request?.PostCommitRepairPending == true
                ? (attempts > 0 ? $"已入库待修复；修复尝试 {attempts} 次：{failure?.Error}" : "已入库待修复")
                : attempts > 0 ? $"补传失败 {attempts} 次：{failure?.Error}" : "等待补传";
            entries.Add(new SpoolEntry(
                name,
                CreatedAt(file),
                request?.MonthKey ?? "",
                record?.StationCode ?? "",
                record?.PalletCode ?? "",
                record?.SerialNo ?? "",
                record?.TriggerTime ?? CreatedAt(file),
                record?.ResultCode ?? 0,
                attempts,
                failure?.LastAttemptAt,
                failure?.Error ?? (request is null ? "缓存文件无法解析" : null),
                PostCommitRepairPending: request?.PostCommitRepairPending ?? false,
                RequiresManualReview: request?.RequiresManualReviewOnPersistence ?? false,
                EventIdentity: record?.EventIdentity,
                DeviceEventId: request?.ConfirmationDeviceEventId,
                StationId: record?.StationId,
                FailureStage: stage,
                RepairResult: repairResult));
        }

        return entries;
    }

    public Task<SpoolBacklog> DescribeAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(DescribeSnapshot());

    /// <summary>同步快照：Gauge 回调（监控端拉取）也用同一条路，不做任何内容解析。</summary>
    public SpoolBacklog DescribeSnapshot()
    {
        if (!Directory.Exists(_root))
        {
            return new SpoolBacklog(0, null);
        }

        // 只数件数与最早一条，不排序：看板、报警与诊断页都在按秒轮询这一条，
        // 而它们要的只是两个数 —— 顺序留给要逐条列的 ListAsync / ListEntriesAsync。
        var count = 0;
        DateTime? oldest = null;
        foreach (var path in Directory.EnumerateFiles(_root, "*" + PayloadSuffix))
        {
            if (!IsPayloadFile(path))
            {
                continue;
            }

            count++;
            var at = CreatedAt(path);
            if (oldest is null || at < oldest)
            {
                oldest = at;
            }
        }

        // 同步容量守卫：深度按字节，最老任务信息跟着 Describe 一起刷新，诊断页与报警同源。
        var bytes = _usage.GetSnapshot().CommittedBytes;
        Capacity.ReportDepth(bytes);
        if (oldest is { } oldestAt)
        {
            Capacity.OnEnqueued(oldestAt, $"最早补传文件（共 {count} 件）");
            if (count >= SystemDefaults.SpoolQueueCapacity)
            {
                Capacity.SetBacklogReason($"补传条数已达 {count} 件（预警 {SystemDefaults.SpoolQueueCapacity}），写库持续失败或补传停摆");
            }
        }
        else
        {
            Capacity.ResetOldestIfIdle();
        }

        return new SpoolBacklog(count, oldest);
    }

    public async Task NoteFailureAsync(string fileName, string error, CancellationToken cancellationToken = default)
    {
        StorageIo.EnsureSafeFileName(fileName);
        Directory.CreateDirectory(_root);
        var previous = await ReadFailureAsync(fileName, cancellationToken).ConfigureAwait(false);
        var next = new SpoolFailure(
            (previous?.Attempts ?? 0) + 1,
            DateTime.Now,
            Truncate(error));

        var path = Path.Combine(_root, fileName + ".err.json");
        await StorageIo.WriteAtomicAsync(
            path,
            async stream => await JsonSerializer.SerializeAsync(stream, next, JsonOptions, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            StorageIo.EnsureSafeFileName(fileName);
        }
        catch (InvalidDataException)
        {
            return;
        }

        var path = Path.Combine(_root, fileName);
        long deletedBytes = 0;
        if (File.Exists(path))
        {
            try
            {
                deletedBytes = new FileInfo(path).Length;
            }
            catch (IOException)
            {
            }

            File.Delete(path);
        }

        // 旁车跟着主文件一起走：留下孤儿旁车会让下一轮 DescribeAsync 只数到主文件、
        // 而诊断页永远等不到那次的失败原因。
        var sidecar = Path.Combine(_root, fileName + ".err.json");
        if (File.Exists(sidecar))
        {
            File.Delete(sidecar);
        }

        if (deletedBytes > 0)
        {
            await _usage.AdjustDeleteAsync(deletedBytes, 1, CancellationToken.None).ConfigureAwait(false);
        }

        try
        {
            await _manifest.RemoveAsync(fileName).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        NoteIndexRemove(fileName);
        if (TryParseStationKeyFromFileName(fileName, out var stKey) && deletedBytes > 0)
        {
            Capacity.OnStationCompleted(stKey, deletedBytes);
        }
        DescribeSnapshot();
        PersistCapacityState();
    }

    // ---------- 工位/月库积压索引 ----------

    // 旁车索引放在 _meta 子目录：spool 根目录的 *.json 归"失败原因旁车"语义，
    // 索引混进去会被诊断清单与既有断言当成业务文件。
    private string CapacityStatePath => Path.Combine(_root, "_meta", "capacity-state.json");

    private void RestoreCapacityState()
    {
        try
        {
            if (!File.Exists(CapacityStatePath))
            {
                return;
            }

            var json = File.ReadAllText(CapacityStatePath);
            var state = JsonSerializer.Deserialize<QueueCapacityPersistedState>(json, JsonOptions);
            Capacity.RestoreState(state);
        }
        catch
        {
        }
    }

    private void PersistCapacityState()
    {
        try
        {
            var metaDir = Path.GetDirectoryName(CapacityStatePath)!;
            Directory.CreateDirectory(metaDir);
            var state = Capacity.ExportState();
            var temp = StorageIo.TempPathFor(CapacityStatePath);
            File.WriteAllText(temp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(temp, CapacityStatePath, overwrite: true);
        }
        catch
        {
        }
    }

    private static bool TryParseStationKeyFromFileName(string fileName, out string stationKey)
    {
        stationKey = "";
        if (!fileName.EndsWith(PayloadSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = fileName[..^PayloadSuffix.Length];
        var parts = stem.Split('_');
        if (parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[^2]))
        {
            stationKey = parts[^2];
            return true;
        }

        return false;
    }

    private string IndexPath => Path.Combine(_root, "_meta", IndexFileName);

    private async Task<Dictionary<string, SpoolIndexEntry>> EnsureIndexAsync(CancellationToken cancellationToken)
    {
        var snapshot = _index;
        if (_indexReady && snapshot is not null && MatchesDirectory(snapshot))
        {
            return snapshot;
        }

        await _indexGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            snapshot = _index;
            if (_indexReady && snapshot is not null && MatchesDirectory(snapshot))
            {
                return snapshot;
            }

            var rebuilt = await ReconcileAsync(snapshot, cancellationToken).ConfigureAwait(false);
            _index = rebuilt;
            _indexReady = true;
            PersistIndex(rebuilt);
            return rebuilt;
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>索引覆盖的文件名与目录是否一致。只比名字与数量：本进程是唯一写入者，
    /// Save/Delete 会同步维护内存索引，名字对得上就无需任何内容解析。</summary>
    private bool MatchesDirectory(Dictionary<string, SpoolIndexEntry> index)
    {
        var files = PayloadFiles().ToArray();
        if (files.Length != index.Count)
        {
            return false;
        }

        foreach (var file in files)
        {
            if (!index.ContainsKey(Path.GetFileName(file)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 与实际目录对账。旁车索引里指纹吻合（长度 + 修改时间）的条目直接复用；
    /// 新文件、外部改动、指纹对不上的文件才逐条解析 —— 启动时的首次对账因此
    /// 通常不用解析任何内容。
    /// </summary>
    private async Task<Dictionary<string, SpoolIndexEntry>> ReconcileAsync(
        Dictionary<string, SpoolIndexEntry>? previous,
        CancellationToken cancellationToken)
    {
        var known = previous ?? LoadIndexFile();
        var result = new Dictionary<string, SpoolIndexEntry>(StringComparer.Ordinal);
        foreach (var file in PayloadFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            var info = new FileInfo(file);
            if (known is not null
                && known.TryGetValue(name, out var cached)
                && cached.Length == info.Length
                && cached.LastWriteUtc == info.LastWriteTimeUtc)
            {
                result[name] = cached;
                continue;
            }

            var request = await ReadPayloadAsync(file, cancellationToken).ConfigureAwait(false);
            result[name] = BuildEntry(request, info.Length, info.LastWriteTimeUtc);
        }

        return result;
    }

    private static SpoolIndexEntry BuildEntry(CollectSaveRequest? request, long length, DateTime lastWriteUtc)
    {
        if (request is null || !IsValidRequest(request))
        {
            // 引用关系未知：所有工站/月库的查询都按"有积压"回答。
            return new SpoolIndexEntry(null, "", null, [], length, lastWriteUtc);
        }

        return new SpoolIndexEntry(
            request.Record.StationId,
            request.MonthKey,
            RelativePathMonthKey(request.Record.ArchivePath),
            request.Curves
                .Select(curve => RelativePathMonthKey(curve.Record.RelativePath))
                .Where(month => month is not null)
                .Select(month => month!)
                .Distinct()
                .ToArray(),
            length,
            lastWriteUtc);
    }

    private Dictionary<string, SpoolIndexEntry>? LoadIndexFile()
    {
        try
        {
            if (!File.Exists(IndexPath))
            {
                return null;
            }

            using var stream = File.OpenRead(IndexPath);
            var file = JsonSerializer.Deserialize<SpoolIndexFile>(stream, JsonOptions);
            return file?.Entries is { } entries ? new Dictionary<string, SpoolIndexEntry>(entries, StringComparer.Ordinal) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 旁车只是加速启动的缓存：坏了就全量解析重建，不影响正确性。
            return null;
        }
    }

    /// <summary>旁车原子落盘（tmp + move）。失败静默：下次对账会重建，不在采集路径上为它冒进。</summary>
    private void PersistIndex(Dictionary<string, SpoolIndexEntry> index)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new SpoolIndexFile(index), JsonOptions);
            StorageIo.WriteAtomicBytes(IndexPath, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>保存成功后同步维护内存索引并原子落盘旁车（tmp + move，失败静默）。
    /// 旁车常青，重启对账才能做到零内容解析；这条写入相对曲线文件+月库事务可忽略。</summary>
    private void NoteIndexAdd(string fileName, CollectSaveRequest request)
    {
        long length = 0;
        var lastWrite = DateTime.UtcNow;
        try
        {
            var info = new FileInfo(Path.Combine(_root, fileName));
            length = info.Length;
            lastWrite = info.LastWriteTimeUtc;
        }
        catch (IOException)
        {
        }

        var entry = BuildEntry(request, length, lastWrite);
        _indexGate.Wait();
        try
        {
            var next = _indexReady && _index is not null
                ? new Dictionary<string, SpoolIndexEntry>(_index, StringComparer.Ordinal)
                : new Dictionary<string, SpoolIndexEntry>(StringComparer.Ordinal);
            next[fileName] = entry;
            _index = next;
            _indexReady = true;
            PersistIndex(next);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    private void NoteIndexRemove(string fileName)
    {
        _indexGate.Wait();
        try
        {
            if (!_indexReady || _index is null || !_index.ContainsKey(fileName))
            {
                return;
            }

            var next = new Dictionary<string, SpoolIndexEntry>(_index, StringComparer.Ordinal);
            next.Remove(fileName);
            _index = next;
            PersistIndex(next);
        }
        finally
        {
            _indexGate.Release();
        }
    }

    /// <summary>清理异常退出/断电遗留的未完成临时文件（不影响已提交的 .spool.json）。</summary>
    public void CleanupOrphanedTempFiles()
    {
        foreach (var dir in new[] { _root, Path.Combine(_root, "_meta") })
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var tempFile in Directory.EnumerateFiles(dir, "*.tmp"))
            {
                StorageIo.TryDelete(tempFile);
            }
        }
    }

    private IEnumerable<string> PayloadFiles()
        => Directory.GetFiles(_root, "*" + PayloadSuffix)
            .Where(IsPayloadFile)
            .OrderBy(x => x, StringComparer.Ordinal);

    private long GetBacklogBytes()
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(_root, "*" + PayloadSuffix).Where(IsPayloadFile))
        {
            try
            {
                total = checked(total + new FileInfo(file).Length);
            }
            catch (FileNotFoundException)
            {
                // A concurrent replay may remove the entry while quota is being measured.
            }
            catch (DirectoryNotFoundException)
            {
                return total;
            }
        }

        return total;
    }

    /// <summary>旁车以 .err.json 结尾，不该被当成待补传的件。</summary>
    private static bool IsPayloadFile(string path)
        => !path.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase);

    private static string? RelativePathMonthKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0].Length != 4 || parts[1].Length != 2
            || !parts[0].All(char.IsAsciiDigit) || !parts[1].All(char.IsAsciiDigit)) return null;
        var month = int.Parse(parts[1], CultureInfo.InvariantCulture);
        return month is >= 1 and <= 12 ? parts[0] + parts[1] : null;
    }

    /// <summary>Enforces the serialized entry cap during writes, before a huge temporary file can fill the disk.</summary>
    private sealed class BoundedWriteStream(Stream inner, long limit) : Stream
    {
        private long _written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureCapacity(count);
            inner.Write(buffer, offset, count);
            _written += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureCapacity(buffer.Length);
            inner.Write(buffer);
            _written += buffer.Length;
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            EnsureCapacity(count);
            await inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            _written += count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            EnsureCapacity(buffer.Length);
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            _written += buffer.Length;
        }

        protected override void Dispose(bool disposing)
        {
            // The owning FileStream is disposed by the caller after its durable flush.
            base.Dispose(disposing);
        }

        private void EnsureCapacity(int count)
        {
            if (count < 0 || _written > limit - count)
                throw new IOException($"Spool request exceeds the {limit} byte per-entry limit");
        }
    }

    /// <summary>Bounds actual bytes consumed so replacing/growing a file after the length check cannot bypass the cap.</summary>
    private sealed class BoundedReadStream(Stream inner, long limit) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, count);
            EnsureWithinLimit(read);
            return read;
        }
        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            EnsureWithinLimit(read);
            return read;
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            EnsureWithinLimit(read);
            return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            EnsureWithinLimit(read);
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            // The owning FileStream is disposed by the caller.
            base.Dispose(disposing);
        }
        private void EnsureWithinLimit(int count)
        {
            if (_read > limit - count)
                throw new IOException($"Spool request exceeds the {limit} byte per-entry limit");
            _read += count;
        }
    }

    private async Task<CollectSaveRequest?> ReadPayloadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (new FileInfo(path).Length > _maxEntryBytes) return null;
            await using var file = File.OpenRead(path);
            using var stream = new BoundedReadStream(file, _maxEntryBytes);
            var request = await JsonSerializer.DeserializeAsync<CollectSaveRequest>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
            return IsValidRequest(request) ? request : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    private static bool IsValidRequest(CollectSaveRequest? request)
        => request is not null
            && RuntimeDbFactory.IsValidMonthKey(request.MonthKey)
            && request.Record is not null
            && !string.IsNullOrWhiteSpace(request.Record.SerialNo)
            && !string.IsNullOrWhiteSpace(request.Record.PalletCode)
            && request.Curves is not null
            && request.Curves.All(curve => curve?.Record is not null
                && curve.Payload is not null
                && curve.Payload.Series is not null
                && curve.Payload.Series.All(series => series?.Values is not null));

    private async Task<SpoolFailure?> ReadFailureAsync(string fileName, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_root, fileName + ".err.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<SpoolFailure>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>失败原因进旁车文件，不设长度上限会让一条巨型异常消息把文件读写拖成负担。</summary>
    private static string Truncate(string error)
        => error.Length <= 500 ? error : error[..500];

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static string Sanitize(string value)
        => FileNameSanitizer.ReplaceInvalid(value).Trim();

    private static DateTime CreatedAt(string path)
    {
        var name = Path.GetFileName(path);
        if (name.Length >= 17
            && DateTime.TryParseExact(
                name.AsSpan(0, 17),
                "yyyyMMddHHmmssfff",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            return parsed;
        }

        return File.GetLastWriteTime(path);
    }

    /// <summary>旁车文件：这条缓存补传失败了几次、上次是什么时候、为什么。</summary>
    private sealed record SpoolFailure(int Attempts, DateTime LastAttemptAt, string Error);

    /// <summary>工位→待处理位置的索引条目。StationId=null 表示解析不了、引用关系未知。</summary>
    private sealed record SpoolIndexEntry(
        int? StationId,
        string MonthKey,
        string? ArchiveMonth,
        string[] CurveMonths,
        long Length,
        DateTime LastWriteUtc);

    private sealed record SpoolIndexFile(Dictionary<string, SpoolIndexEntry> Entries);
}
