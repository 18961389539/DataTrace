using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 无法证明设备事件的持久留痕：主副本位于数据根 _meta，同时逐条镜像到应急缓存目录，
/// 避免数据盘写满/损坏时只留下一条进不了任何介质的日志。每条记录保留设备事件号、
/// 事件身份、设备目标指纹、配置版本与快照哈希，重启后强制人工核对、禁止静默放行。
/// </summary>
public sealed class FileUnprovenDeviceEventStore : IUnprovenDeviceEventStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _path;
    private readonly IReadOnlyList<string> _mirrorDirectories;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileUnprovenDeviceEventStore(DataRootPaths paths, StorageCapacityOptions? capacity = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = Path.Combine(paths.Root, "_meta", "unproven-device-events.json");
        var directories = new List<string>
        {
            Path.Combine(paths.Root, "_meta", "unproven-events")
        };
        var emergency = paths.EmergencyDirectory
                        ?? DataRootPaths.ResolveOptional(paths.Root, capacity?.EmergencyCachePath);
        if (!string.IsNullOrWhiteSpace(emergency))
        {
            directories.Add(Path.Combine(emergency, "unproven-events"));
        }

        var network = paths.EmergencyNetworkDirectory
                      ?? DataRootPaths.ResolveOptional(paths.Root, capacity?.EmergencyNetworkPath);
        if (!string.IsNullOrWhiteSpace(network))
        {
            directories.Add(Path.Combine(network, "unproven-events"));
        }

        _mirrorDirectories = directories
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<UnprovenDeviceEvent> RecordAsync(UnprovenDeviceEvent item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var stored = item.Id.Length > 0 ? item : item with { Id = Guid.NewGuid().ToString("N") };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Exception? lastError = null;
            var persisted = false;
            try
            {
                var list = LoadLegacyUnsafe();
                list.RemoveAll(existing => string.Equals(existing.Id, stored.Id, StringComparison.Ordinal));
                list.Add(stored);
                await SaveLegacyUnsafeAsync(list, cancellationToken).ConfigureAwait(false);
                persisted = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
            }

            foreach (var directory in _mirrorDirectories)
            {
                try
                {
                    await SaveMirrorAsync(directory, stored, cancellationToken).ConfigureAwait(false);
                    persisted = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    lastError = ex;
                }
            }

            if (!persisted)
            {
                throw new IOException("无法证明设备事件留痕写入失败：主存储与全部应急镜像目录均不可写", lastError);
            }

            return stored;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<UnprovenDeviceEvent>> ListAsync(bool includeResolved = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = LoadAllUnsafe();
            return includeResolved
                ? list.OrderBy(x => x.OccurredAt).ToList()
                : list.Where(x => !x.Resolved).OrderBy(x => x.OccurredAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ResolveAsync(
        string id,
        string operatorName,
        string reason,
        string deviceStateEvidence,
        DateTime resolvedAt,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var merged = LoadAllUnsafe();
            var existing = merged.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal) && !x.Resolved);
            if (existing is null)
            {
                return false;
            }

            var resolved = existing with
            {
                ResolvedAt = resolvedAt,
                ResolvedBy = operatorName.Trim(),
                ResolutionReason = reason.Trim(),
                DeviceStateEvidence = deviceStateEvidence.Trim()
            };

            Exception? lastError = null;
            var persisted = false;
            try
            {
                var legacy = LoadLegacyUnsafe();
                var index = legacy.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal));
                if (index >= 0)
                {
                    legacy[index] = resolved;
                    await SaveLegacyUnsafeAsync(legacy, cancellationToken).ConfigureAwait(false);
                    persisted = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
            }

            foreach (var directory in _mirrorDirectories)
            {
                try
                {
                    await SaveMirrorAsync(directory, resolved, cancellationToken).ConfigureAwait(false);
                    persisted = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    lastError = ex;
                }
            }

            if (!persisted)
            {
                throw new IOException("无法证明设备事件人工核对状态写入失败：全部留痕目录均不可写", lastError);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<UnprovenDeviceEvent> LoadAllUnsafe()
    {
        var byId = new Dictionary<string, UnprovenDeviceEvent>(StringComparer.Ordinal);
        foreach (var item in LoadLegacyUnsafe())
        {
            MergeUnsafe(byId, item);
        }

        foreach (var directory in _mirrorDirectories)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
                {
                    try
                    {
                        var item = JsonSerializer.Deserialize<UnprovenDeviceEvent>(File.ReadAllBytes(file), JsonOptions);
                        if (item is not null && !string.IsNullOrWhiteSpace(item.Id))
                        {
                            MergeUnsafe(byId, item);
                        }
                    }
                    catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return byId.Values.ToList();
    }

    private static void MergeUnsafe(Dictionary<string, UnprovenDeviceEvent> byId, UnprovenDeviceEvent item)
    {
        if (!byId.TryGetValue(item.Id, out var current) || (item.Resolved && !current.Resolved))
        {
            byId[item.Id] = item;
        }
    }

    private List<UnprovenDeviceEvent> LoadLegacyUnsafe()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            return JsonSerializer.Deserialize<List<UnprovenDeviceEvent>>(File.ReadAllBytes(_path), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task SaveLegacyUnsafeAsync(List<UnprovenDeviceEvent> list, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(list, JsonOptions), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task SaveMirrorAsync(string directory, UnprovenDeviceEvent item, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, SafeFileName(item.Id) + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(item, JsonOptions);
            await using (var stream = new FileStream(
                             temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string SafeFileName(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = id.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var cleaned = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? Guid.NewGuid().ToString("N") : cleaned;
    }
}
