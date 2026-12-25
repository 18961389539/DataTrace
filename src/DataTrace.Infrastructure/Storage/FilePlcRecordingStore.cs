using System.Text.Encodings.Web;
using System.Text.Json;
using DataTrace.Application.Runtime.CollectionReplay;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 真实采集录制会话文件存储：按会话 ID 保存为独立 JSON 文件，与生产运行库完全隔离。
/// </summary>
public sealed class FilePlcRecordingStore : IPlcRecordingStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _gate = new();
    private readonly string _root;

    public FilePlcRecordingStore(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    public Task SaveAsync(PlcRecordingSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        var id = SanitizeId(session.Id);
        var normalized = session with { Id = id };
        var path = Path.Combine(_root, $"{id}.json");
        var temp = Path.Combine(_root, $"{id}.{Guid.NewGuid():N}.tmp");
        var json = JsonSerializer.Serialize(normalized, JsonOptions);

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(_root);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }

        return Task.CompletedTask;
    }

    public Task<PlcRecordingSession?> LoadAsync(string recordingId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(recordingId))
        {
            return Task.FromResult<PlcRecordingSession?>(null);
        }

        var id = SanitizeId(recordingId);
        var path = Path.Combine(_root, $"{id}.json");
        lock (_gate)
        {
            if (!File.Exists(path))
            {
                return Task.FromResult<PlcRecordingSession?>(null);
            }

            try
            {
                var json = File.ReadAllText(path);
                return Task.FromResult(JsonSerializer.Deserialize<PlcRecordingSession>(json, JsonOptions));
            }
            catch
            {
                return Task.FromResult<PlcRecordingSession?>(null);
            }
        }
    }

    public Task<IReadOnlyList<PlcRecordingSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var list = new List<PlcRecordingSummary>();
        lock (_gate)
        {
            if (!Directory.Exists(_root))
            {
                return Task.FromResult<IReadOnlyList<PlcRecordingSummary>>(list);
            }

            foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    var json = File.ReadAllText(file);
                    var session = JsonSerializer.Deserialize<PlcRecordingSession>(json, JsonOptions);
                    if (session is null || string.IsNullOrWhiteSpace(session.Id))
                    {
                        continue;
                    }

                    list.Add(new PlcRecordingSummary(
                        session.Id,
                        session.Name,
                        session.PlcConnectionIds,
                        session.StartedAtUtc,
                        session.StoppedAtUtc,
                        session.ConfigVersion,
                        session.Operations.Count,
                        session.Triggers.Count,
                        session.Operations.Count(o => !o.Succeeded),
                        session.StopReason,
                        info.Length));
                }
                catch
                {
                    // Skip unreadable/corrupted files
                }
            }
        }

        return Task.FromResult<IReadOnlyList<PlcRecordingSummary>>(
            list.OrderByDescending(x => x.StartedAtUtc).ToList());
    }

    public Task<bool> DeleteAsync(string recordingId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(recordingId))
        {
            return Task.FromResult(false);
        }

        var id = SanitizeId(recordingId);
        var path = Path.Combine(_root, $"{id}.json");
        lock (_gate)
        {
            if (!File.Exists(path))
            {
                return Task.FromResult(false);
            }

            File.Delete(path);
            return Task.FromResult(true);
        }
    }

    private static string SanitizeId(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (id ?? string.Empty).Trim()
            .Select(c => invalid.Contains(c) || c == '.' || c == '/' || c == '\\' ? '_' : c)
            .ToArray();
        var clean = new string(chars);
        return string.IsNullOrWhiteSpace(clean) ? Guid.NewGuid().ToString("N") : clean;
    }
}
