using System.Diagnostics.Metrics;

namespace DataTrace.Application.Runtime;

/// <summary>
/// 数据库写入失败进入待处理状态的统一计数（采集项目没有 Infrastructure 引用，
/// 指标定义放在 Application 层供 Collector 与 Infrastructure 共用同一指标名）。
/// </summary>
public static class PersistencePendingMetrics
{
    private static readonly Meter Meter = new("DataTrace.Persistence", "1.0.0");

    private static readonly Counter<long> PendingWrites = Meter.CreateCounter<long>(
        "dt.persist.pending_writes",
        description: "数据库写入失败后进入待处理状态的次数");

    public static void Record(string kind, string state)
        => PendingWrites.Add(
            1,
            new KeyValuePair<string, object?>("kind", kind),
            new KeyValuePair<string, object?>("state", state));
}
