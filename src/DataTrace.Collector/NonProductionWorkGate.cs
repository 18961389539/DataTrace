namespace DataTrace.Collector;

/// <summary>非生产性 PLC 工作类型：慢工站/积压期间优先削减，生产采集触发不受影响。</summary>
public enum NonProductionWorkKind
{
    TrialRead = 0,
    ChartRefresh = 1
}

/// <summary>非生产工作闸门：由采集器按实际慢工站/隔离状态判断是否应暂停试读与图表刷新。</summary>
public interface INonProductionWorkGate
{
    bool IsThrottled(int plcConnectionId, NonProductionWorkKind kind, out string? reason);
}

internal sealed class AlwaysOpenNonProductionWorkGate : INonProductionWorkGate
{
    public static AlwaysOpenNonProductionWorkGate Instance { get; } = new();

    public bool IsThrottled(int plcConnectionId, NonProductionWorkKind kind, out string? reason)
    {
        reason = null;
        return false;
    }
}
