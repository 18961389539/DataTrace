using System.Text.Encodings.Web;
using System.Text.Json;
using DataTrace.Application.Acquisition;
using DataTrace.Domain.Acquisition;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 采集策略记录文件存档：按工站分目录保存为 JSON，一条记录一个文件。
/// 写入采用临时文件后原子替换，避免断电留下半个文件；读取时跳过损坏文件。
/// </summary>
public sealed class FileAcquisitionCaptureStore : IAcquisitionCaptureStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly string _root;

    public FileAcquisitionCaptureStore(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    public async Task SaveAsync(AcquisitionCaptureRecord capture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capture);
        cancellationToken.ThrowIfCancellationRequested();
        var id = SanitizeId(capture.CaptureId);
        capture.CaptureId = id;
        var directory = Path.Combine(_root, $"station-{capture.StationId}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{id}.json");
        var json = JsonSerializer.Serialize(capture, JsonOptions);
        var temp = Path.Combine(directory, $"{id}.{Guid.NewGuid():N}.tmp");
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<IReadOnlyList<AcquisitionCaptureRecord>> ListAsync(
        int? stationId = null,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var records = new List<AcquisitionCaptureRecord>();
        lock (_gate)
        {
            foreach (var directory in EnumerateStationDirectories(stationId))
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly))
                {
                    var record = TryRead(file);
                    if (record is null)
                    {
                        continue;
                    }

                    if (stationId is null || record.StationId == stationId)
                    {
                        records.Add(record);
                    }
                }
            }
        }

        IReadOnlyList<AcquisitionCaptureRecord> result = records
            .OrderByDescending(x => x.TriggeredAt)
            .ThenByDescending(x => x.CompletedAt)
            .Take(Math.Max(1, take))
            .ToList();
        return Task.FromResult(result);
    }

    public Task<AcquisitionCaptureRecord?> GetAsync(string captureId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(captureId))
        {
            return Task.FromResult<AcquisitionCaptureRecord?>(null);
        }

        var id = SanitizeId(captureId);
        lock (_gate)
        {
            if (!Directory.Exists(_root))
            {
                return Task.FromResult<AcquisitionCaptureRecord?>(null);
            }

            foreach (var directory in EnumerateStationDirectories(null))
            {
                var file = Path.Combine(directory, $"{id}.json");
                if (File.Exists(file))
                {
                    return Task.FromResult(TryRead(file));
                }
            }
        }

        return Task.FromResult<AcquisitionCaptureRecord?>(null);
    }

    private IEnumerable<string> EnumerateStationDirectories(int? stationId)
    {
        if (!Directory.Exists(_root))
        {
            yield break;
        }

        if (stationId is { } id)
        {
            var directory = Path.Combine(_root, $"station-{id}");
            if (Directory.Exists(directory))
            {
                yield return directory;
            }

            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(_root, "station-*", SearchOption.TopDirectoryOnly))
        {
            yield return directory;
        }
    }

    private static AcquisitionCaptureRecord? TryRead(string file)
    {
        try
        {
            var json = File.ReadAllText(file);
            return JsonSerializer.Deserialize<AcquisitionCaptureRecord>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string SanitizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return Guid.NewGuid().ToString("N");
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = id.Trim().Where(c => !invalid.Contains(c) && c is not '/' and not '\\').ToArray();
        return chars.Length == 0 ? Guid.NewGuid().ToString("N") : new string(chars);
    }
}
