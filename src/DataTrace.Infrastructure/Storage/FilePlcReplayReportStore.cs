using System.Text.Encodings.Web;
using System.Text.Json;
using DataTrace.Application.Runtime.CollectionReplay;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 回放审查报告文件存储：独立保存在 data/replays/reports 下，绝不写入生产数据库。
/// </summary>
public sealed class FilePlcReplayReportStore : IPlcReplayReportStore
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

    public FilePlcReplayReportStore(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
    }

    public string Root => _root;

    public Task SaveAsync(PlcSavedReplayReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        cancellationToken.ThrowIfCancellationRequested();
        var id = SanitizeId(report.ReportId);
        var normalized = report with { ReportId = id };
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

    public Task<PlcSavedReplayReport?> LoadAsync(string reportId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(reportId))
        {
            return Task.FromResult<PlcSavedReplayReport?>(null);
        }

        var id = SanitizeId(reportId);
        var path = Path.Combine(_root, $"{id}.json");
        lock (_gate)
        {
            if (!File.Exists(path))
            {
                return Task.FromResult<PlcSavedReplayReport?>(null);
            }

            try
            {
                var json = File.ReadAllText(path);
                return Task.FromResult(JsonSerializer.Deserialize<PlcSavedReplayReport>(json, JsonOptions));
            }
            catch
            {
                return Task.FromResult<PlcSavedReplayReport?>(null);
            }
        }
    }

    public Task<IReadOnlyList<PlcReplayReportSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var list = new List<PlcReplayReportSummary>();
        lock (_gate)
        {
            if (!Directory.Exists(_root))
            {
                return Task.FromResult<IReadOnlyList<PlcReplayReportSummary>>(list);
            }

            foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var info = new FileInfo(file);
                    var json = File.ReadAllText(file);
                    var report = JsonSerializer.Deserialize<PlcSavedReplayReport>(json, JsonOptions);
                    if (report is null || string.IsNullOrWhiteSpace(report.ReportId))
                    {
                        continue;
                    }

                    var r = report.Result;
                    list.Add(new PlcReplayReportSummary(
                        report.ReportId,
                        report.ReportName,
                        r.RecordingId,
                        r.RecordingName,
                        r.ReplayedAtUtc,
                        r.BaselineVersion,
                        r.CandidateVersion,
                        r.Summary.TotalTriggers,
                        r.Summary.VerdictChangedCount,
                        r.Summary.NetworkErrorCount,
                        info.Length));
                }
                catch
                {
                    // Skip unreadable/corrupted files
                }
            }
        }

        return Task.FromResult<IReadOnlyList<PlcReplayReportSummary>>(
            list.OrderByDescending(x => x.ReplayedAtUtc).ToList());
    }

    public Task<bool> DeleteAsync(string reportId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(reportId))
        {
            return Task.FromResult(false);
        }

        var id = SanitizeId(reportId);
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
