using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.StateMachines;

/// <summary>
/// 托盘会话流转表：Open → Closed（正常收尾）/ Open → Abnormal（被新件覆盖或流程异常）/
/// Abnormal → Closed（异常件补齐收尾）。Closed 为终态，重开必须新建会话。
/// </summary>
public static class PalletSessionTransitions
{
    public const string EntityType = "PalletSession";
    public const string TriggerComplete = "Complete";
    public const string TriggerMarkAbnormal = "MarkAbnormal";

    public static StateMachine<SessionStatus> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<SessionStatus>(SessionStatus.Open, TriggerComplete, SessionStatus.Closed),
        new StateTransitionRule<SessionStatus>(SessionStatus.Open, TriggerMarkAbnormal, SessionStatus.Abnormal, RequireReason: true),
        new StateTransitionRule<SessionStatus>(SessionStatus.Abnormal, TriggerComplete, SessionStatus.Closed, RequireReason: true)
    ]);

    public static StateTransitionRecord<SessionStatus> Transition(
        SessionStatus from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);

    public static bool IsTerminal(SessionStatus status) => status == SessionStatus.Closed;
}

/// <summary>
/// 采集记录流转表：写入前处于 Pending，判定一次落定为 Accepted / Rejected / Failed / Abnormal 之一，
/// 这四者都只能再流转到 Archived。结果码是状态的权威来源，不需要新增列。
/// </summary>
public static class CollectRecordTransitions
{
    public const string EntityType = "CollectRecord";
    public const string TriggerAccept = "Accept";
    public const string TriggerReject = "Reject";
    public const string TriggerFail = "Fail";
    public const string TriggerAbnormal = "MarkAbnormal";
    public const string TriggerArchive = "Archive";

    public static StateMachine<CollectRecordState> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Pending, TriggerAccept, CollectRecordState.Accepted),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Pending, TriggerReject, CollectRecordState.Rejected),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Pending, TriggerFail, CollectRecordState.Failed),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Pending, TriggerAbnormal, CollectRecordState.Abnormal),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Accepted, TriggerArchive, CollectRecordState.Archived, RequireReason: true),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Rejected, TriggerArchive, CollectRecordState.Archived, RequireReason: true),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Failed, TriggerArchive, CollectRecordState.Archived, RequireReason: true),
        new StateTransitionRule<CollectRecordState>(CollectRecordState.Abnormal, TriggerArchive, CollectRecordState.Archived, RequireReason: true)
    ]);

    /// <summary>把持久化的结果码与判定解释为领域状态。</summary>
    public static CollectRecordState Resolve(short resultCode, Judgement judgement)
    {
        if (resultCode == ResultCodes.Trigger)
        {
            return CollectRecordState.Pending;
        }

        if (resultCode == ResultCodes.Success)
        {
            return judgement == Judgement.Ng ? CollectRecordState.Rejected : CollectRecordState.Accepted;
        }

        if (resultCode == ResultCodes.QualityRejected)
        {
            return CollectRecordState.Rejected;
        }

        if (resultCode == ResultCodes.ProcessAbnormal)
        {
            return CollectRecordState.Abnormal;
        }

        return CollectRecordState.Failed;
    }

    /// <summary>结果码与判定是否自洽：成功不能配 NG，质量判废必须配 NG。</summary>
    public static bool IsConsistent(short resultCode, Judgement judgement)
    {
        if (resultCode == ResultCodes.Success)
        {
            return judgement != Judgement.Ng;
        }

        if (resultCode == ResultCodes.QualityRejected)
        {
            return judgement == Judgement.Ng;
        }

        return true;
    }

    public static string TriggerFor(CollectRecordState state) => state switch
    {
        CollectRecordState.Accepted => TriggerAccept,
        CollectRecordState.Rejected => TriggerReject,
        CollectRecordState.Abnormal => TriggerAbnormal,
        _ => TriggerFail
    };

    public static StateTransitionRecord<CollectRecordState> Transition(
        CollectRecordState from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);
}

