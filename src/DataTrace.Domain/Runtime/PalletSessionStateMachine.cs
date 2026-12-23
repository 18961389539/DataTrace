using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Runtime;

/// <summary>托盘会话关闭原因。正常结束的末站会话必须有明确原因，不能被当作无效会话。</summary>
public static class PalletSessionCloseReasons
{
    /// <summary>末站正常完成并关闭会话。</summary>
    public const string LastStationCompleted = "last_station_completed";

    /// <summary>同一托盘未走完末站又进首站，旧会话被新件覆盖。</summary>
    public const string SupersededByNextPallet = "superseded_by_next_pallet";

    /// <summary>流程异常（跳站、孤儿件等）导致的异常结束。</summary>
    public const string ProcessAbnormal = "process_abnormal";

    /// <summary>断电/硬退出后由启动恢复屏障核对末站已完成并补齐关闭。</summary>
    public const string RecoveryLastStationCompleted = "recovery_last_station_completed";

    public static bool IsNormalCompletion(string? reason)
        => string.IsNullOrWhiteSpace(reason)
           || reason is LastStationCompleted or RecoveryLastStationCompleted;

    public static bool IsAbnormalEnd(string? reason)
        => reason is SupersededByNextPallet or ProcessAbnormal;

    public static string Describe(string? reason) => reason switch
    {
        LastStationCompleted => "末站正常完成",
        RecoveryLastStationCompleted => "启动恢复补齐末站关闭",
        SupersededByNextPallet => "被下一件首站覆盖",
        ProcessAbnormal => "流程异常",
        null or "" => "未记录",
        _ => reason
    };
}

/// <summary>托盘会话状态机对外可见的结论。</summary>
public enum PalletSessionOutcome
{
    /// <summary>进行中（在制）。</summary>
    InProgress = 0,

    /// <summary>正常结束（末站完成）。</summary>
    CompletedNormally = 1,

    /// <summary>异常结束/中断，尚未补齐。</summary>
    Abnormal = 2
}

/// <summary>落库前必须完整的会话状态快照（九项身份与边界字段）。</summary>
public sealed record PalletSessionStateSnapshot(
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
    SessionStatus Status,
    Judgement Judgement)
{
    public static PalletSessionStateSnapshot From(PalletSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new PalletSessionStateSnapshot(
            session.PalletCode,
            session.PalletIdentity,
            session.EventIdentity,
            session.TriggerValue,
            session.AckValue,
            session.DeviceTargetFingerprint,
            session.StartTime,
            session.EndTime,
            session.CloseReason,
            session.LastConfirmedAt,
            session.Status,
            session.Judgement);
    }

    public string Describe()
        => $"{PalletCode} · {PalletSessionStateMachine.OutcomeText(Status, CloseReason)}"
           + $" · 托盘身份={PalletIdentity ?? "未记录"}"
           + $" · 事件身份={EventIdentity ?? "未记录"}"
           + $" · 触发值={TriggerValue?.ToString() ?? "—"}"
           + $" · 确认值={AckValue?.ToString() ?? "—"}"
           + $" · 设备指纹={PalletSessionStateMachine.Short(DeviceTargetFingerprint)}"
           + $" · 采集 {StartTime:yyyy-MM-dd HH:mm:ss} ~ {(EndTime is { } end ? end.ToString("yyyy-MM-dd HH:mm:ss") : "未结束")}"
           + $" · 最后确认={LastConfirmedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "—"}";
}

