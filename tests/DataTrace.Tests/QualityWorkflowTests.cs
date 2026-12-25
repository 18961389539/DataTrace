using DataTrace.Application.Alarms;
using DataTrace.Application.Identity;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

public class QualityWorkflowTests
{
    [Fact]
    public async Task Workflow_advances_through_nine_steps_with_required_fields_and_review_return()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var config = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var station = await config.Stations.AsNoTracking().FirstAsync();
        var source = Record(12, station, "20261008-000012", Judgement.Ng);
        var verification = Record(24, station, "20261008-000024", Judgement.Ok);
        var collectQuery = new FakeCollectQuery
        {
            Records =
            {
                [("202610", source.Id)] = source,
                [("202610", verification.Id)] = verification
            }
        };
        var factory = context.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var store = new QualityIncidentStore(factory, collectQuery, new EmptyUserAdministration());
        var operatorActor = new QualityIncidentActor("operator", [AppRoles.Operator]);
        var engineer = new QualityIncidentActor("engineer", [AppRoles.Engineer]);

        var id = await store.CreateAsync(new CreateQualityIncidentRequest
        {
            RequestId = Guid.NewGuid(),
            MonthKey = "202610",
            RecordId = source.Id,
            Title = "压力超限",
            Description = "连续产品出现超限",
            Severity = QualityIncidentSeverity.High,
            StationId = station.Id,
            StationCode = station.Code,
            RecipeCode = source.RecipeCode,
            ScopeFrom = source.TriggerTime.Date,
            ScopeTo = source.TriggerTime.Date.AddDays(1).AddTicks(-1)
        }, operatorActor);

        var created = (await store.GetAsync(id))!;
        Assert.Equal(QualityWorkflowStep.Taken, created.Incident.WorkflowStep);
        Assert.Equal(QualityIncidentStatus.Open, created.Incident.Status);
        Assert.Null(created.Incident.Owner);