/// <summary>
/// 报警事件流转表（七态统一模型）：
/// Raised（已发生）→ Acknowledged（已接手）→ Investigating（处理中）；
/// Raised/Acknowledged/Investigating/Escalated → Recovered（条件已恢复，不等于关闭）；
/// Raised/Acknowledged/Investigating/Escalated → Suppressed（已抑制，需原因）；
/// Raised/Acknowledged/Investigating/Escalated → Escalated（已升级，需原因）；
/// Recovered/Suppressed → Closed（已关闭，需原因，终态）；
/// Recovered → Raised/Acknowledged（条件再次出现，按是否已有接手人回流）。
/// 已恢复但未接手的记录允许以“接手”记录责任人，状态仍保持 Recovered，不直接关闭。
/// </summary>
public static class AlarmIncidentTransitions
{
    public const string EntityType = "AlarmIncident";
    public const string TriggerAcknowledge = "Acknowledge";
    public const string TriggerInvestigate = "Investigate";
    public const string TriggerRecoverCondition = "RecoverCondition";
    public const string TriggerSuppress = "Suppress";
    public const string TriggerEscalate = "Escalate";
    public const string TriggerClose = "Close";
    public const string TriggerResume = "Resume";
    public const string TriggerReactivate = "Reactivate";
    public const string TriggerReactivateOwned = "ReactivateOwned";

    /// <summary>兼容旧调用名：条件恢复。</summary>
    public const string TriggerClearCondition = TriggerRecoverCondition;

    public static StateMachine<AlarmIncidentState> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Raised, TriggerAcknowledge, AlarmIncidentState.Acknowledged),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Escalated, TriggerAcknowledge, AlarmIncidentState.Acknowledged),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Recovered, TriggerAcknowledge, AlarmIncidentState.Recovered),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Acknowledged, TriggerInvestigate, AlarmIncidentState.Investigating),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Investigating, TriggerInvestigate, AlarmIncidentState.Investigating),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Raised, TriggerRecoverCondition, AlarmIncidentState.Recovered),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Acknowledged, TriggerRecoverCondition, AlarmIncidentState.Recovered),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Investigating, TriggerRecoverCondition, AlarmIncidentState.Recovered),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Escalated, TriggerRecoverCondition, AlarmIncidentState.Recovered),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Raised, TriggerSuppress, AlarmIncidentState.Suppressed, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Acknowledged, TriggerSuppress, AlarmIncidentState.Suppressed, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Investigating, TriggerSuppress, AlarmIncidentState.Suppressed, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Escalated, TriggerSuppress, AlarmIncidentState.Suppressed, RequireReason: true),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Raised, TriggerEscalate, AlarmIncidentState.Escalated, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Acknowledged, TriggerEscalate, AlarmIncidentState.Escalated, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Investigating, TriggerEscalate, AlarmIncidentState.Escalated, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Escalated, TriggerEscalate, AlarmIncidentState.Escalated, RequireReason: true),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Recovered, TriggerClose, AlarmIncidentState.Closed, RequireReason: true),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Suppressed, TriggerClose, AlarmIncidentState.Closed, RequireReason: true),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Suppressed, TriggerResume, AlarmIncidentState.Raised),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Suppressed, TriggerReactivate, AlarmIncidentState.Raised),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Suppressed, TriggerReactivateOwned, AlarmIncidentState.Acknowledged),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Suppressed, TriggerRecoverCondition, AlarmIncidentState.Recovered),

        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Recovered, TriggerReactivate, AlarmIncidentState.Raised),
        new StateTransitionRule<AlarmIncidentState>(AlarmIncidentState.Recovered, TriggerReactivateOwned, AlarmIncidentState.Acknowledged)
    ]);

    /// <summary>
    /// 取当前领域状态。显式落库的 Status 优先；兼容旧行（Status 仍为默认 Raised 但已有时间戳）时按时间戳推导。
    /// </summary>
    public static AlarmIncidentState StateOf(AlarmIncident incident)
    {
        ArgumentNullException.ThrowIfNull(incident);
        if (incident.ClosedAt is not null)
        {
            return AlarmIncidentState.Closed;
        }

        if (incident.Status != AlarmIncidentState.Raised)
        {
            return incident.Status;
        }

        if (incident.SuppressedAt is not null && incident.AutoResumedAt is null)
        {
            return AlarmIncidentState.Suppressed;
        }

        if (incident.ClearedAt is not null)
        {
            // 接手不等于恢复，恢复也不等于关闭：旧库里“接手+条件消失”的行落到 Recovered，不自动关闭。
            return AlarmIncidentState.Recovered;
        }

        if (incident.AcknowledgedAt is not null)
        {
            return AlarmIncidentState.Acknowledged;
        }

        if (incident.EscalatedAt is not null)
        {
            return AlarmIncidentState.Escalated;
        }

        return AlarmIncidentState.Raised;
    }

    public static AlarmIncidentState StateOf(DateTime? acknowledgedAt, DateTime? clearedAt, bool explicitlyClosed = false)
    {
        if (explicitlyClosed)
        {
            return AlarmIncidentState.Closed;
        }

        if (clearedAt is not null)
        {
            return AlarmIncidentState.Recovered;
        }

        return acknowledgedAt is not null ? AlarmIncidentState.Acknowledged : AlarmIncidentState.Raised;
    }

    public static StateTransitionRecord<AlarmIncidentState> Transition(
        AlarmIncidentState from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);
}

