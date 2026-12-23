using System.Text.Json;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Web.Services;

/// <summary>工程师在 PLC 地址内存地图里定义的保留区（如 PLC 程序自用、预留扩展区），自动推荐地址时会被跳过。</summary>
public sealed record PlcAddressReservation(string Label, string RangeText);

/// <summary>按 PLC 连接保存地址保留区；不进入配置快照，不触发采集器重载。</summary>
public interface IPlcAddressReserveStore
{
    Task<IReadOnlyList<PlcAddressReservation>> ListAsync(int plcConnectionId, CancellationToken cancellationToken = default);

    Task SaveAsync(int plcConnectionId, IReadOnlyList<PlcAddressReservation> reservations, CancellationToken cancellationToken = default);
}

/// <summary>内存实现：供测试与临时宿主使用，不落盘。</summary>
public sealed class MemoryPlcAddressReserveStore : IPlcAddressReserveStore
{
    private readonly Dictionary<int, List<PlcAddressReservation>> _byPlc = [];
    private readonly object _gate = new();

    public Task<IReadOnlyList<PlcAddressReservation>> ListAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<PlcAddressReservation>>(
                _byPlc.TryGetValue(plcConnectionId, out var items) ? items.ToList() : []);
        }
    }

    public Task SaveAsync(int plcConnectionId, IReadOnlyList<PlcAddressReservation> reservations, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _byPlc[plcConnectionId] = reservations
                .Where(item => !string.IsNullOrWhiteSpace(item.RangeText))
                .Select(item => new PlcAddressReservation(item.Label?.Trim() ?? "", item.RangeText.Trim()))
                .ToList();
        }

        return Task.CompletedTask;
    }
}

/// <summary>把保留区按 PLC 连接落到 DataRoot/plc-address-reserves/{plcId}.json。</summary>
public sealed class FilePlcAddressReserveStore : IPlcAddressReserveStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _directory;
    private readonly object _gate = new();

    public FilePlcAddressReserveStore(DataRootPaths paths)
        : this(Path.Combine(paths.Root, "plc-address-reserves"))
    {
    }

    public FilePlcAddressReserveStore(string directory)
    {
        _directory = Path.GetFullPath(directory);
    }

    public Task<IReadOnlyList<PlcAddressReservation>> ListAsync(int plcConnectionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(plcConnectionId);
        lock (_gate)
        {
            if (!File.Exists(path))
            {
                return Task.FromResult<IReadOnlyList<PlcAddressReservation>>([]);
            }

            try
            {
                var json = File.ReadAllText(path);
                var stored = JsonSerializer.Deserialize<List<PlcAddressReservation>>(json, JsonOptions) ?? [];
                return Task.FromResult<IReadOnlyList<PlcAddressReservation>>(
                    stored.Where(item => !string.IsNullOrWhiteSpace(item.RangeText))
                        .Select(item => new PlcAddressReservation(item.Label?.Trim() ?? "", item.RangeText.Trim()))
                        .ToList());
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return Task.FromResult<IReadOnlyList<PlcAddressReservation>>([]);
            }
        }
    }

    public Task SaveAsync(int plcConnectionId, IReadOnlyList<PlcAddressReservation> reservations, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(plcConnectionId);
        var payload = reservations
            .Where(item => !string.IsNullOrWhiteSpace(item.RangeText))
            .Select(item => new PlcAddressReservation(item.Label?.Trim() ?? "", item.RangeText.Trim()))
            .ToList();
        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var temp = path + ".tmp";
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }

        return Task.CompletedTask;
    }

    private string PathFor(int plcConnectionId) => Path.Combine(_directory, $"plc-{plcConnectionId}.json");
}
