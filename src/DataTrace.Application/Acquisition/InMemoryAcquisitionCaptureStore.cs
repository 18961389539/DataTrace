using DataTrace.Domain.Acquisition;

namespace DataTrace.Application.Acquisition;

/// <summary>内存采集记录存档：用于单元测试或无持久化介质的回退场景。</summary>
public sealed class InMemoryAcquisitionCaptureStore : IAcquisitionCaptureStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AcquisitionCaptureRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    public Task SaveAsync(AcquisitionCaptureRecord capture, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capture);
        lock (_gate)
        {
            _records[capture.CaptureId] = capture;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AcquisitionCaptureRecord>> ListAsync(
        int? stationId = null,
        int take = 50,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<AcquisitionCaptureRecord> result = _records.Values
                .Where(x => stationId is null || x.StationId == stationId)
                .OrderByDescending(x => x.TriggeredAt)
                .ThenByDescending(x => x.CompletedAt)
                .Take(Math.Max(1, take))
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task<AcquisitionCaptureRecord?> GetAsync(string captureId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _records.TryGetValue(captureId ?? "", out var record);
            return Task.FromResult(record);
        }
    }
}
