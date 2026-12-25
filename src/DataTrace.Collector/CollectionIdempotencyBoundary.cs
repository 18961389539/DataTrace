using DataTrace.Domain.Acquisition;

namespace DataTrace.Collector;

/// <summary>
/// 采集幂等边界的 11 个业务阶段：从触发识别到 MES 出站，每一步都能在
/// <see cref="CollectExecutionTrace"/> 中对应到带起止时间、耗时、输入/输出摘要、
/// 失败原因、可重试与可补偿标记的轨迹记录。
/// </summary>
public enum CollectionBoundaryPhase
{
    TriggerRecognized = 1,
    EventLocked = 2,
    PlcRead = 3,
    FileRead = 4,
    FieldDecoded = 5,
    QualityEvaluated = 6,
    RecordGenerated = 7,
    DatabaseCommitted = 8,
    WriteBackConfirmed = 9,
    SessionUpdated = 10,
    MesOutboxed = 11
}

public sealed record CollectionBoundaryDefinition(
    CollectionBoundaryPhase Phase,
    string DisplayName,
    IReadOnlyList<CollectStage> Stages,
    bool RequiresExclusiveLock,
    bool Retryable,
    bool Compensatable,
    string Compensation);

/// <summary>采集幂等边界目录：把 13 个执行阶段归并到 11 个幂等边界并声明重试/补偿语义。</summary>
public static class CollectionBoundaryCatalog
{
    private static readonly CollectionBoundaryDefinition[] Ordered =
    [
        new(CollectionBoundaryPhase.TriggerRecognized, "触发识别", [CollectStage.TriggerDetection],
            RequiresExclusiveLock: false, Retryable: true, Compensatable: false, "无（只读触发位，下一扫描周期自然重试）"),
        new(CollectionBoundaryPhase.EventLocked, "事件锁定", [CollectStage.EventIdentityLock],
            RequiresExclusiveLock: true, Retryable: true, Compensatable: false, "无（未锁定事件身份前不得进入读取边界）"),
        new(CollectionBoundaryPhase.PlcRead, "PLC 读取", [CollectStage.PlcRead],
            RequiresExclusiveLock: true, Retryable: true, Compensatable: false, "无（重连与退避由每 PLC 请求队列承担）"),
        new(CollectionBoundaryPhase.FileRead, "文件读取", [CollectStage.FileSourceRead],
            RequiresExclusiveLock: true, Retryable: true, Compensatable: false, "已归档原始文件保留为证据"),
        new(CollectionBoundaryPhase.FieldDecoded, "字段解码", [CollectStage.FieldDecode],
            RequiresExclusiveLock: false, Retryable: true, Compensatable: false, "无（确定性纯计算）"),
        new(CollectionBoundaryPhase.QualityEvaluated, "质量判定", [CollectStage.QualityEvaluation, CollectStage.CurveProcessing],
            RequiresExclusiveLock: false, Retryable: true, Compensatable: false, "无（按冻结限值与曲线判据判定）"),
        new(CollectionBoundaryPhase.RecordGenerated, "记录生成", [CollectStage.RecordBuild],
            RequiresExclusiveLock: true, Retryable: false, Compensatable: false, "无（首站消耗流水号，不自动重跑）"),
        new(CollectionBoundaryPhase.DatabaseCommitted, "数据库提交", [CollectStage.RuntimeDbWrite],
            RequiresExclusiveLock: true, Retryable: false, Compensatable: true,
            "月库提交失败转 spool 待补传；双持久化失败进内存保护队列人工核对，禁止重读设备"),
        new(CollectionBoundaryPhase.WriteBackConfirmed, "回写确认", [CollectStage.PlcWriteBack],
            RequiresExclusiveLock: true, Retryable: false, Compensatable: true,
            "保留 PendingWriteBack 留证并转人工核对，禁止自动重写响应码"),
        new(CollectionBoundaryPhase.SessionUpdated, "会话更新", [CollectStage.SessionIndexWrite, CollectStage.RealtimePublish],
            RequiresExclusiveLock: true, Retryable: true, Compensatable: true,
            "SessionIndexIntent 由对账器重放，失败转 spool；实时广播失败只记告警"),
        new(CollectionBoundaryPhase.MesOutboxed, "MES 出站", [CollectStage.MesIntentBuild],
            RequiresExclusiveLock: true, Retryable: true, Compensatable: true,
            "意图与记录同事务提交，投递失败由 MES Outbox 重试/死信/人工重放补偿")
    ];

    private static readonly Dictionary<CollectStage, CollectionBoundaryDefinition> ByStage =
        Ordered.SelectMany(b => b.Stages.Select(s => (Stage: s, Boundary: b))).ToDictionary(x => x.Stage, x => x.Boundary);

    public static IReadOnlyList<CollectionBoundaryDefinition> All => Ordered;

    public static CollectionBoundaryDefinition For(CollectStage stage)
        => ByStage.TryGetValue(stage, out var boundary)
            ? boundary
            : throw new KeyNotFoundException($"采集阶段 {stage} 未映射到幂等边界");

