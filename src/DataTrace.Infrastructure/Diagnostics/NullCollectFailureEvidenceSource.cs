using DataTrace.Application.Runtime;

namespace DataTrace.Infrastructure.Diagnostics;

/// <summary>
/// 未接入采集器时的失败留证空来源：只保证诊断服务可解析，不伪造失败记录。
/// </summary>
internal sealed class NullCollectFailureEvidenceSource : ICollectFailureEvidenceSource
{
    public IReadOnlyList<CollectFailureEvidenceSummary> Recent(int count = 100) => [];
}
