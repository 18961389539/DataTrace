using DataTrace.Application.Configuration;

using DataTrace.Domain.Enums;

namespace DataTrace.Application.Runtime;

/// <summary>
/// 启动恢复屏障的固定七步。顺序即依赖顺序：先读清持久状态、再对账、再核配置、
/// 最后向 PLC 确认当前状态，全部完成后才允许继续采集。
/// </summary>
public enum RecoveryStep
{
    /// <summary>1. 读取未完成会话。</summary>
    LoadUnfinishedSessions = 1,

    /// <summary>2. 读取待确认记录（已提交未确认的回写留证）。</summary>
    LoadPendingConfirmations = 2,

    /// <summary>3. 读取补传队列（本地 spool 积压）。</summary>
    LoadReplayQueue = 3,

    /// <summary>4. 对账索引（在制索引意图 + 在制索引与会话状态对齐）。</summary>
    ReconcileIndexes = 4,

    /// <summary>5. 检查配置版本（配置可读且版本可用）。</summary>
    CheckConfigurationVersion = 5,

    /// <summary>6. 确认 PLC 当前状态（触发位/事件/回执实际观测，不能只看数据库）。</summary>
    ConfirmPlcState = 6,

    /// <summary>7. 完成恢复（补齐未完成会话/清理过期索引，发布就绪）。</summary>
    CompleteRecovery = 7
}

public enum RecoveryPhase
{
    /// <summary>尚未开始。</summary>
    NotStarted = 0,

    /// <summary>恢复中：页面必须显示“恢复中”，不能显示“运行中”。</summary>
    InProgress = 1,

    /// <summary>恢复完成，允许继续采集。</summary>
    Ready = 2,

    /// <summary>恢复被阻塞，需要人工处理或重试。</summary>
    Blocked = 3
}

public static class RecoveryStepText
{
    public static string Describe(RecoveryStep step) => step switch
    {
        RecoveryStep.LoadUnfinishedSessions => "读取未完成会话",
        RecoveryStep.LoadPendingConfirmations => "读取待确认记录",
        RecoveryStep.LoadReplayQueue => "读取补传队列",
        RecoveryStep.ReconcileIndexes => "对账索引",
        RecoveryStep.CheckConfigurationVersion => "检查配置版本",
        RecoveryStep.ConfirmPlcState => "确认 PLC 当前状态",
        RecoveryStep.CompleteRecovery => "完成恢复",
        _ => step.ToString()
    };
}

public sealed record RecoveryStepResult(
    RecoveryStep Step,
    bool Ok,
    string Summary,
    int Items = 0,
    string? Error = null,
    DateTime CheckedAt = default)
{
    public static RecoveryStepResult Success(RecoveryStep step, string summary, int items = 0, DateTime? checkedAt = null)
        => new(step, true, summary, items, null, checkedAt ?? DateTime.Now);

    public static RecoveryStepResult Failure(RecoveryStep step, string error, int items = 0, string? summary = null, DateTime? checkedAt = null)
        => new(step, false, summary ?? $"{RecoveryStepText.Describe(step)}失败", items, error, checkedAt ?? DateTime.Now);
}

public sealed record RecoveryReport(
    RecoveryPhase Phase,
    IReadOnlyList<RecoveryStepResult> Steps,
    DateTime StartedAt,
    DateTime? CompletedAt,
    string? Summary = null)
{
    public static readonly RecoveryReport NotStarted = new(
        RecoveryPhase.NotStarted, [], DateTime.MinValue, null, "启动恢复尚未开始");

    public bool IsReady => Phase == RecoveryPhase.Ready;

    public RecoveryStep? CurrentStep => Steps.Count == 0 ? null : Steps[^1].Step;

    public string DisplayText => Phase switch
    {
        RecoveryPhase.InProgress => CurrentStep is { } step
            ? $"恢复中 · {RecoveryStepText.Describe(step)}"
            : "恢复中",
        RecoveryPhase.Ready => "运行中",
        RecoveryPhase.Blocked => "恢复未完成",
        _ => "恢复中"
    };

    public string? BlockedReason => Phase == RecoveryPhase.Blocked
        ? Steps.LastOrDefault(x => !x.Ok)?.Error ?? Summary ?? "启动恢复未完成"
        : null;
}

/// <summary>
/// PLC 当前状态探针：恢复第 6 步必须实际读取设备状态（触发值/事件身份/确认回执），
/// 不能仅凭数据库里的 Open 会话、相同托盘码或最近 24 小时的记录推断设备身份。
/// </summary>
public interface IRecoveryPlcProbe
{
    Task<RecoveryStepResult> ConfirmCurrentStateAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default);
}

/// <summary>启动恢复屏障：七步未全部成功前，采集循环不得扫描/触发。</summary>
public interface ICollectionRecoveryBarrier
{
    RecoveryReport Current { get; }

    Task<RecoveryReport> RunAsync(IRecoveryPlcProbe? plcProbe, CancellationToken cancellationToken = default);
}

/// <summary>跨月未完成会话及其恢复所需的最小字段。</summary>
public sealed record UnfinishedSessionInfo(
    string MonthKey,
    long SessionId,
    SessionStatus Status,
    string SerialNo,
    string PalletCode,
    string? PalletIdentity,
    string? EventIdentity,
    short? TriggerValue,
    short? AckValue,
    string? DeviceTargetFingerprint,
    DateTime StartTime,
    DateTime? EndTime,
    string? CloseReason,
    DateTime? LastConfirmedAt,
    string? RecipeCode,
    string? RecipeSnapshot,
    int LastStationId,
    string LastStationCode,
    DateTime? LastActivityAt);

public sealed record SessionStationProgress(
    int StationId,
    string StationCode,
    DateTime TriggerTime,
    DateTime CompleteTime,
    short ResultCode,
    Judgement Judgement,
    string? EventIdentity);

public sealed record SessionRecoveryState(
    string MonthKey,
    long SessionId,
    string SerialNo,
    string PalletCode,
    SessionStatus Status,
    DateTime? EndTime,
    string? CloseReason);

/// <summary>
/// 托盘会话恢复存储：列出未完成会话、读取会话内工站进展、补齐关闭/恢复索引。
/// </summary>
public interface IPalletSessionRecoveryStore
{
    Task<IReadOnlyList<UnfinishedSessionInfo>> ListUnfinishedSessionsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SessionStationProgress>> ListSessionProgressAsync(
        string monthKey, long sessionId, CancellationToken cancellationToken = default);

    Task<SessionRecoveryState?> FindSessionAsync(
        string monthKey, long sessionId, CancellationToken cancellationToken = default);

    /// <summary>断电恢复时补齐末站正常关闭：写 Status=Closed、EndTime、CloseReason 与末次事件/确认信息。</summary>
    Task<bool> CompleteRecoveredSessionAsync(
        string monthKey,
        long sessionId,
        DateTime endedAt,
        string closeReason,
        string? eventIdentity = null,
        short? ackValue = null,
        CancellationToken cancellationToken = default);
}