/// <summary>
/// 托盘会话状态机：把正常末站结束、异常中断、断电恢复与重复事件收敛成显式规则。
/// 关键约束：
/// - 正常结束的末站会话（Closed）是终态；再次 Complete/MarkAbnormal 都是幂等空操作，
///   不抛异常、不把正常件降级为异常件（修复“正常结束却判为无效”）。
/// - 关闭必须写明原因（末站完成 / 被覆盖 / 流程异常 / 恢复补齐）。
/// - 同一事件的重复触发不再推动状态：事件身份一致视为重放，不重复建记录。
/// </summary>
public static class PalletSessionStateMachine
{
    /// <summary>会话创建时的身份与起始字段；采集开始时间取首个事件的触发时刻。</summary>
    public static PalletSession Create(
        string palletCode,
        DateTime startedAt,
        string? recipeSnapshot = null,
        string? palletIdentity = null,
        string? routeSnapshot = null)
    {
        var normalized = string.IsNullOrWhiteSpace(palletCode) ? "" : palletCode.Trim();
        return new PalletSession
        {
            PalletCode = normalized,
            SerialNo = "",
            StartTime = startedAt,
            Status = SessionStatus.Open,
            RecipeSnapshot = recipeSnapshot,
            RouteSnapshot = routeSnapshot,
            PalletIdentity = palletIdentity ?? CollectEventIdentity.NormalizePallet(normalized)
        };
    }

