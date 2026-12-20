using System.Text.Json;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.StateMachines;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// 状态机验证矩阵：每个状态机逐一覆盖合法转换、非法转换、重复转换、并发转换、
/// 进程重启恢复、数据库中断恢复与版本不一致处理。
/// </summary>
public class StateMachineMatrixTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);

    private static StateTransitionContext Context(
        bool withReason = true,
        bool withEvidence = true,
        bool withCollectRecord = true,
        bool withRoles = true)
        => new()
        {
            Actor = "tester",
            OccurredAtUtc = Now,
            Roles = withRoles
                ? [AppRoles.Administrator, AppRoles.Engineer, AppRoles.Operator]
                : [],
            Reason = withReason ? "验证原因" : null,
            Evidence = withEvidence ? "证据-001" : null,
            CollectRecordMonthKey = withCollectRecord ? "202612" : null,
            CollectRecordId = withCollectRecord ? 1 : null,
            Source = "StateMachineMatrixTests"
        };

    private static StateTransitionContext MinimalContext()
    {
        var context = Context(withReason: false, withEvidence: false, withCollectRecord: false, withRoles: false);
        return context;
    }

    private static void VerifyMatrix<TState>(StateMachine<TState> machine)
        where TState : struct, Enum
    {
        var states = Enum.GetValues<TState>().Cast<TState>().ToList();
        var triggers = machine.Rules.Select(r => r.Trigger).Distinct(StringComparer.Ordinal).ToList();
        var fullContext = Context();

        foreach (var state in states)
        {
            Assert.True(machine.CanTransition(state, "__not-a-trigger__") == false,
                $"{machine.EntityType}: 未声明 trigger 不应可转换");

            foreach (var trigger in triggers)
            {
                var allowed = machine.CanTransition(state, trigger);
                var matching = machine.Rules.SingleOrDefault(rule =>
                    EqualityComparer<TState>.Default.Equals(rule.From, state)
                    && string.Equals(rule.Trigger, trigger, StringComparison.Ordinal));

                if (allowed)
                {
                    Assert.NotNull(matching);
                    var record = machine.Transition(state, trigger, fullContext, entityKey: "E-1");
                    Assert.Equal(machine.EntityType, record.EntityType);
                    Assert.Equal("E-1", record.EntityKey);
                    Assert.Equal(state, record.From);
                    Assert.Equal(matching!.To, record.To);
                    Assert.Equal(trigger, record.Trigger);
                    Assert.Equal(Now, record.OccurredAtUtc);
                    Assert.Equal("tester", record.Actor);
                    Assert.Equal("验证原因", record.Reason);
                    Assert.Equal("证据-001", record.Evidence);
                    Assert.Equal("202612:1", record.CollectRecordKey);

                    // 重复转换：同状态同 trigger 再次执行，必须遵循同一张流转表（要么仍是合法目标，要么明确拒绝）。
                    if (machine.CanTransition(record.To, trigger))
                    {
                        var repeated = machine.Transition(record.To, trigger, fullContext);
                        Assert.Equal(record.To, repeated.From);
                    }
                    else
                    {
                        var repeatEx = Assert.Throws<StateTransitionException>(
                            () => machine.Transition(record.To, trigger, fullContext));
                        Assert.Equal(machine.EntityType, repeatEx.EntityType);
                    }

                    // 必填约束：缺原因/证据/关联记录/角色时，规则要求的字段必须被拒绝。
                    var requiresAnything = matching.RequireReason || matching.RequireEvidence
                        || matching.RequireCollectRecord || matching.AllowedRoles is { Count: > 0 };
                    if (requiresAnything)
                    {
                        Assert.Throws<StateTransitionException>(
                            () => machine.Transition(state, trigger, MinimalContext()));
                    }
                    else
                    {
                        Assert.Equal(matching.To, machine.Transition(state, trigger, MinimalContext()).To);
                    }

                    // 操作人/时间/trigger 校验对所有合法转换都生效。
                    Assert.Throws<StateTransitionException>(() => machine.Transition(state, trigger,
                        fullContext with { Actor = "  " }));
                    Assert.Throws<StateTransitionException>(() => machine.Transition(state, trigger,
                        fullContext with { OccurredAtUtc = default }));
                    Assert.Throws<StateTransitionException>(() => machine.Transition(state, string.Empty, fullContext));
                }
                else
                {
                    Assert.Null(matching);
                    var ex = Assert.Throws<StateTransitionException>(
                        () => machine.Transition(state, trigger, fullContext));
                    Assert.Equal(machine.EntityType, ex.EntityType);
                    Assert.Equal(state.ToString(), ex.From);
                    Assert.Equal(trigger, ex.Trigger);
                }
            }
        }

        // 未定义状态值：任何 trigger 都必须被拒绝，不能落入默认分支。
        var undefinedState = (TState)Enum.ToObject(typeof(TState), 999);
        foreach (var trigger in triggers)
        {
            Assert.False(machine.CanTransition(undefinedState, trigger));
            var ex = Assert.Throws<StateTransitionException>(
                () => machine.Transition(undefinedState, trigger, fullContext));
            Assert.Equal(machine.EntityType, ex.EntityType);
        }
    }

    private static void VerifyConcurrentTransitions<TState>(StateMachine<TState> machine)
        where TState : struct, Enum
    {
        var rule = machine.Rules[0];
        var fullContext = Context();
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();

        Parallel.For(0, 200, i =>
        {
            try
            {
                var record = machine.Transition(rule.From, rule.Trigger, fullContext);
                Assert.Equal(rule.To, record.To);

                // 混入非法转换，验证并发下拒绝路径同样稳定。
                var illegalTrigger = "__illegal__" + i;
                Assert.Throws<StateTransitionException>(() => machine.Transition(rule.From, illegalTrigger, fullContext));
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        Assert.Empty(errors);
    }

    [Fact]
    public void Pallet_session_matrix_is_complete()
    {
        VerifyMatrix(PalletSessionTransitions.Machine);
        VerifyConcurrentTransitions(PalletSessionTransitions.Machine);
    }

    [Fact]
    public void Collect_record_matrix_is_complete()
    {
        VerifyMatrix(CollectRecordTransitions.Machine);
        VerifyConcurrentTransitions(CollectRecordTransitions.Machine);

        // 结果码与领域状态/判定的一致性。
        Assert.Equal(CollectRecordState.Pending, CollectRecordTransitions.Resolve(ResultCodes.Trigger, Judgement.None));
        Assert.Equal(CollectRecordState.Accepted, CollectRecordTransitions.Resolve(ResultCodes.Success, Judgement.Ok));
        Assert.Equal(CollectRecordState.Rejected, CollectRecordTransitions.Resolve(ResultCodes.Success, Judgement.Ng));
        Assert.Equal(CollectRecordState.Rejected, CollectRecordTransitions.Resolve(ResultCodes.QualityRejected, Judgement.Ng));
        Assert.Equal(CollectRecordState.Abnormal, CollectRecordTransitions.Resolve(ResultCodes.ProcessAbnormal, Judgement.Ng));
        Assert.Equal(CollectRecordState.Failed, CollectRecordTransitions.Resolve(ResultCodes.PlcReadFailed, Judgement.None));
        Assert.False(CollectRecordTransitions.IsConsistent(ResultCodes.Success, Judgement.Ng));
        Assert.False(CollectRecordTransitions.IsConsistent(ResultCodes.QualityRejected, Judgement.Ok));
        Assert.True(CollectRecordTransitions.IsConsistent(ResultCodes.QualityRejected, Judgement.Ng));
    }

    [Fact]
    public void Alarm_incident_matrix_is_complete()
    {
        VerifyMatrix(AlarmIncidentTransitions.Machine);
        VerifyConcurrentTransitions(AlarmIncidentTransitions.Machine);

        // 恢复不等于关闭；已恢复未接手的记录允许以“接手”记录责任人且仍保持 Recovered。
        var ackRecovered = AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Recovered,
            AlarmIncidentTransitions.TriggerAcknowledge,
            Context());
        Assert.Equal(AlarmIncidentState.Recovered, ackRecovered.To);
        Assert.Throws<StateTransitionException>(() => AlarmIncidentTransitions.Transition(
            AlarmIncidentState.Recovered,
            AlarmIncidentTransitions.TriggerClose,
            Context(withReason: false)));
    }

    [Fact]
    public void Quality_incident_matrix_is_complete_and_repeatable_take_is_idempotent()
    {
        VerifyMatrix(QualityIncidentTransitions.Machine);
        VerifyConcurrentTransitions(QualityIncidentTransitions.Machine);

        var first = QualityIncidentTransitions.Transition(
            QualityIncidentStatus.InProgress,
            QualityIncidentTransitions.TriggerTake,
            Context());
        var second = QualityIncidentTransitions.Transition(
            first.To,
            QualityIncidentTransitions.TriggerTake,
            Context());
        Assert.Equal(QualityIncidentStatus.InProgress, first.To);
        Assert.Equal(QualityIncidentStatus.InProgress, second.To);
    }

    [Fact]
    public void Mes_outbox_matrix_is_complete()
    {
        VerifyMatrix(MesOutboxTransitions.Machine);
        VerifyConcurrentTransitions(MesOutboxTransitions.Machine);
    }

    [Fact]
    public void Pending_write_back_matrix_is_complete()
    {
        VerifyMatrix(PendingWriteBackTransitions.Machine);
        VerifyConcurrentTransitions(PendingWriteBackTransitions.Machine);
    }

    [Fact]
    public void Configuration_version_matrix_is_complete_and_rejects_stale_version_actions()
    {
        VerifyMatrix(ConfigurationVersionTransitions.Machine);
        VerifyConcurrentTransitions(ConfigurationVersionTransitions.Machine);

        // 版本不一致（已回滚/已废弃版本）不能再发布、校验或重复回滚。
        foreach (var stale in new[]
                 {
                     ConfigurationVersionState.RolledBack,
                     ConfigurationVersionState.Deprecated,
                     ConfigurationVersionState.Published
                 })
        {
            Assert.Throws<StateTransitionException>(() => ConfigurationVersionTransitions.Transition(
                stale,
                ConfigurationVersionTransitions.TriggerPublish,
                Context()));
        }

        Assert.True(ConfigurationVersionTransitions.IsEffective(ConfigurationVersionState.Published));
        Assert.False(ConfigurationVersionTransitions.IsEffective(ConfigurationVersionState.RolledBack));

        // 配置发布领域事件：字段完整且事件类型正确。
        var published = new ConfigurationPublishedEvent
        {
            OccurredAtUtc = Now,
            Actor = "admin",
            RevisionId = 12,
            ConfigVersion = 3,
            Reason = "上线"
        };
        Assert.Equal(DomainEventType.ConfigurationPublished, published.Type);
    }

    [Fact]
    public void Process_restart_restores_state_machine_position_from_persisted_audit_json()
    {
        // 每个状态机都用同一路径验证：流转事实序列化（审计/落库）后，重启进程只凭恢复出的 To 状态继续流转。
        VerifyRecoveryAcrossRestart(PalletSessionTransitions.Machine);
        VerifyRecoveryAcrossRestart(CollectRecordTransitions.Machine);
        VerifyRecoveryAcrossRestart(AlarmIncidentTransitions.Machine);
        VerifyRecoveryAcrossRestart(QualityIncidentTransitions.Machine);
        VerifyRecoveryAcrossRestart(MesOutboxTransitions.Machine);
        VerifyRecoveryAcrossRestart(PendingWriteBackTransitions.Machine);
        VerifyRecoveryAcrossRestart(ConfigurationVersionTransitions.Machine);
    }

    private static void VerifyRecoveryAcrossRestart<TState>(StateMachine<TState> machine)
        where TState : struct, Enum
    {
        var firstRule = machine.Rules[0];
        var applied = machine.Transition(firstRule.From, firstRule.Trigger, Context(), "E-RESTART");

        // 持久化形态：ToAuditJson 写入审计/流转表，进程重启后从 JSON 还原当前状态。
        using var json = JsonDocument.Parse(applied.ToAuditJson());
        Assert.Equal(firstRule.From.ToString(), json.RootElement.GetProperty("from").GetString());
        Assert.Equal(firstRule.To.ToString(), json.RootElement.GetProperty("to").GetString());
        Assert.Equal(Now, applied.OccurredAtUtc);

        var restoredState = Enum.Parse<TState>(json.RootElement.GetProperty("to").GetString()!);
        Assert.Equal(firstRule.To, restoredState);

        // 重启后的状态机实例（同一规则表无内存状态）对恢复状态给出与内存中一致的可转换判断。
        foreach (var rule in machine.Rules.Where(r => EqualityComparer<TState>.Default.Equals(r.From, restoredState)))
        {
            Assert.True(machine.CanTransition(restoredState, rule.Trigger));
            Assert.Equal(rule.To, machine.Transition(restoredState, rule.Trigger, Context()).To);
        }

        Assert.False(machine.CanTransition(restoredState, "__illegal__"));
    }

    [Fact]
    public async Task Database_interruption_rolls_back_state_and_retry_recovers_pallet_session()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<RuntimeDbContext>().UseSqlite(connection).Options;
        await using (var setup = new RuntimeDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        long sessionId;
        var startedAt = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Unspecified);
        await using (var db = new RuntimeDbContext(options))
        {
            var session = PalletSessionStateMachine.Create("P-RESTART", startedAt);
            session.SerialNo = "S-RESTART";
            db.PalletSessions.Add(session);
            await db.SaveChangesAsync();
            sessionId = session.Id;
        }

        // 模拟进程重启：销毁上下文后用同一连接重新打开数据库，恢复出的状态仍是 Open。
        await using (var db = new RuntimeDbContext(options))
        {
            var restored = await db.PalletSessions.SingleAsync(x => x.Id == sessionId);
            Assert.Equal(SessionStatus.Open, restored.Status);
            Assert.True(PalletSessionTransitions.Machine.CanTransition(restored.Status, PalletSessionTransitions.TriggerComplete));

            // 数据库中断：事务写入后回滚，重启后仍应保持原状态。
            await using var tx = await db.Database.BeginTransactionAsync();
            PalletSessionStateMachine.CompleteLastStation(restored, DateTime.Now,
                closeReason: PalletSessionCloseReasons.LastStationCompleted);
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }

        await using (var db = new RuntimeDbContext(options))
        {
            var afterInterruption = await db.PalletSessions.AsNoTracking().SingleAsync(x => x.Id == sessionId);
            Assert.Equal(SessionStatus.Open, afterInterruption.Status);
            Assert.Null(afterInterruption.EndTime);

            // 恢复后重试同一合法转换：状态机校验通过并成功落库。
            var transition = PalletSessionTransitions.Transition(
                afterInterruption.Status,
                PalletSessionTransitions.TriggerComplete,
                Context(withReason: false, withEvidence: false, withCollectRecord: false));
            Assert.Equal(SessionStatus.Closed, transition.To);

            var entity = await db.PalletSessions.SingleAsync(x => x.Id == sessionId);
            PalletSessionStateMachine.CompleteLastStation(entity, DateTime.Now,
                closeReason: PalletSessionCloseReasons.LastStationCompleted);
            await db.SaveChangesAsync();
        }

        await using (var verify = new RuntimeDbContext(options))
        {
            var final = await verify.PalletSessions.AsNoTracking().SingleAsync(x => x.Id == sessionId);
            Assert.Equal(SessionStatus.Closed, final.Status);
            Assert.NotNull(final.EndTime);
            Assert.Equal(PalletSessionCloseReasons.LastStationCompleted, final.CloseReason);
        }
    }
}
