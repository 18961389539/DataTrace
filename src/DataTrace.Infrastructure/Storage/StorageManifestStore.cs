using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Storage;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 每个存储根目录下的文件清单（相对路径、业务键、大小、CRC32、SHA-256、一致性状态）。
/// 写路径以追加 JSON 行（NDJSON）记录增量，单次写入不加载/重写全部历史条目；
/// 扫描或修复时可压缩成单行完整文档。清单放在 _meta 子目录并使用 .meta 扩展名，不参与业务文件枚举。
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

    /// <summary>追加一条已写入文件记录，不读取历史清单。</summary>
    public async Task RecordWrittenAsync(StorageFileManifestEntry entry, CancellationToken cancellationToken = default)
    {
        var normalized = entry with { RelativePath = Normalize(entry.RelativePath) };
        await AppendOperationAsync(new ManifestOperation { Entry = normalized }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>追加一致性状态变更（如 Pending → Committed），不重写历史清单。</summary>
    public async Task<bool> TryUpdateStateAsync(
        string relativePath,
        StorageConsistencyState state,
        CancellationToken cancellationToken = default)
    {
        await AppendOperationAsync(new ManifestOperation
        {
            UpdatePath = Normalize(relativePath),
            State = state,
            UpdatedAt = DateTime.Now
        }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task RemoveAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        await AppendOperationAsync(new ManifestOperation
        {
            Remove = Normalize(relativePath)
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemovePrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        await AppendOperationAsync(new ManifestOperation
        {
            RemovePrefix = Normalize(prefix)
        }, cancellationToken).ConfigureAwait(false);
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

    private async Task AppendOperationAsync(ManifestOperation operation, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_manifestPath)!);
            var needsNewline = false;
            if (File.Exists(_manifestPath))
            {
                using var probe = new FileStream(_manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (probe.Length > 0)
                {
                    probe.Seek(-1, SeekOrigin.End);
                    needsNewline = probe.ReadByte() != '\n';
                }
            }

            var line = JsonSerializer.SerializeToUtf8Bytes(operation, JsonOptions);
            await using var stream = new FileStream(
                _manifestPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous);
            if (needsNewline)
            {
                await stream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            }

            await stream.WriteAsync(line, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Dictionary<string, StorageFileManifestEntry> LoadUnsafe()
    {
        var result = new Dictionary<string, StorageFileManifestEntry>(StringComparer.Ordinal);
        if (!File.Exists(_manifestPath))
        {
            return result;
        }

        try
        {
            foreach (var rawLine in File.ReadLines(_manifestPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                ManifestOperation? operation;
                try
                {
                    operation = JsonSerializer.Deserialize<ManifestOperation>(line, JsonOptions);
                }
                catch (JsonException)
                {
                    // 单行损坏不阻断其余记录；容量账本与扫描任务负责发现并修复。
                    continue;
                }

                if (operation is null)
                {
                    continue;
                }

                if (operation.Entries is not null)
                {
                    result.Clear();
                    foreach (var pair in operation.Entries)
                    {
                        result[Normalize(pair.Key)] = pair.Value with { RelativePath = Normalize(pair.Value.RelativePath) };
                    }
                }

                if (operation.Entry is not null)
                {
                    var key = Normalize(operation.Entry.RelativePath);
                    result[key] = operation.Entry with { RelativePath = key };
                }

                if (!string.IsNullOrWhiteSpace(operation.UpdatePath))
                {
                    var key = Normalize(operation.UpdatePath);
                    if (result.TryGetValue(key, out var existing))
                    {
                        result[key] = existing with
                        {
                            State = operation.State ?? existing.State,
                            UpdatedAt = operation.UpdatedAt ?? DateTime.Now
                        };
                    }
                }

                if (!string.IsNullOrWhiteSpace(operation.Remove))
                {
                    result.Remove(Normalize(operation.Remove));
                }

                if (!string.IsNullOrWhiteSpace(operation.RemovePrefix))
                {
                    var normalizedPrefix = Normalize(operation.RemovePrefix);
                    foreach (var key in result.Keys.Where(key => key.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        result.Remove(key);
                    }
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new Dictionary<string, StorageFileManifestEntry>(StringComparer.Ordinal);
        }
    }

    private void SaveUnsafe(Dictionary<string, StorageFileManifestEntry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_manifestPath)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ManifestOperation { Version = 1, Entries = entries }, JsonOptions);
        StorageIo.WriteAtomicBytes(_manifestPath, bytes);
    }

    private static string Normalize(string path) => StorageIo.NormalizeRelativePath(path);

    private sealed class ManifestOperation
    {
        public int Version { get; set; } = 2;
        public Dictionary<string, StorageFileManifestEntry>? Entries { get; set; }
        public StorageFileManifestEntry? Entry { get; set; }
        public string? UpdatePath { get; set; }
        public StorageConsistencyState? State { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? Remove { get; set; }
        public string? RemovePrefix { get; set; }
    }
}
