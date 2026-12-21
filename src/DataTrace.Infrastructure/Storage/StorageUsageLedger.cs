using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 单个存储根目录的容量账本：维护已提交字节、已预留字节与真实磁盘剩余保护。
/// 写入路径只读写这份小清单，不枚举历史目录；清单缺失、损坏或上次异常退出（Dirty）时从磁盘重建。
/// </summary>
internal interface IStorageUsageStore
{
    Task<StorageUsageSnapshot> GetUsageAsync(CancellationToken cancellationToken = default);
    Task<StorageUsageSnapshot> ReconcileUsageAsync(CancellationToken cancellationToken = default);
}

internal sealed class StorageUsageLedger
{
    private const int CurrentVersion = 2;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _root;
    private readonly StorageFileKind _kind;
    private readonly long _limitBytes;
    private readonly long _minFreeDiskBytes;
    private readonly string _usagePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private bool _initialized;
    private bool _trusted;
    private bool _dirty;
    private bool _rebuilt;
    private bool _reconciled;
    private long _committed;
    private long _reserved;
    private long _drift;
    private int _fileCount;
    private int _inFlight;
    private DateTime? _lastReconciledAt;
    private DateTime _knownWriteTimeUtc;
    private long _knownLength;

    public StorageUsageLedger(string root, StorageFileKind kind, long limitBytes, long minFreeDiskBytes)
    {
        _root = Path.GetFullPath(root);
        _kind = kind;
        _limitBytes = limitBytes;
        _minFreeDiskBytes = Math.Max(0, minFreeDiskBytes);
        _usagePath = Path.Combine(_root, "_meta", "usage.meta");
    }

    public StorageFileKind Kind => _kind;

