using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Infrastructure.Storage;

/// <summary>通过各存储根目录的清单维护「文件已写」与「数据库已提交」之间的一致性状态。</summary>
public sealed class StorageConsistencyTracker : IStorageConsistencyTracker
{
    private readonly StorageManifestStore _curves;
    private readonly StorageManifestStore _archives;
    private readonly StorageManifestStore _spool;

    public StorageConsistencyTracker(DataRootPaths paths)
    {
        _curves = new StorageManifestStore(paths.CurvesDirectory, StorageFileKind.Curve);
        _archives = new StorageManifestStore(paths.ArchiveDirectory, StorageFileKind.Archive);
        _spool = new StorageManifestStore(paths.SpoolDirectory, StorageFileKind.Spool);
    }

    public async Task MarkCommittedAsync(
        IEnumerable<string> curveRelativePaths,
        IEnumerable<string> archiveRelativePaths,
        CancellationToken cancellationToken = default)
    {
        foreach (var path in curveRelativePaths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await TryUpdateAsync(_curves, path, cancellationToken).ConfigureAwait(false);
        }

        foreach (var path in archiveRelativePaths.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await TryUpdateAsync(_archives, path, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<StorageConsistencyState?> GetStateAsync(
        StorageFileKind kind,
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        var store = kind switch
        {
            StorageFileKind.Curve => _curves,
            StorageFileKind.Archive => _archives,
            StorageFileKind.Spool => _spool,
            _ => null
        };
        if (store is null || string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var entries = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return entries.TryGetValue(StorageIo.NormalizeRelativePath(relativePath), out var entry)
            ? entry.State
            : null;
    }

    private static async Task TryUpdateAsync(StorageManifestStore store, string path, CancellationToken cancellationToken)
    {
        try
        {
            await store.TryUpdateStateAsync(path, StorageConsistencyState.Committed, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