        // 不能跳过当前步骤。
        var wrongStep = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.RootCauseAnalysis,
                RootCauseCategory = "设备故障",
                RootCauseAnalysis = "跳过步骤"
            }, expectedVersion: 0, operatorActor));
        Assert.Contains("当前步骤是「接手」", wrongStep.Message);

        // 接手：缺少负责人被拒绝。
        var missingOwner = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand { Step = QualityWorkflowStep.Taken }, 0, operatorActor));
        Assert.Contains("负责人", missingOwner.Message);

        var taken = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.Taken,
            Owner = "operator"
        }, 0, operatorActor);
        Assert.Equal(1, taken.Version);
        Assert.Equal(QualityIncidentStatus.InProgress, taken.Status);
        Assert.Equal(QualityWorkflowStep.TemporaryMeasures, taken.CurrentStep);
        Assert.Contains("已完成「接手」", taken.Message);

        // 临时措施：空白被拒绝。
        var missingMeasures = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.TemporaryMeasures,
                TemporaryMeasures = " "
            }, 1, operatorActor));
        Assert.Contains("临时措施", missingMeasures.Message);

        var measures = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.TemporaryMeasures,
            TemporaryMeasures = "隔离在制品并停线排查",
            Reason = "防止继续产生 NG"
        }, 1, operatorActor);
        Assert.Equal(2, measures.Version);
        Assert.Equal(QualityWorkflowStep.RootCauseAnalysis, measures.CurrentStep);

        // 根因分析：两个必填项缺一不可。
        var missingRootCause = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.RootCauseAnalysis,
                RootCauseCategory = "设备故障"
            }, 2, operatorActor));
        Assert.Contains("根因分析", missingRootCause.Message);

        var rootCause = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.RootCauseAnalysis,
            RootCauseCategory = "设备故障",
            RootCauseAnalysis = "压力传感器零点漂移导致判定超限"
        }, 2, operatorActor);
        Assert.Equal(3, rootCause.Version);
        Assert.Equal(QualityWorkflowStep.CorrectiveActions, rootCause.CurrentStep);

        // 纠正措施：计划完成时间必填。
        var missingDue = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.CorrectiveActions,
                CorrectiveActions = "更换压力传感器并重新校准"
            }, 3, operatorActor));
        Assert.Contains("计划完成时间", missingDue.Message);

        var dueAt = DateTime.Today.AddDays(2).AddHours(18);
        var corrective = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.CorrectiveActions,
            CorrectiveActions = "更换压力传感器并重新校准",
            CorrectiveActionDueAt = dueAt
        }, 3, operatorActor);
        Assert.Equal(4, corrective.Version);
        Assert.Equal(QualityWorkflowStep.EffectivenessVerification, corrective.CurrentStep);

        // 效果验证：只有结论没有独立验证记录被拒绝。
        var missingVerification = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.EffectivenessVerification,
                VerificationResult = "复测合格"
            }, 4, operatorActor));
        Assert.Contains("验证采集记录", missingVerification.Message);

        await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.EffectivenessVerification,
                VerificationResult = "复测合格",
                VerificationMonthKey = "202610",
                VerificationRecordId = 999999
            }, 4, operatorActor));

        var verified = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.EffectivenessVerification,
            VerificationResult = "复测合格",
            VerificationMonthKey = "202610",
            VerificationRecordId = verification.Id
        }, 4, operatorActor);
        Assert.Equal(5, verified.Version);
        Assert.Equal(QualityIncidentStatus.PendingReview, verified.Status);
        Assert.Equal(QualityWorkflowStep.Review, verified.CurrentStep);

        // 复核只能由工程师或管理员执行。
        var forbidden = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.Review,
                ReviewApproved = true,
                ReviewComment = "操作员不能复核"
            }, 5, operatorActor));
        Assert.Contains("工程师或管理员", forbidden.Message);

        // 退回后退回纠正措施，保留有效验证证据。
        var rejected = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.Review,
            ReviewApproved = false,
            ReviewComment = "验证记录不充分，退回补充连续两件"
        }, 5, engineer);
        Assert.Equal(6, rejected.Version);
        Assert.Equal(QualityIncidentStatus.InProgress, rejected.Status);
        Assert.Equal(QualityWorkflowStep.CorrectiveActions, rejected.CurrentStep);
        Assert.Equal("已退回纠正措施", rejected.Message);

        var redone = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.CorrectiveActions,
            CorrectiveActions = "更换传感器并补充连续两件复测",
            CorrectiveActionDueAt = dueAt.AddDays(1)
        }, 6, operatorActor);
        Assert.Equal(7, redone.Version);
        Assert.Equal(QualityWorkflowStep.EffectivenessVerification, redone.CurrentStep);

        var verifiedAgain = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.EffectivenessVerification,
            VerificationResult = "连续两件复测合格"
        }, 7, operatorActor);
        Assert.Equal(8, verifiedAgain.Version);
        Assert.Equal(QualityIncidentStatus.PendingReview, verifiedAgain.Status);

        var closed = await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.Review,
            ReviewApproved = true,
            ReviewComment = "验证充分，同意关闭",
            VerificationResult = "连续两件复测合格"
        }, 8, engineer);
        Assert.Equal(9, closed.Version);
        Assert.Equal(QualityIncidentStatus.Closed, closed.Status);
        Assert.Equal(QualityWorkflowStep.Closed, closed.CurrentStep);

        var final = (await store.GetAsync(id))!;
        Assert.Equal("隔离在制品并停线排查", final.Incident.TemporaryMeasures);
        Assert.Equal("operator", final.Incident.TemporaryMeasuresBy);
        Assert.NotNull(final.Incident.TemporaryMeasuresAt);
        Assert.Equal("设备故障", final.Incident.RootCauseCategory);
        Assert.Equal("压力传感器零点漂移导致判定超限", final.Incident.RootCauseAnalysis);
        Assert.Equal("operator", final.Incident.RootCauseAnalyzedBy);
        Assert.Equal("更换传感器并补充连续两件复测", final.Incident.CorrectiveActions);
        Assert.Equal(dueAt.AddDays(1), final.Incident.CorrectiveActionDueAt);
        Assert.Equal("连续两件复测合格", final.Incident.VerificationResult);
        Assert.Equal("engineer", final.Incident.ReviewedBy);
        Assert.Equal("engineer", final.Incident.ClosedBy);
        Assert.Equal("验证充分，同意关闭", final.Incident.CloseReason);
        Assert.NotNull(final.Incident.ClosedAt);
        Assert.Equal(1, final.Evidence.Count(item => item.Purpose == QualityEvidencePurpose.Verification));
        Assert.Contains(final.Activities, item => item.Kind == QualityIncidentActivityKind.TemporaryMeasuresRecorded);
        Assert.Contains(final.Activities, item => item.Kind == QualityIncidentActivityKind.RootCauseAnalyzed);
        Assert.Contains(final.Activities, item => item.Kind == QualityIncidentActivityKind.CorrectiveActionsDefined);
        Assert.Contains(final.Activities, item => item.Kind == QualityIncidentActivityKind.EffectivenessVerified);
        Assert.Contains(final.Activities, item => item.Kind == QualityIncidentActivityKind.ReviewRejected);
        Assert.Contains(final.Activities, item => item.Kind == QualityIncidentActivityKind.Closed);

        // 已关闭后不能继续推进，版本与审计已落库。
        var closedAgain = await Assert.ThrowsAsync<QualityIncidentOperationException>(() =>
            store.CompleteStepAsync(id, new QualityIncidentStepCommand
            {
                Step = QualityWorkflowStep.Closed,
                Reason = "重复关闭"
            }, 9, engineer));
        Assert.Contains("已关闭", closedAgain.Message);
        var auditCount = await config.AuditLogs.CountAsync(log =>
            log.EntityType == "QualityIncident" && log.EntityKey == final.Incident.IncidentNumber);
        Assert.True(auditCount >= 9);
    }

    [Fact]
    public void Legacy_rows_resolve_current_step_from_status_and_every_step_declares_required_fields()
    {
        Assert.Equal(QualityWorkflowStep.Taken,
            QualityIncidentWorkflow.ResolveStep(QualityIncidentStatus.Open, QualityWorkflowStep.Discovered));
        Assert.Equal(QualityWorkflowStep.TemporaryMeasures,
            QualityIncidentWorkflow.ResolveStep(QualityIncidentStatus.InProgress, QualityWorkflowStep.Discovered));
        Assert.Equal(QualityWorkflowStep.Review,
            QualityIncidentWorkflow.ResolveStep(QualityIncidentStatus.PendingReview, QualityWorkflowStep.Discovered));
        Assert.Equal(QualityWorkflowStep.Closed,
            QualityIncidentWorkflow.ResolveStep(QualityIncidentStatus.Closed, QualityWorkflowStep.Discovered));
        Assert.Equal(QualityWorkflowStep.RootCauseAnalysis,
            QualityIncidentWorkflow.ResolveStep(QualityIncidentStatus.InProgress, QualityWorkflowStep.RootCauseAnalysis));

        Assert.Equal(9, QualityIncidentWorkflow.OrderedSteps.Length);
        for (var i = 0; i < QualityIncidentWorkflow.OrderedSteps.Length; i++)
        {
            var step = QualityIncidentWorkflow.OrderedSteps[i];
            Assert.NotEmpty(QualityIncidentWorkflow.RequiredFields(step));
            Assert.False(string.IsNullOrWhiteSpace(QualityIncidentWorkflow.Title(step)));
            if (i < QualityIncidentWorkflow.OrderedSteps.Length - 1)
            {
                Assert.Equal(QualityIncidentWorkflow.OrderedSteps[i + 1], QualityIncidentWorkflow.Next(step));
            }
        }

        var incident = new QualityIncident
        {
            Id = 1,
            Title = "压力超限",
            Description = "描述",
            Status = QualityIncidentStatus.Open,
            WorkflowStep = QualityWorkflowStep.Discovered
        };
        var missing = QualityIncidentWorkflow.MissingFields(
            QualityWorkflowStep.EffectivenessVerification,
            new QualityIncidentStepCommand { Step = QualityWorkflowStep.EffectivenessVerification },
            incident,
            evidenceCount: 1,
            hasVerificationEvidence: false);
        Assert.Contains("验证结论", missing);
        Assert.Contains("验证采集记录", missing);
    }

    [Fact]
    public async Task Workbench_counts_and_views_follow_sla_duplicate_and_high_frequency_rules()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var config = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var factory = context.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var store = new QualityIncidentStore(factory, new FakeCollectQuery(), new EmptyUserAdministration());
        var now = new DateTime(2026, 10, 8, 12, 0, 0);

        var a = Incident(1, "ST020", "MODEL-A", "operator", QualityIncidentSeverity.High,
            QualityIncidentStatus.InProgress, QualityWorkflowStep.TemporaryMeasures, now.AddHours(-7), now.AddMinutes(-5));
        var b = Incident(2, "ST020", "MODEL-A", null, QualityIncidentSeverity.Critical,
            QualityIncidentStatus.Open, QualityWorkflowStep.Taken, now.AddHours(-5), now.AddMinutes(-10));
        var c = Incident(3, "ST030", "MODEL-B", "engineer", QualityIncidentSeverity.Low,
            QualityIncidentStatus.PendingReview, QualityWorkflowStep.Review, now.AddHours(-1), now.AddMinutes(-15));
        var d = Incident(4, "ST020", "MODEL-A", "operator", QualityIncidentSeverity.Medium,
            QualityIncidentStatus.InProgress, QualityWorkflowStep.RootCauseAnalysis, now.AddHours(-2), now.AddMinutes(-20));
        var closed = Incident(5, "ST020", "MODEL-A", "operator", QualityIncidentSeverity.High,
            QualityIncidentStatus.Closed, QualityWorkflowStep.Closed, now.AddHours(-6), now.AddMinutes(-1));
        config.QualityIncidents.AddRange(a, b, c, d, closed);
        await config.SaveChangesAsync();

        var result = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            Viewer = "operator",
            Now = now,
            Take = 25
        });

        Assert.Equal(2, result.Counts.MyTodo);
        Assert.Equal(1, result.Counts.Unassigned);
        Assert.Equal(1, result.Counts.PendingReview);
        Assert.Equal(2, result.Counts.NearTimeout);
        Assert.Equal(1, result.Counts.Overdue);
        Assert.Equal(3, result.Counts.Duplicate);
        Assert.Equal(3, result.Counts.HighFrequencyStation);
        Assert.Equal(3, result.Counts.HighFrequencyRecipe);
        Assert.Equal(4, result.Items.Total);
        Assert.DoesNotContain(result.Items.Items, item => item.Id == closed.Id);

        var stationGroup = Assert.Single(result.Stations);
        Assert.Equal("ST020", stationGroup.Key);
        Assert.Equal(3, stationGroup.Total);
        Assert.Equal(3, stationGroup.OpenCount);
        var recipeGroup = Assert.Single(result.Recipes);
        Assert.Equal("MODEL-A", recipeGroup.Key);
        Assert.Equal(3, recipeGroup.Total);

        var mine = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.Mine,
            Viewer = "operator",
            Now = now
        });
        Assert.Equal(new[] { a.Id, d.Id }, mine.Items.Items.Select(item => item.Id).OrderBy(id => id).ToArray());

        var unassigned = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.Unassigned,
            Now = now
        });
        Assert.Equal(b.Id, Assert.Single(unassigned.Items.Items).Id);

        var review = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.PendingReview,
            Now = now
        });
        Assert.Equal(c.Id, Assert.Single(review.Items.Items).Id);

        var nearTimeout = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.NearTimeout,
            Now = now
        });
        Assert.Equal(new[] { b.Id, a.Id }, nearTimeout.Items.Items.Select(item => item.Id).ToArray());
        Assert.True(nearTimeout.Items.Items[0].IsOverdue);
        Assert.False(nearTimeout.Items.Items[1].IsOverdue);
        Assert.True(nearTimeout.Items.Items[1].IsNearTimeout);

        var duplicate = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.Duplicate,
            Now = now
        });
        Assert.Equal(3, duplicate.Items.Total);

        var hotStation = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.HighFrequencyStation,
            Now = now
        });
        Assert.Equal(3, hotStation.Items.Total);

        var hotRecipe = await store.GetWorkbenchAsync(new QualityIncidentWorkbenchQuery
        {
            View = QualityIncidentWorkbenchView.HighFrequencyRecipe,
            Now = now
        });
        Assert.Equal(3, hotRecipe.Items.Total);
    }

    [Fact]
    public async Task List_decoration_resolves_legacy_step_and_marks_near_timeout()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var config = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var factory = context.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var store = new QualityIncidentStore(factory, new FakeCollectQuery(), new EmptyUserAdministration());
        var now = DateTime.Now;
        config.QualityIncidents.Add(Incident(77, "ST020", "MODEL-A", "operator", QualityIncidentSeverity.High,
            QualityIncidentStatus.InProgress, QualityWorkflowStep.Discovered, now.AddHours(-7).AddMinutes(-30), now));
        await config.SaveChangesAsync();

        var result = await store.ListAsync(new QualityIncidentQuery { Keyword = "QI-WB-77" });
        var item = Assert.Single(result.Items);
        Assert.Equal(QualityWorkflowStep.TemporaryMeasures, item.WorkflowStep);
        Assert.True(item.IsNearTimeout);
        Assert.False(item.IsOverdue);
    }

    [Fact]
    public async Task Alarm_and_incident_are_linked_in_both_directions()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var config = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var station = await config.Stations.AsNoTracking().FirstAsync();
        var now = DateTime.Now;
        var sourceAlarm = new AlarmIncident
        {
            Key = "ng:link-source",
            Kind = (int)LineAlarmKind.ConsecutiveNg,
            Message = "ST020 连续 3 件 NG",
            StationId = station.Id,
            RaisedAt = now.AddMinutes(-10)
        };
        var linkedAlarm = new AlarmIncident
        {
            Key = "ng:link-evidence",
            Kind = (int)LineAlarmKind.ConsecutiveNg,
            Message = "关联证据报警",
            StationId = station.Id,
            RaisedAt = now.AddMinutes(-20)
        };
        var sameStationAlarm = new AlarmIncident
        {
            Key = "process:same-station",
            Kind = (int)LineAlarmKind.ConsecutiveProcess,
            Message = "同工站工艺异常",
            StationId = station.Id,
            RaisedAt = now.AddMinutes(-30)
        };
        var systemAlarm = new AlarmIncident
        {
            Key = "disk:same-station",
            Kind = (int)LineAlarmKind.DiskLow,
            Message = "数据盘空间不足",
            StationId = station.Id,
            RaisedAt = now.AddMinutes(-15)
        };
        var otherStationAlarm = new AlarmIncident
        {
            Key = "ng:other-station",
            Kind = (int)LineAlarmKind.ConsecutiveNg,
            Message = "其他工站连续 NG",
            StationId = station.Id + 1,
            RaisedAt = now.AddMinutes(-5)
        };
        config.AlarmIncidents.AddRange(sourceAlarm, linkedAlarm, sameStationAlarm, systemAlarm, otherStationAlarm);
        await config.SaveChangesAsync();

        var source = Record(41, station, "20261008-000041", Judgement.Ng);
        var collectQuery = new FakeCollectQuery
        {
            Records = { [("202610", source.Id)] = source }
        };
        var factory = context.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var store = new QualityIncidentStore(factory, collectQuery, new EmptyUserAdministration());
        var actor = new QualityIncidentActor("operator", [AppRoles.Operator]);
        var id = await store.CreateAsync(new CreateQualityIncidentRequest
        {
            RequestId = Guid.NewGuid(),
            MonthKey = "202610",
            RecordId = source.Id,
            Title = "连续 NG 质量异常",
            Description = "由报警转入质量异常",
            Severity = QualityIncidentSeverity.High,
            StationId = station.Id,
            StationCode = station.Code,
            RecipeCode = source.RecipeCode,
            SourceAlarmId = sourceAlarm.Id,
            ScopeFrom = now.Date,
            ScopeTo = now.Date.AddDays(1).AddTicks(-1)
        }, actor);

        linkedAlarm.QualityIncidentId = id;
        await config.SaveChangesAsync();

        var persistedSource = await config.AlarmIncidents.AsNoTracking().FirstAsync(item => item.Id == sourceAlarm.Id);
        Assert.Equal(id, persistedSource.QualityIncidentId);

        var related = await store.GetRelatedAlarmsAsync(id);
        Assert.Contains(related, item => item.Id == sourceAlarm.Id && item.IsSource);
        Assert.Contains(related, item => item.Id == linkedAlarm.Id && !item.IsSource);
        Assert.Contains(related, item => item.Id == sameStationAlarm.Id);
        Assert.DoesNotContain(related, item => item.Id == systemAlarm.Id);
        Assert.DoesNotContain(related, item => item.Id == otherStationAlarm.Id);
        Assert.All(related, item => Assert.False(string.IsNullOrWhiteSpace(item.Kind)));
        Assert.All(related, item => Assert.False(string.IsNullOrWhiteSpace(item.Status)));

        Assert.Empty(await store.GetRelatedAlarmsAsync(999999));
    }

    [Fact]
    public async Task Capa_closed_loop_tracks_owner_due_escalation_attachments_stats_and_full_trace()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var config = context.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var station = await config.Stations.AsNoTracking().FirstAsync();
        var source = Record(301, station, "20261008-000301", Judgement.Ng);
        var verification = Record(302, station, "20261008-000302", Judgement.Ok);
        var collectQuery = new FakeCollectQuery
        {
            Records =
            {
                [("202610", source.Id)] = source,
                [("202610", verification.Id)] = verification
            }
        };
        var factory = context.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var store = new QualityIncidentStore(factory, collectQuery, new EmptyUserAdministration());
        var operatorActor = new QualityIncidentActor("operator", [AppRoles.Operator]);
        var engineer = new QualityIncidentActor("engineer", [AppRoles.Engineer]);

        var dueAt = DateTime.Now.AddHours(6);
        var id = await store.CreateAsync(new CreateQualityIncidentRequest
        {
            RequestId = Guid.NewGuid(),
            MonthKey = "202610",
            RecordId = source.Id,
            Title = "CAPA 闭环压装压力超限",
            Description = "连续压装压力超限",
            Severity = QualityIncidentSeverity.High,
            Owner = "operator",
            DueAt = dueAt
        }, operatorActor);

        var created = (await store.GetAsync(id))!;
        Assert.Equal("operator", created.Incident.Owner);
        Assert.Equal(dueAt, created.Incident.DueAt);
        Assert.Equal("压力", created.Incident.PrimaryTagName);
        Assert.False(string.IsNullOrWhiteSpace(created.Incident.ShiftCode));
        var sourceEvidence = Assert.Single(created.Evidence);
        Assert.Equal(64, sourceEvidence.ContentHash.Length);
        Assert.Equal("CollectRecord", sourceEvidence.SourceType);

        // 超期自动升级：L1 -> L2 且幂等。
        var l1Count = await store.EscalateOverdueAsync(dueAt.AddHours(1));
        Assert.Equal(1, l1Count);
        var afterL1 = (await store.GetAsync(id))!;
        Assert.Equal(1, afterL1.Incident.EscalationLevel);
        Assert.Equal(AppRoles.Engineer, afterL1.Incident.EscalatedTo);

        var l1Repeat = await store.EscalateOverdueAsync(dueAt.AddHours(2));
        Assert.Equal(0, l1Repeat);

        var l2Count = await store.EscalateOverdueAsync(dueAt.AddHours(5));
        Assert.Equal(1, l2Count);
        var afterL2 = (await store.GetAsync(id))!;
        Assert.Equal(2, afterL2.Incident.EscalationLevel);
        Assert.Equal(AppRoles.Administrator, afterL2.Incident.EscalatedTo);

        // 上传证据文件并校验 SHA-256 哈希。
        var payload = "station,pressure\nST01,12.5\n"u8.ToArray();
        var attachment = await store.AddAttachmentAsync(
            id,
            new QualityIncidentAttachmentUpload(
                "pressure_trace.csv",
                "text/csv",
                payload,
                "DeviceExport",
                "PLC-LOG-001",
                QualityWorkflowStep.TemporaryMeasures),
            afterL2.Incident.Version,
            operatorActor);
        Assert.Equal(64, attachment.Sha256Hash.Length);
        Assert.Equal("DeviceExport", attachment.SourceType);
        Assert.Equal("PLC-LOG-001", attachment.SourceReference);

        var verifiedAttachment = await store.VerifyAttachmentAsync(id, attachment.Id);
        Assert.True(verifiedAttachment.FileExists);
        Assert.True(verifiedAttachment.IsIntact);

        // 走完 CAPA 全流程并关闭。
        var detail = (await store.GetAsync(id))!;
        var v = detail.Incident.Version;
        v = (await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.TemporaryMeasures,
            TemporaryMeasures = "隔离本批次在制品"
        }, v, operatorActor)).Version;
        v = (await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.RootCauseAnalysis,
            RootCauseCategory = "设备故障",
            RootCauseAnalysis = "伺服压装传感器漂移",
            PrimaryTagName = "压力"
        }, v, operatorActor)).Version;
        v = (await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.CorrectiveActions,
            CorrectiveActions = "更换传感器并重新标定",
            CorrectiveActionDueAt = DateTime.Now.AddDays(1),
            PreventiveActions = "增加开机点检互锁",
            HorizontalDeployment = "同型号全线 3 个压装工站同步排查"
        }, v, operatorActor)).Version;
        v = (await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.EffectivenessVerification,
            VerificationResult = "连续复测 5 件合格",
            VerificationMonthKey = "202610",
            VerificationRecordId = verification.Id
        }, v, operatorActor)).Version;
        await store.CompleteStepAsync(id, new QualityIncidentStepCommand
        {
            Step = QualityWorkflowStep.Review,
            ReviewApproved = true,
            ReviewComment = "CAPA 闭环完整，同意结案"
        }, v, engineer);

        // 四维根因统计。
        var stats = await store.GetRootCauseStatsAsync(new QualityRootCauseStatsQuery(ClosedOnly: true));
        Assert.Equal(1, stats.TotalIncidents);
        Assert.Single(stats.ByStation);
        Assert.Single(stats.ByRecipe);
        Assert.Single(stats.ByTag);
        Assert.Single(stats.ByShift);
        Assert.Equal("设备故障", stats.ByTag[0].TopCauseCategory);

        // 结案报表完整处理过程追溯。
        var report = await store.ListClosedReportAsync(new QualityIncidentClosedReportQuery());
        var row = Assert.Single(report.Items);
        Assert.Equal("operator", row.Owner);
        Assert.Equal("压力", row.PrimaryTagName);
        Assert.Equal("隔离本批次在制品", row.TemporaryMeasures);
        Assert.Equal("伺服压装传感器漂移", row.RootCauseAnalysis);
        Assert.Equal("更换传感器并重新标定", row.CorrectiveActions);
        Assert.Equal("增加开机点检互锁", row.PreventiveActions);
        Assert.Equal("同型号全线 3 个压装工站同步排查", row.HorizontalDeployment);
        Assert.Equal(verification.SerialNo, row.VerificationSerialNo);
        Assert.True(row.WasEscalated);
        Assert.Equal(1, row.AttachmentCount);
        Assert.True(row.TraceSteps.Count >= 6);
    }

    private static QualityIncident Incident(
        long id,
        string stationCode,
        string recipeCode,
        string? owner,
        QualityIncidentSeverity severity,
        QualityIncidentStatus status,
        QualityWorkflowStep step,
        DateTime createdAt,
        DateTime updatedAt)
        => new()
        {
            Id = id,
            RequestId = Guid.NewGuid(),
            IncidentNumber = $"QI-WB-{id:D2}",
            Title = $"异常 {id}",
            Description = "工作台口径测试",
            Severity = severity,
            Status = status,
            StationId = stationCode == "ST020" ? 101 : 102,
            StationCode = stationCode,
            RecipeCode = recipeCode,
            Owner = owner,
            CreatedBy = "seed",
            CreatedAt = createdAt,
            UpdatedAt = updatedAt,
            Version = 1,
            WorkflowStep = step
        };

    private static CollectRecord Record(long id, Station station, string serial, Judgement judgement)
        => new()
        {
            Id = id,
            SerialNo = serial,
            PalletCode = $"P{id:D4}",
            StationId = station.Id,
            StationCode = station.Code,
            RecipeCode = "MODEL-A",
            TriggerTime = new DateTime(2026, 10, 8, 10, 0, (int)(id % 60)),
            CompleteTime = new DateTime(2026, 10, 8, 10, 0, (int)(id % 60)).AddMilliseconds(250),
            Judgement = judgement,
            TagValues =
            [
                new TagValue
                {
                    TagName = "压力",
                    NumericValue = judgement == Judgement.Ng ? 12.5 : 9.8,
                    LowerLimit = 8,
                    UpperLimit = 12,
                    IsOutOfLimit = judgement == Judgement.Ng
                }
            ]
        };

    private sealed class FakeCollectQuery : ICollectQuery
    {
        public Dictionary<(string MonthKey, long RecordId), CollectRecord> Records { get; } = [];

        public Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new CollectQueryResult { Total = 0, Items = [] });

        public Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new SessionQueryResult { Total = 0, Items = [] });

        public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => Task.FromResult(Records.GetValueOrDefault((monthKey, recordId)));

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

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectSessionTrace>>([]);

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectSessionTrace>>([]);
    }

    private sealed class EmptyUserAdministration : IUserAdministration
    {
        public Task<IReadOnlyList<UserAccount>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<UserAccount>>([]);

        public Task<IReadOnlyList<UserAccount>> ListAssignableAsync(string actor, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<UserAccount>>([]);

        public Task<UserAdminResult> CreateAsync(string userName, string displayName, string password, string role, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UserAdminResult> UpdateAsync(string userName, string displayName, IReadOnlyList<string> roles, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UserAdminResult> UnlockAsync(string userName, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UserAdminResult> ResetPasswordAsync(string userName, string password, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UserAdminResult> ChangePasswordAsync(string userName, string currentPassword, string newPassword, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<UserAdminResult> DeleteAsync(string userName, string actor, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
