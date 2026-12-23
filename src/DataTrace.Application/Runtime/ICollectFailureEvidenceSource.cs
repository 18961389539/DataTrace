namespace DataTrace.Application.Runtime;

/// <summary>
/// 采集失败留证的<b>窄投影</b>：故障诊断只要几个字段，不必把整份留证搬进应用层。
/// </summary>
/// <remarks>
/// 留证本体在采集器一侧（内存环形缓冲 + 审计日志），而诊断要同时看月库与报警。
/// 因此这里定义一个只有诊断需要的字段集，由采集侧适配成它 ——
/// 这样诊断服务不必依赖采集器程序集，依赖方向保持单向。
/// </remarks>
public sealed record CollectFailureEvidenceSummary(
    string EvidenceId,
    DateTime TriggerTime,
    string StationCode,
    int StationId,
    string? FailureStage,
    string? ErrorCategory,
    short ErrorCode,
    string? ErrorMessage,
    int RetryCount,
    bool EnteredSpool,
    bool EnteredMemoryHold,
    bool PlcConfirmed,
    int PlcConfirmAttempts);

/// <summary>采集失败留证的只读来源。</summary>
public interface ICollectFailureEvidenceSource
{
    /// <summary>最近的失败留证（按触发时刻倒序）。</summary>
    IReadOnlyList<CollectFailureEvidenceSummary> Recent(int count = 100);
}
