using System.Text.Json;
using DataTrace.Application.Quality;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.ValueObjects;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

public class DomainStateMachineTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 8, 2, 30, 0, TimeSpan.Zero);

    private static StateTransitionContext Context(
        string actor = "engineer",
        IReadOnlyCollection<string>? roles = null,
        string? reason = "现场确认",
        string? evidence = "evidence-1",
        string? monthKey = "202610",
        long? recordId = 42,
        DateTimeOffset? occurredAt = null)
        => new()
        {
            Actor = actor,
            OccurredAtUtc = occurredAt ?? At,
            Roles = roles ?? [AppRoles.Engineer],
            Reason = reason,
            Evidence = evidence,
            CollectRecordMonthKey = monthKey,
            CollectRecordId = recordId,
            Source = "unit-test",
            Trace = TraceId.New()
        };

    [Fact]
    public void Quality_incident_transition_table_enforces_roles_reason_evidence_and_record_link()
    {
        var take = QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open,
            QualityIncidentTransitions.TriggerTake,
            Context(actor: "operator", roles: [AppRoles.Operator]), "1");
        Assert.Equal(QualityIncidentStatus.InProgress, take.To);
        Assert.Equal("operator", take.Actor);
        Assert.Equal("202610:42", take.CollectRecordKey);
        Assert.Equal("unit-test", take.Source);
        Assert.NotNull(take.Trace);

        // 非法转换：Open 不能直接复核通过或关闭
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open, QualityIncidentTransitions.TriggerApprove, Context()));

        // 角色不足
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open, QualityIncidentTransitions.TriggerTake,
            Context(actor: "viewer", roles: [AppRoles.Viewer])));

        // InProgress 提交复核：缺原因 / 缺证据 / 缺采集记录关联 都被拒绝
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.InProgress, QualityIncidentTransitions.TriggerSubmitForReview,
            Context(reason: " ")));
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.InProgress, QualityIncidentTransitions.TriggerSubmitForReview,
            Context(evidence: "")));
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.InProgress, QualityIncidentTransitions.TriggerSubmitForReview,
            Context(monthKey: null, recordId: null)));

        var submit = QualityIncidentTransitions.Transition(
            QualityIncidentStatus.InProgress,
            QualityIncidentTransitions.TriggerSubmitForReview,
            Context(reason: "设备故障", evidence: "202610:42", monthKey: "202610", recordId: 42));
        Assert.Equal(QualityIncidentStatus.PendingReview, submit.To);

        // 待复核只能复核通过/退回
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.PendingReview, QualityIncidentTransitions.TriggerTake, Context()));
        var approve = QualityIncidentTransitions.Transition(
            QualityIncidentStatus.PendingReview, QualityIncidentTransitions.TriggerApprove, Context(reason: "验证充分"));
        Assert.Equal(QualityIncidentStatus.Closed, approve.To);

        // 已关闭只能重新打开，且必须填原因
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Closed, QualityIncidentTransitions.TriggerReopen, Context(reason: "")));
        var reopen = QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Closed, QualityIncidentTransitions.TriggerReopen, Context(reason: "复测异常"));
        Assert.Equal(QualityIncidentStatus.InProgress, reopen.To);
    }

    [Fact]
    public void Transition_record_normalizes_time_to_utc_and_serializes_all_audit_fields()
    {
        var withOffset = new DateTimeOffset(2026, 10, 8, 10, 30, 0, TimeSpan.FromHours(8));
        var record = QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open,
            QualityIncidentTransitions.TriggerAddWorkNote,
            Context(actor: " engineer ", reason: " 更换传感器 ", occurredAt: withOffset),
            "7");
        Assert.Equal("engineer", record.Actor);
        Assert.Equal("更换传感器", record.Reason);
        Assert.Equal(new DateTimeOffset(2026, 10, 8, 2, 30, 0, TimeSpan.Zero), record.OccurredAtUtc);
        Assert.Equal(TimeSpan.Zero, record.OccurredAtUtc.Offset);

        var json = record.ToAuditJson();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("QualityIncident", doc.RootElement.GetProperty("entityType").GetString());
        Assert.Equal("Open", doc.RootElement.GetProperty("from").GetString());
        Assert.Equal("InProgress", doc.RootElement.GetProperty("to").GetString());
        Assert.Equal("engineer", doc.RootElement.GetProperty("actor").GetString());
        Assert.Equal("更换传感器", doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void Missing_actor_time_or_invalid_trigger_is_rejected()
    {
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open, QualityIncidentTransitions.TriggerTake, Context(actor: " ")));
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open, QualityIncidentTransitions.TriggerTake,
            new StateTransitionContext
            {
                Actor = "engineer",
                OccurredAtUtc = default,
                Roles = [AppRoles.Engineer],
                Reason = "测试",
                Evidence = "e",
                CollectRecordMonthKey = "202610",
                CollectRecordId = 1
            }));
        Assert.Throws<StateTransitionException>(() => QualityIncidentTransitions.Transition(
            QualityIncidentStatus.Open, "UnknownTrigger", Context()));
        Assert.False(QualityIncidentTransitions.Machine.CanTransition(QualityIncidentStatus.Closed, QualityIncidentTransitions.TriggerTake));
        Assert.True(QualityIncidentTransitions.Machine.CanTransition(QualityIncidentStatus.Closed, QualityIncidentTransitions.TriggerReopen));
    }

    [Fact]
    public void Pallet_session_states_block_regression_from_closed()
    {
        var close = PalletSessionTransitions.Transition(
            SessionStatus.Open, PalletSessionTransitions.TriggerComplete, Context(reason: null));
        Assert.Equal(SessionStatus.Closed, close.To);

        Assert.Throws<StateTransitionException>(() => PalletSessionTransitions.Transition(
            SessionStatus.Open, PalletSessionTransitions.TriggerMarkAbnormal, Context(reason: " ")));
        var abnormal = PalletSessionTransitions.Transition(
            SessionStatus.Open, PalletSessionTransitions.TriggerMarkAbnormal, Context(reason: "新首站覆盖"));
        Assert.Equal(SessionStatus.Abnormal, abnormal.To);
        Assert.Throws<StateTransitionException>(() => PalletSessionTransitions.Transition(
            SessionStatus.Closed, PalletSessionTransitions.TriggerMarkAbnormal, Context(reason: "迟到异常")));
        Assert.Throws<StateTransitionException>(() => PalletSessionTransitions.Transition(
            SessionStatus.Closed, PalletSessionTransitions.TriggerComplete, Context()));
    }

    [Fact]
    public void Collect_record_state_resolves_from_result_code_and_only_archives_terminals()
    {
        Assert.Equal(CollectRecordState.Pending, CollectRecordTransitions.Resolve(ResultCodes.Trigger, Judgement.None));
        Assert.Equal(CollectRecordState.Accepted, CollectRecordTransitions.Resolve(ResultCodes.Success, Judgement.Ok));
        Assert.Equal(CollectRecordState.Rejected, CollectRecordTransitions.Resolve(ResultCodes.QualityRejected, Judgement.Ng));
        Assert.Equal(CollectRecordState.Abnormal, CollectRecordTransitions.Resolve(ResultCodes.ProcessAbnormal, Judgement.Ng));
        Assert.Equal(CollectRecordState.Failed, CollectRecordTransitions.Resolve(ResultCodes.FileSourceFailed, Judgement.Ng));

        var accepted = CollectRecordTransitions.Transition(
            CollectRecordState.Pending, CollectRecordTransitions.TriggerAccept, Context(reason: null));
        Assert.Equal(CollectRecordState.Accepted, accepted.To);
        Assert.Throws<StateTransitionException>(() => CollectRecordTransitions.Transition(
            CollectRecordState.Accepted, CollectRecordTransitions.TriggerReject, Context()));
        Assert.Throws<StateTransitionException>(() => CollectRecordTransitions.Transition(
            CollectRecordState.Accepted, CollectRecordTransitions.TriggerArchive, Context(reason: "")));
        var archived = CollectRecordTransitions.Transition(
            CollectRecordState.Accepted, CollectRecordTransitions.TriggerArchive, Context(reason: "保留期到期"));
        Assert.Equal(CollectRecordState.Archived, archived.To);
    }

    [Fact]
    public void Alarm_incident_states_cover_seven_state_lifecycle()
    {
        var ack = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Raised, AlarmIncidentTransitions.TriggerAcknowledge, Context());
        Assert.Equal(AlarmIncidentState.Acknowledged, ack.To);

        var investigating = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Acknowledged, AlarmIncidentTransitions.TriggerInvestigate, Context());
        Assert.Equal(AlarmIncidentState.Investigating, investigating.To);

        // 条件消失只进入已恢复，不是关闭；接手也不等于恢复。
        var recovered = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Acknowledged, AlarmIncidentTransitions.TriggerRecoverCondition, Context());
        Assert.Equal(AlarmIncidentState.Recovered, recovered.To);

        var closed = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Recovered, AlarmIncidentTransitions.TriggerClose, Context());
        Assert.Equal(AlarmIncidentState.Closed, closed.To);

        var suppressed = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Raised, AlarmIncidentTransitions.TriggerSuppress, Context());
        Assert.Equal(AlarmIncidentState.Suppressed, suppressed.To);
        Assert.Throws<StateTransitionException>(() => AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Raised, AlarmIncidentTransitions.TriggerSuppress, Context(reason: null)));

        var escalated = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Raised, AlarmIncidentTransitions.TriggerEscalate, Context());
        Assert.Equal(AlarmIncidentState.Escalated, escalated.To);

        var reactivated = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Recovered, AlarmIncidentTransitions.TriggerReactivate, Context());
        Assert.Equal(AlarmIncidentState.Raised, reactivated.To);
        var reactivatedOwned = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Recovered, AlarmIncidentTransitions.TriggerReactivateOwned, Context());
        Assert.Equal(AlarmIncidentState.Acknowledged, reactivatedOwned.To);

        // 非法路径必须拒绝：已关闭不能再接手，仍在发生不能直接关闭，未接手不能处理中。
        Assert.Throws<StateTransitionException>(() => AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Closed, AlarmIncidentTransitions.TriggerAcknowledge, Context()));
        Assert.Throws<StateTransitionException>(() => AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Raised, AlarmIncidentTransitions.TriggerClose, Context()));
        Assert.Throws<StateTransitionException>(() => AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Acknowledged, AlarmIncidentTransitions.TriggerReactivate, Context()));
        Assert.Throws<StateTransitionException>(() => AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Raised, AlarmIncidentTransitions.TriggerInvestigate, Context()));

        Assert.Equal(AlarmIncidentState.Raised, AlarmIncidentTransitions.StateOf(null, null));
        Assert.Equal(AlarmIncidentState.Recovered, AlarmIncidentTransitions.StateOf(null, new DateTime(2026, 1, 1)));
        Assert.Equal(AlarmIncidentState.Acknowledged, AlarmIncidentTransitions.StateOf(new DateTime(2026, 1, 1), null));
        Assert.Equal(AlarmIncidentState.Recovered, AlarmIncidentTransitions.StateOf(new DateTime(2026, 1, 1), new DateTime(2026, 1, 2)));
        Assert.Equal(AlarmIncidentState.Closed, AlarmIncidentTransitions.StateOf(new DateTime(2026, 1, 1), new DateTime(2026, 1, 2), explicitlyClosed: true));
    }

    [Fact]
    public void Mes_outbox_and_pending_writeback_transition_tables_block_illegal_paths()
    {
        Assert.Equal(MesOutboxStatus.Sending, MesOutboxTransitions.Transition(
            MesOutboxStatus.Pending, MesOutboxTransitions.TriggerBeginSend, Context()).To);
        Assert.Equal(MesOutboxStatus.Sent, MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerDeliver, Context()).To);
        Assert.Throws<StateTransitionException>(() => MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerFail, Context(reason: "")));
        Assert.Equal(MesOutboxStatus.RetryWaiting, MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerFail, Context(reason: "网络超时")).To);
        Assert.Equal(MesOutboxStatus.DeadLetter, MesOutboxTransitions.Transition(
            MesOutboxStatus.Sending, MesOutboxTransitions.TriggerDeadLetter, Context(reason: "超过最大重试")).To);
        Assert.Equal(MesOutboxStatus.Pending, MesOutboxTransitions.Transition(
            MesOutboxStatus.DeadLetter, MesOutboxTransitions.TriggerResend, Context(reason: "人工重发")).To);
        Assert.Equal(MesOutboxStatus.ManuallyResolved, MesOutboxTransitions.Transition(
            MesOutboxStatus.DeadLetter, MesOutboxTransitions.TriggerVoid, Context(reason: "作废")).To);
        Assert.Throws<StateTransitionException>(() => MesOutboxTransitions.Transition(
            MesOutboxStatus.Sent, MesOutboxTransitions.TriggerResend, Context(reason: "重试")));
        Assert.Throws<StateTransitionException>(() => MesOutboxTransitions.Transition(
            MesOutboxStatus.Pending, MesOutboxTransitions.TriggerDeliver, Context()));

        Assert.Throws<StateTransitionException>(() => PendingWriteBackTransitions.Transition(
            PendingWriteBackState.AwaitingConfirmation,
            PendingWriteBackTransitions.TriggerResolveManualReview,
            Context()));
        Assert.Throws<StateTransitionException>(() => PendingWriteBackTransitions.Transition(
            PendingWriteBackState.AwaitingConfirmation,
            PendingWriteBackTransitions.TriggerRequireManualReview,
            Context(reason: " ")));
        Assert.Throws<StateTransitionException>(() => PendingWriteBackTransitions.Transition(
            PendingWriteBackState.ManualReviewRequired,
            PendingWriteBackTransitions.TriggerResolveManualReview,
            Context(evidence: " ")));
        var resolved = PendingWriteBackTransitions.Transition(
            PendingWriteBackState.ManualReviewRequired,
            PendingWriteBackTransitions.TriggerResolveManualReview,
            Context(reason: "现场核对", evidence: "trigger=0"));
        Assert.Equal(PendingWriteBackState.Resolved, resolved.To);

        var pending = new PendingWriteBack { CreatedAt = At.UtcDateTime };
        Assert.Equal(PendingWriteBackState.AwaitingConfirmation, pending.LifecycleState);
        pending.ManualReviewRequired = true;
        Assert.Equal(PendingWriteBackState.ManualReviewRequired, pending.LifecycleState);
        pending.ManualReviewRequired = false;
        pending.ConfirmedAt = At.UtcDateTime;
        Assert.Equal(PendingWriteBackState.Resolved, pending.LifecycleState);
    }

    [Fact]
    public async Task Quality_service_rejects_illegal_transition_through_application_interface()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var factory = ctx.Provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var collectQuery = new NoopCollectQuery();
        var store = new QualityIncidentStore(factory, collectQuery, new NoopUserAdministration());
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.QualityIncidents.Add(new QualityIncident
            {
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-TEST-1",
                Title = "测试异常",
                Description = "测试",
                Severity = QualityIncidentSeverity.Medium,
                Status = QualityIncidentStatus.Open,
                CreatedBy = "operator",
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });
            await db.SaveChangesAsync();
        }

        var engineer = new QualityIncidentActor("engineer", [AppRoles.Engineer]);
        await Assert.ThrowsAsync<StateTransitionException>(() =>
            store.ReviewAsync(1, new QualityIncidentReviewCommand { Approved = true, Comment = "越级关闭", VerificationResult = "验证通过" }, 0, engineer));
        await Assert.ThrowsAsync<StateTransitionException>(() =>
            store.ReopenAsync(1, "越级重开", 0, engineer));

        // 一条合法的 apply 路径仍然可用
        var employee = new QualityIncidentActor("operator1", [AppRoles.Operator]);
        await store.AddWorkNoteAsync(1, new QualityIncidentActionCommand { ActionTaken = "首轮排查" }, 0, employee);
        var detail = await store.GetAsync(1);
        Assert.Equal(QualityIncidentStatus.InProgress, detail!.Incident.Status);
        Assert.Equal(QualityIncidentStatus.Open, detail.Activities.Single().FromStatus);
        Assert.Equal(QualityIncidentStatus.InProgress, detail.Activities.Single().ToStatus);
        Assert.Equal("operator1", detail.Activities.Single().Actor);
        Assert.Equal("首轮排查", detail.Activities.Single().ActionTaken);
    }

    private sealed class NoopCollectQuery : DataTrace.Application.Runtime.ICollectQuery
    {
        public Task<DataTrace.Application.Runtime.CollectQueryResult> QueryAsync(DataTrace.Application.Runtime.CollectQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new DataTrace.Application.Runtime.CollectQueryResult { Total = 0, Items = [] });

        public Task<DataTrace.Application.Runtime.SessionQueryResult> QuerySessionsAsync(DataTrace.Application.Runtime.SessionQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new DataTrace.Application.Runtime.SessionQueryResult { Total = 0, Items = [] });

        public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => Task.FromResult<CollectRecord?>(null);

        public Task<bool> ExistsBySerialAsync(string monthKey, string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> ExistsCollectAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<long?> FindCollectRecordIdAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);

        public Task<PalletSession?> GetSessionAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<PalletSession?>(null);

        public Task<IReadOnlyList<CollectRecord>> GetSessionRecordsAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectRecord>>([]);

        public Task<IReadOnlyList<DataTrace.Application.Runtime.CollectSessionTrace>> FindSessionTracesBySerialNoAsync(string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DataTrace.Application.Runtime.CollectSessionTrace>>([]);

        public Task<IReadOnlyList<DataTrace.Application.Runtime.CollectSessionTrace>> FindSessionTracesBySessionIdAsync(long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DataTrace.Application.Runtime.CollectSessionTrace>>([]);
    }

    private sealed class NoopUserAdministration : DataTrace.Application.Identity.IUserAdministration
    {
        public Task<IReadOnlyList<DataTrace.Application.Identity.UserAccount>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DataTrace.Application.Identity.UserAccount>>([]);
        public Task<IReadOnlyList<DataTrace.Application.Identity.UserAccount>> ListAssignableAsync(string actor, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DataTrace.Application.Identity.UserAccount>>([]);
        public Task<DataTrace.Application.Identity.UserAdminResult> CreateAsync(string userName, string displayName, string password, string role, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<DataTrace.Application.Identity.UserAdminResult> UpdateAsync(string userName, string displayName, IReadOnlyList<string> roles, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<DataTrace.Application.Identity.UserAdminResult> UnlockAsync(string userName, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<DataTrace.Application.Identity.UserAdminResult> ResetPasswordAsync(string userName, string password, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<DataTrace.Application.Identity.UserAdminResult> ChangePasswordAsync(string userName, string currentPassword, string newPassword, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<DataTrace.Application.Identity.UserAdminResult> DeleteAsync(string userName, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
