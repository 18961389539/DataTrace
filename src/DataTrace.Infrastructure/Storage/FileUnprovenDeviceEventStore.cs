using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 无法证明设备事件的持久留痕：独立于月库与故障缓存，落在数据根 _meta 下。
/// 双存储均失败时只记录“存在无法证明的事件”，不承诺恢复未落盘原值。
/// </summary>
public sealed class FileUnprovenDeviceEventStore : IUnprovenDeviceEventStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public FileUnprovenDeviceEventStore(DataRootPaths paths)
    {
        _path = Path.Combine(paths.Root, "_meta", "unproven-device-events.json");
    }

    public async Task<UnprovenDeviceEvent> RecordAsync(UnprovenDeviceEvent item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var stored = item.Id.Length > 0 ? item : item with { Id = Guid.NewGuid().ToString("N") };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = LoadUnsafe();
            list.Add(stored);
            await SaveUnsafeAsync(list, cancellationToken).ConfigureAwait(false);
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
            var list = LoadUnsafe();
            return includeResolved ? list.OrderBy(x => x.OccurredAt).ToList() : list.Where(x => !x.Resolved).OrderBy(x => x.OccurredAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ResolveAsync(string id, string operatorName, string reason, string deviceStateEvidence, DateTime resolvedAt, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var list = LoadUnsafe();
            var index = list.FindIndex(x => string.Equals(x.Id, id, StringComparison.Ordinal) && !x.Resolved);
            if (index < 0)
            {
                return false;
            }

            list[index] = list[index] with
            {
                ResolvedAt = resolvedAt,
                ResolvedBy = operatorName.Trim(),
                ResolutionReason = reason.Trim(),
                DeviceStateEvidence = deviceStateEvidence.Trim()
            };
            await SaveUnsafeAsync(list, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<UnprovenDeviceEvent> LoadUnsafe()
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

    private async Task SaveUnsafeAsync(List<UnprovenDeviceEvent> list, CancellationToken cancellationToken)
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
}
