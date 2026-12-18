using System.Collections.Concurrent;
using DataTrace.Plc.Simulator;

namespace DataTrace.Plc.Simulator;

public sealed class SimulatorCatalog
{
    private readonly ConcurrentDictionary<int, InMemoryPlcDriver> _drivers = new();

    public InMemoryPlcDriver Get(int connectionId) =>
        _drivers.GetOrAdd(connectionId, _ => new InMemoryPlcDriver());

    /// <summary>带故障场景与虚拟时钟取模拟器：场景只在该连接首次创建时生效。</summary>
    public InMemoryPlcDriver Get(int connectionId, VirtualClock? clock, SimulatorFaultProfile? faults) =>
        _drivers.GetOrAdd(connectionId, _ => new InMemoryPlcDriver(null, clock, faults));

    public bool TryGet(int connectionId, out InMemoryPlcDriver driver) =>
        _drivers.TryGetValue(connectionId, out driver!);

    public IReadOnlyCollection<InMemoryPlcDriver> All => _drivers.Values.ToList();
}