/// <summary>
/// 质量异常单流转表。沿用现有持久化状态（Open / InProgress / PendingReview / Closed），
/// 但每次状态变化、指派、登记证据、记录措施都必须经过同一份规则校验。
/// </summary>
public static class QualityIncidentTransitions
{
    public const string EntityType = "QualityIncident";
    public const string TriggerCreate = "Create";
    public const string TriggerTake = "Take";
    public const string TriggerAssign = "Assign";
    public const string TriggerLinkEvidence = "LinkEvidence";
    public const string TriggerAddWorkNote = "AddWorkNote";
    public const string TriggerSubmitForReview = "SubmitForReview";
    public const string TriggerApprove = "Approve";
    public const string TriggerReject = "Reject";
    public const string TriggerReopen = "Reopen";

    private static readonly string[] WorkRoles =
    [
        AppRoles.Administrator,
        AppRoles.Engineer,
        AppRoles.Operator
    ];

    private static readonly string[] ManageRoles =
    [
        AppRoles.Administrator,
        AppRoles.Engineer
    ];

    public static StateMachine<QualityIncidentStatus> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.Open, TriggerTake, QualityIncidentStatus.InProgress, WorkRoles),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.InProgress, TriggerTake, QualityIncidentStatus.InProgress, WorkRoles),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.Open, TriggerAssign, QualityIncidentStatus.Open, ManageRoles),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.InProgress, TriggerAssign, QualityIncidentStatus.InProgress, ManageRoles),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.Open, TriggerLinkEvidence, QualityIncidentStatus.InProgress, WorkRoles, RequireCollectRecord: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.InProgress, TriggerLinkEvidence, QualityIncidentStatus.InProgress, WorkRoles, RequireCollectRecord: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.Open, TriggerAddWorkNote, QualityIncidentStatus.InProgress, WorkRoles, RequireReason: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.InProgress, TriggerAddWorkNote, QualityIncidentStatus.InProgress, WorkRoles, RequireReason: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.InProgress, TriggerSubmitForReview, QualityIncidentStatus.PendingReview, WorkRoles,
            RequireReason: true, RequireEvidence: true, RequireCollectRecord: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.PendingReview, TriggerApprove, QualityIncidentStatus.Closed, ManageRoles, RequireReason: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.PendingReview, TriggerReject, QualityIncidentStatus.InProgress, ManageRoles, RequireReason: true),
        new StateTransitionRule<QualityIncidentStatus>(QualityIncidentStatus.Closed, TriggerReopen, QualityIncidentStatus.InProgress, ManageRoles, RequireReason: true)
    ]);

    public static StateTransitionRecord<QualityIncidentStatus> Transition(
        QualityIncidentStatus from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);
}

/// <summary>
/// MES 出站记录流转表：Pending → Succeeded（推送成功）/ Pending → Failed（放弃推送）/
/// Failed → Pending（人工重排）/ Failed → Succeeded。推送失败但继续重试不是状态变化，仍在 Pending。
/// </summary>
/// <summary>
/// MES 出站记录流转表：
/// Pending → Sending → Sent（成功）/ RetryWaiting（失败待重试）/ DeadLetter（超限进死信）；
/// RetryWaiting → Sending（退避到点再发）/ DeadLetter；DeadLetter → Pending（人工重发）/ ManuallyResolved（人工作废）。
/// 推送失败但仍在自动重试窗口内不是终态，停在 <see cref="MesOutboxStatus.RetryWaiting"/>。
/// 传输语义是<b>至少一次</b>，MES 侧按 Idempotency-Key 去重。
/// </summary>
public static class MesOutboxTransitions
{
    public const string EntityType = "MesOutboxItem";
    public const string TriggerBeginSend = "BeginSend";
    public const string TriggerDeliver = "Deliver";
    public const string TriggerFail = "Fail";
    public const string TriggerDeadLetter = "DeadLetter";
    public const string TriggerResend = "Resend";
    public const string TriggerVoid = "Void";
    public const string TriggerBook = "Book";
    public const string TriggerAccept = "Accept";
    public const string TriggerReject = "Reject";
    public const string TriggerManualReview = "ManualReview";

