using System.Collections.Concurrent;
using System.Text.Json;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 每个存储根目录下的文件清单（相对路径、业务键、大小、CRC32、SHA-256、一致性状态）。
/// 清单放在 _meta 子目录并使用 .meta 扩展名，不参与业务文件枚举与备份完整性歧义。
/// </summary>
internal sealed class StorageManifestStore
{
    private const string MetaDirectoryName = "_meta";
    private const string ManifestFileName = "storage-manifest.meta";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly string _manifestPath;
    private readonly SemaphoreSlim _gate;

    public StorageManifestStore(string root, StorageFileKind kind)
    {
        Root = Path.GetFullPath(root);
        Kind = kind;
        _manifestPath = Path.Combine(Root, MetaDirectoryName, ManifestFileName);
        _gate = Gates.GetOrAdd(_manifestPath, _ => new SemaphoreSlim(1, 1));
    }

    public string Root { get; }
    public StorageFileKind Kind { get; }

    public async Task<Dictionary<string, StorageFileManifestEntry>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return LoadUnsafe();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RecordWrittenAsync(StorageFileManifestEntry entry, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = LoadUnsafe();
            entries[Normalize(entry.RelativePath)] = entry with { RelativePath = Normalize(entry.RelativePath) };
            SaveUnsafe(entries);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TryUpdateStateAsync(
        string relativePath,
        StorageConsistencyState state,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = LoadUnsafe();
            var key = Normalize(relativePath);
            if (!entries.TryGetValue(key, out var existing))
            {
                return false;
            }

            entries[key] = existing with { State = state, UpdatedAt = DateTime.Now };
            SaveUnsafe(entries);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = LoadUnsafe();
            if (entries.Remove(Normalize(relativePath)))
            {
                SaveUnsafe(entries);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemovePrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = LoadUnsafe();
            var normalizedPrefix = Normalize(prefix);
            var keys = entries.Keys
                .Where(key => key.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (keys.Length == 0)
            {
                return;
            }

            foreach (var key in keys)
            {
                entries.Remove(key);
            }

            SaveUnsafe(entries);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        IReadOnlyDictionary<string, StorageFileManifestEntry> entries,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var normalized = new Dictionary<string, StorageFileManifestEntry>(StringComparer.Ordinal);
            foreach (var pair in entries)
            {
                var key = Normalize(pair.Key);
                normalized[key] = pair.Value with { RelativePath = key };
            }

            SaveUnsafe(normalized);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Dictionary<string, StorageFileManifestEntry> LoadUnsafe()
    {
        if (!File.Exists(_manifestPath))
        {
            return new Dictionary<string, StorageFileManifestEntry>(StringComparer.Ordinal);
        }

        try
        {
            using var stream = new FileStream(_manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var document = JsonSerializer.Deserialize<ManifestDocument>(stream, JsonOptions);
            var result = new Dictionary<string, StorageFileManifestEntry>(StringComparer.Ordinal);
            if (document?.Entries is null)
            {
                return result;
            }

            foreach (var pair in document.Entries)
            {
                result[Normalize(pair.Key)] = pair.Value with { RelativePath = Normalize(pair.Value.RelativePath) };
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 清单是加速与审计元数据，损坏时退回空清单；扫描任务会从磁盘与数据库重建。
            return new Dictionary<string, StorageFileManifestEntry>(StringComparer.Ordinal);
        }
    }

    private void SaveUnsafe(Dictionary<string, StorageFileManifestEntry> entries)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ManifestDocument { Entries = entries }, JsonOptions);
        StorageIo.WriteAtomicBytes(_manifestPath, bytes);
    }

    private static string Normalize(string path) => StorageIo.NormalizeRelativePath(path);

    private sealed class ManifestDocument
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, StorageFileManifestEntry> Entries { get; set; } = new(StringComparer.Ordinal);
    }
}