    public static CollectionBoundaryDefinition For(CollectionBoundaryPhase phase)
        => Ordered.First(x => x.Phase == phase);

    /// <summary>将 11 个幂等边界映射到统一事件模型的 5 个核心处理状态（接收、判定、落库、回写、确认）。</summary>
    public static CollectionEventProcessingStatus ToProcessingStatus(CollectionBoundaryPhase phase)
        => phase switch
        {
            CollectionBoundaryPhase.TriggerRecognized or CollectionBoundaryPhase.EventLocked
                => CollectionEventProcessingStatus.Received,
            CollectionBoundaryPhase.PlcRead or CollectionBoundaryPhase.FileRead
                or CollectionBoundaryPhase.FieldDecoded or CollectionBoundaryPhase.QualityEvaluated
                or CollectionBoundaryPhase.RecordGenerated
                => CollectionEventProcessingStatus.Evaluated,
            CollectionBoundaryPhase.DatabaseCommitted or CollectionBoundaryPhase.SessionUpdated
                or CollectionBoundaryPhase.MesOutboxed
                => CollectionEventProcessingStatus.Persisted,
            CollectionBoundaryPhase.WriteBackConfirmed
                => CollectionEventProcessingStatus.WriteBack,
            _ => CollectionEventProcessingStatus.Received
        };

    /// <summary>校验边界表完整覆盖全部执行阶段且无重复映射。</summary>
    public static IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        var expectedPhases = Enum.GetValues<CollectionBoundaryPhase>();
        if (!Ordered.Select(x => x.Phase).SequenceEqual(expectedPhases))
        {
            problems.Add("幂等边界顺序必须与枚举一致且不重复");
        }

        var stages = Enum.GetValues<CollectStage>();
        foreach (var stage in stages)
        {
            if (!ByStage.ContainsKey(stage))
            {
                problems.Add($"执行阶段 {stage} 未映射到幂等边界");
            }
        }

        var duplicates = Ordered.SelectMany(b => b.Stages).GroupBy(s => s).Where(g => g.Count() > 1).Select(g => g.Key);
        foreach (var duplicate in duplicates)
        {
            problems.Add($"执行阶段 {duplicate} 被映射到多个幂等边界");
        }

        foreach (var boundary in Ordered)
        {
            if (boundary.Stages.Count == 0) problems.Add($"边界 {boundary.Phase} 没有对应执行阶段");
            if (string.IsNullOrWhiteSpace(boundary.Compensation)) problems.Add($"边界 {boundary.Phase} 缺少补偿说明");
        }

        return problems;
    }
}

/// <summary>一次采集的幂等边界审计视图：逐阶段记录起止时间、耗时、摘要、失败原因与重试/补偿标记。</summary>
public sealed record CollectionBoundaryAudit(
    string StationCode,
    DateTime StartedAtUtc,
    IReadOnlyList<CollectionBoundaryRecord> Records,
    IReadOnlyList<CollectionBoundaryPhase> MissingBoundaries,
    IReadOnlyList<CollectStage> FailedStages)
{
    public bool HasFailures => FailedStages.Count > 0;
}

public sealed record CollectionBoundaryRecord(
    CollectionBoundaryPhase Phase,
    CollectStage Stage,
    string Key,
    CollectStageOutcome Outcome,
    int Attempts,
    DateTime StartedAtUtc,
    DateTime EndedAtUtc,
    double DurationMs,
    string? InputSummary,
    string? OutputSummary,
    string? FailureReason,
    CollectErrorCategory ErrorCategory,
    bool TimedOut,
    bool Retryable,
    bool Compensatable,
    bool RequiresExclusiveLock);

/// <summary>从阶段轨迹生成 11 个幂等边界的审计视图。</summary>
public static class CollectionBoundaryAuditor
{
    public static CollectionBoundaryAudit Build(CollectExecutionTrace trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        var entries = trace.Entries;
        var records = new List<CollectionBoundaryRecord>();
        foreach (var entry in entries)
        {
            var boundary = CollectionBoundaryCatalog.For(entry.Stage);
            records.Add(new CollectionBoundaryRecord(
                boundary.Phase,
                entry.Stage,
                entry.Key,
                entry.Outcome,
                entry.Attempts,
                entry.StartedAtUtc,
                entry.EndedAtUtc,
                entry.DurationMs,
                entry.InputSummary,
                entry.OutputSummary,
                entry.Error,
                entry.ErrorCategory,
                entry.TimedOut,
                entry.Retryable || boundary.Retryable,
                entry.Compensatable || boundary.Compensatable,
                boundary.RequiresExclusiveLock));
        }

        var seen = records.Select(r => r.Phase).ToHashSet();
        // 跳过（协议未启用/非末站）同样视为已显式处理，不算缺失边界。
        var missing = Enum.GetValues<CollectionBoundaryPhase>().Where(p => !seen.Contains(p)).ToList();
        return new CollectionBoundaryAudit(
            trace.StationCode,
            trace.StartedAt.ToUniversalTime(),
            records,
            missing,
            records.Where(r => r.Outcome == CollectStageOutcome.Failed).Select(r => r.Stage).Distinct().ToList());
    }
}