    public static StateMachine<MesOutboxStatus> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Pending, TriggerBeginSend, MesOutboxStatus.Sending),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.RetryWaiting, TriggerBeginSend, MesOutboxStatus.Sending),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerDeliver, MesOutboxStatus.Sent),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerBook, MesOutboxStatus.Booked),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerAccept, MesOutboxStatus.Accepted),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerReject, MesOutboxStatus.BusinessRejected, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerManualReview, MesOutboxStatus.ManualReview, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerFail, MesOutboxStatus.RetryWaiting, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Sending, TriggerDeadLetter, MesOutboxStatus.DeadLetter, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Accepted, TriggerBook, MesOutboxStatus.Booked),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Accepted, TriggerReject, MesOutboxStatus.BusinessRejected, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Accepted, TriggerFail, MesOutboxStatus.RetryWaiting, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Accepted, TriggerManualReview, MesOutboxStatus.ManualReview, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Accepted, TriggerVoid, MesOutboxStatus.ManuallyResolved, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.DeadLetter, TriggerResend, MesOutboxStatus.Pending, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.DeadLetter, TriggerVoid, MesOutboxStatus.ManuallyResolved, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.RetryWaiting, TriggerResend, MesOutboxStatus.Pending, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.RetryWaiting, TriggerVoid, MesOutboxStatus.ManuallyResolved, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.Pending, TriggerVoid, MesOutboxStatus.ManuallyResolved, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.BusinessRejected, TriggerResend, MesOutboxStatus.Pending, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.BusinessRejected, TriggerVoid, MesOutboxStatus.ManuallyResolved, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.ManualReview, TriggerResend, MesOutboxStatus.Pending, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.ManualReview, TriggerVoid, MesOutboxStatus.ManuallyResolved, RequireReason: true),
        new StateTransitionRule<MesOutboxStatus>(MesOutboxStatus.ManuallyResolved, TriggerResend, MesOutboxStatus.Pending, RequireReason: true)
    ]);

    public static StateTransitionRecord<MesOutboxStatus> Transition(
        MesOutboxStatus from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);
}

/// <summary>
/// 待回写留证流转表：AwaitingConfirmation → ManualReviewRequired（事件身份不可证明）/
/// ManualReviewRequired → Resolved（人工核对并解除）/ AwaitingConfirmation → Archived（确认成功销账）。
/// 人工核对完成后的留证只读保留，不能再回到待确认。
/// </summary>
public static class PendingWriteBackTransitions
{
    public const string EntityType = "PendingWriteBack";
    public const string TriggerRequireManualReview = "RequireManualReview";
    public const string TriggerResolveManualReview = "ResolveManualReview";
    public const string TriggerConfirm = "Confirm";
    public const string TriggerArchive = "Archive";

    public static StateMachine<PendingWriteBackState> Machine { get; } = new(EntityType,
    [
        new StateTransitionRule<PendingWriteBackState>(PendingWriteBackState.AwaitingConfirmation, TriggerRequireManualReview,
            PendingWriteBackState.ManualReviewRequired, RequireReason: true),
        new StateTransitionRule<PendingWriteBackState>(PendingWriteBackState.ManualReviewRequired, TriggerResolveManualReview,
            PendingWriteBackState.Resolved, RequireReason: true, RequireEvidence: true),
        new StateTransitionRule<PendingWriteBackState>(PendingWriteBackState.AwaitingConfirmation, TriggerConfirm,
            PendingWriteBackState.AwaitingConfirmation),
        new StateTransitionRule<PendingWriteBackState>(PendingWriteBackState.AwaitingConfirmation, TriggerArchive, PendingWriteBackState.Archived),
        new StateTransitionRule<PendingWriteBackState>(PendingWriteBackState.Resolved, TriggerArchive, PendingWriteBackState.Archived)
    ]);

    public static PendingWriteBackState StateOf(PendingWriteBack pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        if (pending.ManualReviewRequired)
        {
            return PendingWriteBackState.ManualReviewRequired;
        }

        return pending.ConfirmedAt is not null
            ? PendingWriteBackState.Resolved
            : PendingWriteBackState.AwaitingConfirmation;
    }

    public static StateTransitionRecord<PendingWriteBackState> Transition(
        PendingWriteBackState from,
        string trigger,
        StateTransitionContext context,
        string? entityKey = null)
        => Machine.Transition(from, trigger, context, entityKey);
}
