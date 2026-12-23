using DataTrace.Application.Runtime;

namespace DataTrace.Collector;

/// <summary>
/// 把采集失败留证投影成应用层要的窄视图。
/// </summary>
/// <remarks>
/// 留证本身在采集器进程内（内存环形缓冲 + 审计日志）。诊断要把它和月库、报警放在一起看，
/// 所以这里做一次投影：应用层只拿到它需要的字段，不反向依赖采集器程序集。
/// </remarks>
public sealed class CollectFailureEvidenceSource : ICollectFailureEvidenceSource
{
    private readonly ICollectFailureEvidenceStore _store;

    public CollectFailureEvidenceSource(ICollectFailureEvidenceStore store) => _store = store;

    public IReadOnlyList<CollectFailureEvidenceSummary> Recent(int count = 100)
        => _store.Recent(count)
            .Select(item => new CollectFailureEvidenceSummary(
                item.EvidenceId,
                item.TriggerTime,
                item.StationCode,
                item.StationId,
                item.FailureStageKey,
                item.ErrorCategory?.ToString(),
                item.ErrorCode,
                item.ErrorMessage,
                item.RetryCount,
                item.EnteredSpool,
                item.EnteredMemoryHold,
                item.PlcConfirmed,
                item.PlcConfirmAttempts))
            .ToList();
}
