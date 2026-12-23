using System.Text.Json;
using DataTrace.Collector;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Web.Services;

/// <summary>按 PLC 连接保存优化后性能基线；仅用于退化监控，不进入配置快照，不影响采集器。</summary>
public interface IPlcPerformanceBaselineStore
{
    Task<PlcPerformanceBaseline?> GetAsync(int plcConnectionId, CancellationToken cancellationToken = default);

    Task SaveAsync(PlcPerformanceBaseline baseline, CancellationToken cancellationToken = default);

    Task ClearAsync(int plcConnectionId, CancellationToken cancellationToken = default);
}

/// <summary>内存实现：供测试与临时宿主使用，不落盘。</summary>
public sealed class MemoryPlcPerformanceBaselineStore : IPlcPerformanceBaselineStore
{
    private readonly Dictionary<int, PlcPerformanceBaseline> _baselines = [];
    private readonly object _gate = new();

    public Task<PlcPerformanceBaseline?> GetAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_baselines.TryGetValue(plcConnectionId, out var baseline) ? baseline : null);
        }
    }

    public Task SaveAsync(PlcPerformanceBaseline baseline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        lock (_gate)
        {
            _baselines[baseline.PlcConnectionId] = baseline;
        }

        return Task.CompletedTask;
    }

    public Task ClearAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _baselines.Remove(plcConnectionId);
        }

        return Task.CompletedTask;
    }
}

/// <summary>把性能基线按 PLC 连接落到 DataRoot/plc-performance-baselines/{plcId}.json。</summary>
public sealed class FilePlcPerformanceBaselineStore : IPlcPerformanceBaselineStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _directory;
    private readonly object _gate = new();

    public FilePlcPerformanceBaselineStore(DataRootPaths paths)
        : this(Path.Combine(paths.Root, "plc-performance-baselines"))
    {
    }

    public FilePlcPerformanceBaselineStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    public Task<PlcPerformanceBaseline?> GetAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(plcConnectionId);
        lock (_gate)
        {
            if (!File.Exists(path))
            {
                return Task.FromResult<PlcPerformanceBaseline?>(null);
            }

            try
            {
                var json = File.ReadAllText(path);
                var baseline = JsonSerializer.Deserialize<PlcPerformanceBaseline>(json, JsonOptions);
                return Task.FromResult(baseline?.PlcConnectionId == plcConnectionId ? baseline : null);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return Task.FromResult<PlcPerformanceBaseline?>(null);
            }
        }
    }

    public Task SaveAsync(PlcPerformanceBaseline baseline, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(baseline.PlcConnectionId);
        var json = JsonSerializer.Serialize(baseline, JsonOptions);
        var temp = path + ".tmp";
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }

        return Task.CompletedTask;
    }

    public Task ClearAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(plcConnectionId);
        lock (_gate)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        return Task.CompletedTask;
    }

    private string PathFor(int plcConnectionId) => Path.Combine(_directory, $"plc-{plcConnectionId}.json");
}