    /// <summary>记录一个采集事件：更新事件身份、触发值、设备目标指纹与采集开始时间。</summary>
    public static bool RecordEvent(
        PalletSession session,
        string eventIdentity,
        short? triggerValue,
        string? deviceTargetFingerprint,
        DateTime eventStartedAt)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(eventIdentity))
        {
            throw new ArgumentException("事件身份不能为空", nameof(eventIdentity));
        }

        if (IsCompletedNormally(session))
        {
            // 已正常结束的会话不接受迟到事件篡改，避免把正常末站会话误判为无效/异常。
            return false;
        }

        var changed = false;
        if (!string.Equals(session.EventIdentity, eventIdentity, StringComparison.Ordinal))
        {
            session.EventIdentity = eventIdentity;
            changed = true;
        }

        if (session.TriggerValue != triggerValue)
        {
            session.TriggerValue = triggerValue;
            changed = true;
        }

        if (!string.IsNullOrWhiteSpace(deviceTargetFingerprint)
            && !string.Equals(session.DeviceTargetFingerprint, deviceTargetFingerprint, StringComparison.Ordinal))
        {
            session.DeviceTargetFingerprint = deviceTargetFingerprint;
            changed = true;
        }

        if (session.PalletIdentity is null)
        {
            session.PalletIdentity = CollectEventIdentity.NormalizePallet(session.PalletCode);
            changed = true;
        }

        if (session.StartTime == default || eventStartedAt < session.StartTime)
        {
            session.StartTime = eventStartedAt;
            changed = true;
        }

        return changed;
    }

    /// <summary>记录 PLC 确认结果：写入的确认值与最后一次确认时间。</summary>
    public static bool RecordConfirmation(PalletSession session, short ackValue, DateTime confirmedAt)
    {
        ArgumentNullException.ThrowIfNull(session);
        var changed = session.AckValue != ackValue;
        session.AckValue = ackValue;
        if (session.LastConfirmedAt is null || confirmedAt > session.LastConfirmedAt)
        {
            session.LastConfirmedAt = confirmedAt;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 末站正常结束。返回是否发生了状态变更。对已正常结束会话是幂等空操作（不抛错），
    /// 这正是“正常结束的末站会话被误判为无效”的修复点。
    /// </summary>
    public static bool CompleteLastStation(
        PalletSession session,
        DateTime completedAt,
        short? ackValue = null,
        DateTime? confirmedAt = null,
        string? eventIdentity = null,
        string closeReason = PalletSessionCloseReasons.LastStationCompleted)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.Status == SessionStatus.Closed)
        {
            if (session.EndTime is null)
            {
                session.EndTime = completedAt;
            }

            if (string.IsNullOrWhiteSpace(session.CloseReason))
            {
                session.CloseReason = PalletSessionCloseReasons.LastStationCompleted;
            }

            return false;
        }

        if (session.Status is not (SessionStatus.Open or SessionStatus.Abnormal))
        {
            return false;
        }

        if (session.Status == SessionStatus.Abnormal && string.IsNullOrWhiteSpace(session.CloseReason))
        {
            session.CloseReason = PalletSessionCloseReasons.ProcessAbnormal;
        }

        session.Status = SessionStatus.Closed;
        session.EndTime = completedAt;
        session.CloseReason = closeReason;
        if (!string.IsNullOrWhiteSpace(eventIdentity))
        {
            session.EventIdentity = eventIdentity;
        }

        if (ackValue is { } ack)
        {
            RecordConfirmation(session, ack, confirmedAt ?? completedAt);
        }

        return true;
    }

    /// <summary>
    /// 标记异常结束（被下一件覆盖、流程异常、断电遗留）。已正常结束的会话是终态：
    /// 不会被降级为异常，也不会抛状态机异常。
    /// </summary>
    public static bool MarkAbnormal(PalletSession session, DateTime endedAt, string reason)
    {
        ArgumentNullException.ThrowIfNull(session);
        var normalizedReason = string.IsNullOrWhiteSpace(reason)
            ? PalletSessionCloseReasons.ProcessAbnormal
            : reason.Trim();

        if (IsCompletedNormally(session))
        {
            return false;
        }

        if (session.Status == SessionStatus.Closed)
        {
            // 已按异常原因关闭：仅补齐原因/结束时间，绝不把终态改回进行中。
            session.CloseReason ??= normalizedReason;
            session.EndTime ??= endedAt;
            return false;
        }

        session.Status = SessionStatus.Abnormal;
        session.EndTime = endedAt;
        session.CloseReason = normalizedReason;
        return true;
    }

    public static PalletSessionOutcome Classify(PalletSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Status switch
        {
            // Closed 即视为完成（含旧数据未记录关闭原因的情况），不再由旧逻辑误判无效。
            SessionStatus.Closed => PalletSessionOutcome.CompletedNormally,
            SessionStatus.Abnormal => PalletSessionOutcome.Abnormal,
            _ => PalletSessionOutcome.InProgress
        };
    }

    /// <summary>
    /// 正常结束：Status=Closed 且未记录异常结束原因。旧数据没有 CloseReason，只要 Closed 就算正常闭环。
    /// </summary>
    public static bool IsCompletedNormally(PalletSession session)
        => session.Status == SessionStatus.Closed
           && !PalletSessionCloseReasons.IsAbnormalEnd(session.CloseReason);

    public static bool IsUnfinished(PalletSession session)
        => session.Status == SessionStatus.Open || session.EndTime is null;

    public static string OutcomeText(SessionStatus status, string? closeReason)
        => status switch
        {
            SessionStatus.Open => "进行中",
            SessionStatus.Closed => PalletSessionCloseReasons.IsAbnormalEnd(closeReason)
                ? $"异常关闭（{PalletSessionCloseReasons.Describe(closeReason)}）"
                : "正常完成",
            SessionStatus.Abnormal => $"异常中断（{PalletSessionCloseReasons.Describe(closeReason)}）",
            _ => status.ToString()
        };

    internal static string Short(string? fingerprint)
        => string.IsNullOrWhiteSpace(fingerprint)
            ? "未记录"
            : fingerprint.Length <= 12 ? fingerprint : fingerprint[..12];
}

/// <summary>
/// 设备身份证据规则：数据库里的会话是否仍为 Open、托盘码是否一致、留证是否还在，
/// 都不能单独证明“当前设备上的触发就是这个事件”——即使这些状态刚刚更新、不足 24 小时。
/// 任何确认/恢复都必须结合当前 PLC 观测（触发值、事件号或持久确认回执）。
/// </summary>
public static class DeviceIdentityRules
{
    /// <summary>仅凭数据库状态可信任的最大时长：恒为 0，即任何时刻都不行。</summary>
    public static readonly TimeSpan DatabaseOnlyTrustWindow = TimeSpan.Zero;

    public static bool DatabaseStateAloneProvesDeviceIdentity(DateTime checkedAt, DateTime? lastConfirmedAt)
    {
        // 无论上次确认距今多久（即使在 24 小时内），仅凭数据库状态都不能证明当前设备上的事件身份。
        _ = checkedAt;
        _ = lastConfirmedAt;
        return false;
    }

    public static bool RequiresCurrentPlcObservation(DateTime checkedAt, DateTime? lastConfirmedAt)
        => !DatabaseStateAloneProvesDeviceIdentity(checkedAt, lastConfirmedAt);
}