    /// <summary>启动时同步加载可信清单；缺失/损坏/Dirty 时立即从磁盘重建一次，之后正常写入不再遍历历史。</summary>
    public void Initialize()
    {
        _gate.Wait();
        try
        {
            EnsureInitializedUnsafeAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
            _trusted = false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnsureReadyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(cancellationToken).ConfigureAwait(false);
            if (!_trusted)
            {
                throw new IOException($"{KindLabel(_kind)}容量计数不可信（清单缺损且重建失败），已暂停写入");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StorageUsageSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(cancellationToken).ConfigureAwait(false);
            return SnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>同步读取快照：供监控 Gauge 与看板轮询等同步入口使用。</summary>
    public StorageUsageSnapshot GetSnapshot()
    {
        _gate.Wait();
        try
        {
            EnsureInitializedUnsafeAsync(CancellationToken.None).GetAwaiter().GetResult();
            return SnapshotUnsafe();
        }
        catch
        {
            _trusted = false;
            return SnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 预留字节：校验总容量与真实磁盘剩余空间。tempAlreadyOnDisk=true 用于曲线临时文件已写出的情况
    /// （临时文件已占用磁盘，只需确保其他预留后仍保留最小磁盘余量）。
    /// </summary>
    public async Task ReserveAsync(long bytes, bool tempAlreadyOnDisk, CancellationToken cancellationToken = default)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(cancellationToken).ConfigureAwait(false);
            if (!_trusted)
            {
                throw new IOException($"{KindLabel(_kind)}容量计数不可信（清单缺损且重建失败），已暂停写入");
            }

            if (_committed + _reserved + bytes > _limitBytes)
            {
                throw new IOException($"{KindLabel(_kind)}存储目录容量不足（已提交 {_committed}，已预留 {_reserved}，本次 {bytes}，上限 {_limitBytes} 字节）");
            }

            var diskFree = TryGetAvailableFreeBytes();
            if (diskFree is null)
            {
                _trusted = false;
                throw new IOException($"{KindLabel(_kind)}无法读取真实磁盘剩余空间，按保守策略暂停写入");
            }

            var projectedFree = tempAlreadyOnDisk
                ? diskFree.Value - _reserved
                : diskFree.Value - _reserved - bytes;
            if (projectedFree < _minFreeDiskBytes)
            {
                throw new IOException(
                    $"{KindLabel(_kind)}磁盘剩余空间不足（剩余 {diskFree.Value}，已预留 {_reserved}，本次 {bytes}，需保留 {_minFreeDiskBytes} 字节）");
            }

            _reserved += bytes;
            _inFlight++;
            _dirty = true;
            if (!await TrySaveUnsafeAsync().ConfigureAwait(false))
            {
                _reserved = Math.Max(0, _reserved - bytes);
                _inFlight = Math.Max(0, _inFlight - 1);
                if (_inFlight == 0)
                {
                    _dirty = false;
                }

                throw new IOException($"{KindLabel(_kind)}容量清单无法持久化，按保守策略暂停写入");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>发布成功：预留转为已用。落盘失败时保守标记不可信但不回滚已经发布成功的业务文件。</summary>
    public async Task CommitAsync(long bytes, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(CancellationToken.None).ConfigureAwait(false);
            _reserved = Math.Max(0, _reserved - bytes);
            _committed += bytes;
            if (bytes > 0)
            {
                _fileCount++;
            }

            _inFlight = Math.Max(0, _inFlight - 1);
            if (_inFlight == 0)
            {
                _dirty = false;
            }

            await TrySaveUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>发布失败或回滚：释放预留，不改变已提交字节。</summary>
    public async Task ReleaseAsync(long bytes, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(CancellationToken.None).ConfigureAwait(false);
            _reserved = Math.Max(0, _reserved - bytes);
            _inFlight = Math.Max(0, _inFlight - 1);
            if (_inFlight == 0)
            {
                _dirty = false;
            }

            await TrySaveUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>删除文件/目录后扣减已用字节。</summary>
    public async Task AdjustDeleteAsync(long bytes, int fileCount = 1, CancellationToken cancellationToken = default)
    {
        if (bytes <= 0 && fileCount <= 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(cancellationToken).ConfigureAwait(false);
            _committed = Math.Max(0, _committed - bytes);
            _fileCount = Math.Max(0, _fileCount - Math.Max(0, fileCount));
            await TrySaveUnsafeAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>核对账本与磁盘实际文件：检测人工删除或复制并修正计数。</summary>
    public async Task<StorageUsageSnapshot> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureInitializedUnsafeAsync(cancellationToken).ConfigureAwait(false);
            var scan = await ScanDiskUnsafeAsync(cancellationToken).ConfigureAwait(false);
            var drift = scan.Bytes - _committed;
            _committed = scan.Bytes;
            _fileCount = scan.Count;
            _drift = drift;
            _reconciled = true;
            _lastReconciledAt = DateTime.Now;
            _trusted = true;
            if (_inFlight == 0)
            {
                _reserved = 0;
                _dirty = false;
            }

            await TrySaveUnsafeAsync().ConfigureAwait(false);
            return SnapshotUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureInitializedUnsafeAsync(CancellationToken cancellationToken)
    {
        if (_initialized && !UsageFileChangedExternallyUnsafe())
        {
            return;
        }

        _initialized = true;
        if (TryLoadTrustedUnsafe())
        {
            _trusted = true;
            return;
        }

        await RebuildFromDiskUnsafeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>同一根目录存在多个账本实例（例如维护删除后复用原存储实例）时，检测清单被外部更新并重新加载。</summary>
    private bool UsageFileChangedExternallyUnsafe()
    {
        try
        {
            if (!File.Exists(_usagePath))
            {
                return _knownLength > 0;
            }

            var info = new FileInfo(_usagePath);
            return info.LastWriteTimeUtc != _knownWriteTimeUtc || info.Length != _knownLength;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private bool TryLoadTrustedUnsafe()
    {
        try
        {
            if (!File.Exists(_usagePath))
            {
                return false;
            }

            var document = JsonSerializer.Deserialize<UsageDocument>(File.ReadAllBytes(_usagePath), JsonOptions);
            if (document is null || document.Version != CurrentVersion || document.Kind != (int)_kind)
            {
                return false;
            }

            if (!string.Equals(document.Checksum, ComputeChecksum(document.Version, document.Kind, document.CommittedBytes, document.ReservedBytes, document.FileCount, document.Dirty), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (document.CommittedBytes < 0 || document.ReservedBytes < 0 || document.Dirty || document.ReservedBytes != 0)
            {
                return false;
            }

            _committed = document.CommittedBytes;
            _reserved = 0;
            _fileCount = Math.Max(0, document.FileCount);
            _dirty = false;
            _rebuilt = false;
            _drift = 0;
            var info = new FileInfo(_usagePath);
            _knownWriteTimeUtc = info.LastWriteTimeUtc;
            _knownLength = info.Length;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private async Task RebuildFromDiskUnsafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var scan = await ScanDiskUnsafeAsync(cancellationToken).ConfigureAwait(false);
            _committed = scan.Bytes;
            _fileCount = scan.Count;
            _reserved = 0;
            _inFlight = 0;
            _dirty = false;
            _trusted = true;
            _rebuilt = true;
            _reconciled = false;
            _drift = 0;
            _lastReconciledAt = DateTime.Now;
            await SaveUnsafeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _trusted = false;
            _committed = 0;
            _reserved = 0;
            if (ex is OperationCanceledException)
            {
                throw;
            }
        }
    }

    private async Task<(long Bytes, int Count)> ScanDiskUnsafeAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_root))
        {
            return (0, 0);
        }

        long total = 0;
        var count = 0;
        foreach (var full in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = StorageIo.NormalizeRelativePath(Path.GetRelativePath(_root, full));
            if (relative.StartsWith("_meta/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("_quarantine/", StringComparison.OrdinalIgnoreCase)
                || relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsBusinessFile(relative))
            {
                continue;
            }

            try
            {
                total = checked(total + new FileInfo(full).Length);
                count++;
            }
            catch (FileNotFoundException)
            {
            }
            catch (IOException)
            {
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
        return (total, count);
    }

    private bool IsBusinessFile(string relativePath)
    {
        var extension = Path.GetExtension(relativePath);
        return _kind switch
        {
            StorageFileKind.Curve => extension.Equals(".curve", StringComparison.OrdinalIgnoreCase),
            StorageFileKind.Archive => extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                                      || extension.Equals(".csv", StringComparison.OrdinalIgnoreCase),
            StorageFileKind.Spool => relativePath.EndsWith(".spool.json", StringComparison.OrdinalIgnoreCase)
                                     && !relativePath.Contains('/'),
            _ => false
        };
    }

    private async Task SaveUnsafeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await TrySaveUnsafeAsync().ConfigureAwait(false);
    }

    private async Task<bool> TrySaveUnsafeAsync()
    {
        try
        {
            var document = new UsageDocument
            {
                Version = CurrentVersion,
                Kind = (int)_kind,
                CommittedBytes = _committed,
                ReservedBytes = _reserved,
                FileCount = _fileCount,
                Dirty = _dirty,
                Checksum = ComputeChecksum(CurrentVersion, (int)_kind, _committed, _reserved, _fileCount, _dirty)
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(document, JsonOptions);
            StorageIo.WriteAtomicBytes(_usagePath, bytes);
            var info = new FileInfo(_usagePath);
            _knownWriteTimeUtc = info.LastWriteTimeUtc;
            _knownLength = info.Length;
            await Task.CompletedTask.ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _trusted = false;
            return false;
        }
    }

    private StorageUsageSnapshot SnapshotUnsafe()
        => new(
            _kind,
            _committed,
            _reserved,
            _limitBytes,
            TryGetAvailableFreeBytes(),
            _trusted,
            _dirty,
            _rebuilt,
            _reconciled,
            _drift,
            _fileCount,
            _lastReconciledAt);

    private long? TryGetAvailableFreeBytes()
    {
        try
        {
            var full = Path.GetFullPath(_root);
            var rootPath = Path.GetPathRoot(full);
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return null;
            }

            return new DriveInfo(rootPath).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string ComputeChecksum(int version, int kind, long committed, long reserved, int fileCount, bool dirty)
    {
        var payload = $"{version}|{kind}|{committed}|{reserved}|{fileCount}|{(dirty ? 1 : 0)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static string KindLabel(StorageFileKind kind) => kind switch
    {
        StorageFileKind.Curve => "曲线",
        StorageFileKind.Archive => "归档",
        StorageFileKind.Spool => "补传缓存",
        _ => "存储"
    };

    private sealed class UsageDocument
    {
        public int Version { get; set; }
        public int Kind { get; set; }
        public long CommittedBytes { get; set; }
        public long ReservedBytes { get; set; }
        public int FileCount { get; set; }
        public bool Dirty { get; set; }
        public string Checksum { get; set; } = "";
    }
}
