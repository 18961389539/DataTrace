using DataTrace.Domain.Entities;

namespace DataTrace.Application.Alarms;

/// <summary>报警的出现、接手、处理、恢复、关闭、抑制、升级与审计查询。页面与后台轮询共用这一份。</summary>
public interface IAlarmIncidents
{
    /// <summary>还没关闭，仍需要关注（待接手、已接手未恢复、已恢复待关闭、已抑制等）的记录。</summary>
    Task<IReadOnlyList<AlarmIncidentDraft>> ListAttentionAsync(CancellationToken cancellationToken = default);

    /// <summary>已经关闭的记录，最近的在前。</summary>
    Task<IReadOnlyList<AlarmIncidentDraft>> ListRecentClosedAsync(int take, CancellationToken cancellationToken = default);

    /// <summary>
    /// 记下一次已经发生的事件。不碰其他报警。
    /// 托盘被下一件盖掉就是这种：它不会在下一轮条件里再次出现，但要一直留到有人接手。
    /// </summary>
    Task RaiseAsync(LineAlarm alarm, DateTime now, CancellationToken cancellationToken = default);

    /// <summary>用这一轮仍在发生的异常更新记录，返回更新后仍需要关注的名单。</summary>
    Task<IReadOnlyList<AlarmIncidentDraft>> ApplyAsync(
        IReadOnlyList<LineAlarm> active,
        DateTime now,
        CancellationToken cancellationToken = default);

    /// <summary>记下是谁接手。已经接手的不再写第二次；接手不等于恢复或关闭。</summary>
    Task<AlarmAckResult> AcknowledgeAsync(long id, string userName, CancellationToken cancellationToken = default);

    /// <summary>按给出的 id 列表批量接手。已接手的跳过；写入一条批量审计。</summary>
    Task<AlarmBatchAckResult> AcknowledgeManyAsync(IReadOnlyList<long> ids, string userName, CancellationToken cancellationToken = default);

    /// <summary>已接手后开始处理（Investigating）。必须已接手。</summary>
    Task<AlarmTransitionResult> InvestigateAsync(long id, string userName, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>关闭已恢复或被抑制的报警（Closed）。必须提供原因，权限按统一矩阵判定。</summary>
    Task<AlarmTransitionResult> CloseAsync(
        long id,
        string userName,
        string reason,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>抑制报警（Suppressed）。必须提供原因；工程师受限为最长 24 小时。</summary>
    Task<AlarmTransitionResult> SuppressAsync(
        long id,
        string userName,
        string reason,
        TimeSpan? suppressFor = null,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>升级报警（Escalated）。必须提供原因。</summary>
    Task<AlarmTransitionResult> EscalateAsync(
        long id,
        string userName,
        string reason,
        string? deviceState = null,
        string? collectRecordMonthKey = null,
        long? collectRecordId = null,
        long? qualityIncidentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>提前恢复被暂挂（抑制）的报警。</summary>
    Task<AlarmTransitionResult> ResumeAsync(
        long id,
        string userName,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>读取某条报警的生命周期审计记录，按发生顺序返回。</summary>
    Task<IReadOnlyList<AlarmIncidentTransition>> ListTransitionsAsync(long incidentId, CancellationToken cancellationToken = default);

    /// <summary>读取某条报警保留的每次原始发生证据，按发生顺序返回。</summary>
    Task<IReadOnlyList<AlarmOccurrenceEvidence>> ListEvidencesAsync(long incidentId, CancellationToken cancellationToken = default);

    /// <summary>统计平均响应/恢复时间、重复报警、关闭原因及站级/产线级排行榜。</summary>
    Task<AlarmAnalyticsReport> GetAnalyticsAsync(int recentClosedTake = 200, CancellationToken cancellationToken = default);

    /// <summary>查询报警风暴与聚类时间线。</summary>
    Task<IReadOnlyList<AlarmStormTimelineEntry>> ListStormTimelineAsync(int take = 20, CancellationToken cancellationToken = default);
}

/// <summary>按登录名解析当前角色，供报警模块后端授权按统一矩阵复核。</summary>
public interface IAlarmActorDirectory
{
    Task<IReadOnlyList<string>> GetRolesAsync(string userName, CancellationToken cancellationToken = default);
}

/// <summary>报警操作被权限矩阵或受限条件拒绝。</summary>
public sealed class AlarmPermissionDeniedException(string message) : InvalidOperationException(message);
