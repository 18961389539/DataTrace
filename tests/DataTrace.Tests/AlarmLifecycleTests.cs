using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

/// <summary>
/// 报警七态生命周期、去重规则、权限矩阵与生命周期审计的落地验证。
/// </summary>
public class AlarmLifecycleTests
{
    private static LineAlarm DeviceAlarm(
        string key = "custom:23:7",
        string message = "设备温度高",
        string deviceId = "DEV-7",
        string rawValue = "95.5") => new(
        key,
        LineAlarmKind.CustomDevice,
        message,
        StationId: 23,
        TagDefinitionId: 7,
        RecipeCode: "R1",
        DeviceId: deviceId,
        DeviceState: "运行/超温",
        Severity: AlarmSeverity.Critical,
        RawValue: rawValue,
        CollectRecordMonthKey: "202612",
        CollectRecordId: 1001);

    [Fact]
    public void Dedup_signature_uses_all_six_dimensions_and_business_window()
    {
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0);
        var signature = AlarmDeduplicationRules.ResolveSignature(DeviceAlarm(), t0);
        Assert.Equal(LineAlarmKind.CustomDevice, signature.Kind);
        Assert.Equal(23, signature.StationId);
        Assert.Equal(7, signature.TagDefinitionId);
        Assert.Equal("R1", signature.RecipeCode);
        Assert.Equal("DEV-7", signature.DeviceId);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0), signature.WindowStart);
        Assert.Equal(new DateTime(2026, 12, 1, 10, 5, 0), signature.WindowEnd);

        Assert.NotEqual(signature.Key, AlarmDeduplicationRules.ResolveSignature(DeviceAlarm(deviceId: "DEV-8"), t0).Key);
        Assert.NotEqual(signature.Key, AlarmDeduplicationRules.ResolveSignature(
            DeviceAlarm() with { RecipeCode = "R2" }, t0).Key);
        Assert.NotEqual(signature.Key, AlarmDeduplicationRules.ResolveSignature(
            DeviceAlarm() with { TagDefinitionId = 8 }, t0).Key);
        Assert.NotEqual(signature.Key, AlarmDeduplicationRules.ResolveSignature(
            DeviceAlarm() with { StationId = 24 }, t0).Key);
        Assert.NotEqual(signature.Key, AlarmDeduplicationRules.ResolveSignature(
            DeviceAlarm(), t0.AddMinutes(5)).Key);
    }

    [Fact]
    public void Merge_duplicate_updates_count_time_evidence_and_renotify_rules()
    {
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0);
        var existing = new AlarmIncidentDraft
        {
            Id = 1,
            Key = "custom:23:7",
            Kind = LineAlarmKind.CustomDevice,
            Message = "设备温度高",
            RaisedAt = t0,
            LastOccurredAt = t0,
            OccurrenceCount = 1,
            Severity = AlarmSeverity.Critical,
            StationId = 23,
            TagDefinitionId = 7,
            RecipeCode = "R1",
            DeviceId = "DEV-7",
            OccurrenceWindowStart = t0,
            OccurrenceWindowEnd = t0.AddMinutes(5),
            ExplicitStatus = AlarmIncidentState.Raised
        };
        existing = existing with
        {
            DedupKey = AlarmDeduplicationRules.ResolveSignature(DeviceAlarm(), t0).Key
        };

        var result = AlarmDeduplicationRules.MergeDuplicate(
            existing, DeviceAlarm(message: "设备温度仍高", rawValue: "96.0"), t0.AddMinutes(2));
        Assert.True(result.Merged);
        Assert.True(result.OccurrenceCountIncremented);
        Assert.True(result.LastOccurredAtUpdated);
        Assert.True(result.EvidenceKept);
        Assert.True(result.RenotifyOperator);
        Assert.Equal(2, result.Incident.OccurrenceCount);
        Assert.Equal(t0.AddMinutes(2), result.Incident.LastOccurredAt);
        Assert.Equal("设备温度仍高", result.Incident.Message);
        Assert.Equal("96.0", result.Incident.RawValue);

        // 不同设备即使 Key 相同也不能合并。
        var differentDevice = AlarmDeduplicationRules.MergeDuplicate(
            existing, DeviceAlarm(deviceId: "DEV-8"), t0.AddMinutes(2));
        Assert.False(differentDevice.Merged);
        Assert.Equal(1, differentDevice.Incident.OccurrenceCount);

        // 跨出时间窗不合并。
        var nextWindow = AlarmDeduplicationRules.MergeDuplicate(existing, DeviceAlarm(), t0.AddMinutes(6));
        Assert.False(nextWindow.Merged);

        // 极端策略可关闭合并、累加次数、最后时间、原始证据和重新通知。
        var noMerge = new AlarmDeduplicationPolicy(MergeDuplicates: false);
        Assert.False(AlarmDeduplicationRules.MergeDuplicate(existing, DeviceAlarm(), t0.AddMinutes(1), noMerge).Merged);
        var quiet = new AlarmDeduplicationPolicy(
            IncrementOccurrenceCount: false,
            UpdateLastOccurredAt: false,
            KeepRawEvidence: false,
            RenotifyOnMerge: false);
        var quietResult = AlarmDeduplicationRules.MergeDuplicate(existing, DeviceAlarm(), t0.AddMinutes(1), quiet);
        Assert.True(quietResult.Merged);
        Assert.False(quietResult.OccurrenceCountIncremented);
        Assert.False(quietResult.LastOccurredAtUpdated);
        Assert.False(quietResult.EvidenceKept);
        Assert.False(quietResult.RenotifyOperator);
        Assert.Equal(1, quietResult.Incident.OccurrenceCount);
        Assert.Equal(t0, quietResult.Incident.LastOccurredAt);
    }

    [Theory]
    [InlineData(AppRoles.Operator, AlarmOperation.View, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Operator, AlarmOperation.Acknowledge, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Operator, AlarmOperation.Close, AlarmPermissionLevel.Restricted)]
    [InlineData(AppRoles.Operator, AlarmOperation.Suppress, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Operator, AlarmOperation.ModifyRules, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Operator, AlarmOperation.DeleteRecords, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Engineer, AlarmOperation.View, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Engineer, AlarmOperation.Acknowledge, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Engineer, AlarmOperation.Close, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Engineer, AlarmOperation.Suppress, AlarmPermissionLevel.Restricted)]
    [InlineData(AppRoles.Engineer, AlarmOperation.ModifyRules, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Engineer, AlarmOperation.DeleteRecords, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Administrator, AlarmOperation.View, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Administrator, AlarmOperation.Acknowledge, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Administrator, AlarmOperation.Close, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Administrator, AlarmOperation.Suppress, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Administrator, AlarmOperation.ModifyRules, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Administrator, AlarmOperation.DeleteRecords, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Viewer, AlarmOperation.View, AlarmPermissionLevel.Allowed)]
    [InlineData(AppRoles.Viewer, AlarmOperation.Acknowledge, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Viewer, AlarmOperation.Close, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Viewer, AlarmOperation.Suppress, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Viewer, AlarmOperation.ModifyRules, AlarmPermissionLevel.Denied)]
    [InlineData(AppRoles.Viewer, AlarmOperation.DeleteRecords, AlarmPermissionLevel.Denied)]
    public void Permission_matrix_matches_single_shared_definition(
        string role, AlarmOperation operation, AlarmPermissionLevel expected)
    {
        Assert.Equal(expected, AlarmPermissions.LevelFor(operation, [role]));
    }

    [Fact]
    public void Restricted_permissions_are_enforced_with_facts()
    {
        var operatorClose = new AlarmPermissionFacts
        {
            Actor = "op1",
            AcknowledgedBy = "op1",
            Status = AlarmIncidentState.Recovered,
            HasReason = true
        };
        Assert.True(AlarmPermissions.Evaluate(AlarmOperation.Close, [AppRoles.Operator], operatorClose).Allowed);
        Assert.False(AlarmPermissions.Evaluate(AlarmOperation.Close, [AppRoles.Operator],
            operatorClose with { AcknowledgedBy = "op2" }).Allowed);
        Assert.False(AlarmPermissions.Evaluate(AlarmOperation.Close, [AppRoles.Operator],
            operatorClose with { Status = AlarmIncidentState.Acknowledged }).Allowed);
        Assert.False(AlarmPermissions.Evaluate(AlarmOperation.Close, [AppRoles.Operator],
            operatorClose with { HasReason = false }).Allowed);

        var engineerSuppress = new AlarmPermissionFacts
        {
            Actor = "eng1",
            HasReason = true,
            Status = AlarmIncidentState.Raised,
            SuppressFor = TimeSpan.FromHours(12)
        };
        Assert.True(AlarmPermissions.Evaluate(AlarmOperation.Suppress, [AppRoles.Engineer], engineerSuppress).Allowed);
        Assert.False(AlarmPermissions.Evaluate(AlarmOperation.Suppress, [AppRoles.Engineer],
            engineerSuppress with { SuppressFor = TimeSpan.FromHours(25) }).Allowed);
        Assert.False(AlarmPermissions.Evaluate(AlarmOperation.Suppress, [AppRoles.Engineer],
            engineerSuppress with { HasReason = false }).Allowed);
        Assert.True(AlarmPermissions.Evaluate(AlarmOperation.Suppress, [AppRoles.Administrator],
            engineerSuppress with { SuppressFor = TimeSpan.FromHours(48) }).Allowed);
        Assert.False(AlarmPermissions.Evaluate(AlarmOperation.DeleteRecords, [AppRoles.Administrator]).Allowed);

        Assert.Contains("操作员", AlarmPermissions.DescribeForHelp());
        Assert.Contains("24 小时", AlarmPermissions.DescribeForHelp());
        Assert.Contains("所有角色均不可", AlarmPermissions.DescribeForHelp());
    }

    [Fact]
    public async Task Raise_merges_same_fingerprint_in_window_and_keeps_every_raw_evidence()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0);

        await store.RaiseAsync(DeviceAlarm(), t0);
        var first = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(AlarmIncidentState.Raised, first.Status);
        Assert.True(first.NeedsOwner);
        Assert.True(first.StillActive);
        Assert.Equal(1, first.OccurrenceCount);
        Assert.Equal(1, first.EvidenceCount);
        Assert.Equal(AlarmSeverity.Critical, first.Severity);
        Assert.Equal(23, first.StationId);
        Assert.Equal(7, first.TagDefinitionId);
        Assert.Equal("R1", first.RecipeCode);
        Assert.Equal("DEV-7", first.DeviceId);
        Assert.NotNull(first.DedupKey);

        await store.RaiseAsync(DeviceAlarm(message: "设备温度仍高", rawValue: "96.0"), t0.AddMinutes(2));
        var merged = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(first.Id, merged.Id);
        Assert.Equal(2, merged.OccurrenceCount);
        Assert.Equal(t0.AddMinutes(2), merged.LastOccurredAt);
        Assert.Equal("设备温度仍高", merged.Message);
        Assert.Equal(2, merged.EvidenceCount);

        var evidences = await store.ListEvidencesAsync(first.Id);
        Assert.Equal([1, 2], evidences.Select(item => item.OccurrenceIndex).ToArray());
        Assert.Equal(["95.5", "96.0"], evidences.Select(item => item.RawValue ?? "").ToArray());
        Assert.All(evidences, item =>
        {
            Assert.Equal("R1", item.RecipeCode);
            Assert.Equal("DEV-7", item.DeviceId);
            Assert.Equal("运行/超温", item.DeviceState);
            Assert.Equal(23, item.StationId);
            Assert.Equal(7, item.TagDefinitionId);
        });

        var transitions = await store.ListTransitionsAsync(first.Id);
        Assert.Contains(transitions, item => item.Trigger == "Raise" && item.FromStatus == AlarmIncidentState.Raised);
        Assert.Contains(transitions, item => item.Trigger == "MergeDuplicate" && item.Reason == "重复报警合并");

        // 不同设备即使同 Key 同一时间窗也是新报警；同设备跨出时间窗另开一条。
        await store.RaiseAsync(DeviceAlarm(deviceId: "DEV-8"), t0.AddMinutes(1));
        await store.RaiseAsync(DeviceAlarm(), t0.AddMinutes(7));
        var all = await store.ListAttentionAsync();
        Assert.Equal(3, all.Count);
        Assert.Equal(3, all.Select(item => item.DedupKey).Distinct().Count());
    }

    [Fact]
    public async Task Lifecycle_keeps_ack_recover_close_distinct_and_writes_full_audit()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        var t0 = DateTime.Now.AddMinutes(-10);

        await store.RaiseAsync(DeviceAlarm(), t0);
        var raised = Assert.Single(await store.ListAttentionAsync());

        var ack = await store.AcknowledgeAsync(raised.Id, "operator");
        Assert.True(ack.Found);
        Assert.False(ack.AlreadyTaken);
        Assert.Equal(AlarmIncidentState.Acknowledged, ack.Status);

        var acknowledged = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(AlarmIncidentState.Acknowledged, acknowledged.Status);
        Assert.True(acknowledged.StillActive);
        Assert.False(acknowledged.NeedsOwner);
        Assert.Null(acknowledged.ClearedAt);
        Assert.Null(acknowledged.ClosedAt);

        // 已接手不等于已恢复：仍在发生的报警不能由操作员关闭，工程师关闭也会被状态机拒绝。
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.CloseAsync(raised.Id, "operator", "提前关闭"));
        await Assert.ThrowsAsync<DataTrace.Domain.StateMachines.StateTransitionException>(() =>
            store.CloseAsync(raised.Id, "engineer", "提前关闭"));

        // 条件消失后只进入已恢复，不自动关闭。
        await store.ApplyAsync([], DateTime.Now);
        var recovered = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(AlarmIncidentState.Recovered, recovered.Status);
        Assert.NotNull(recovered.ClearedAt);
        Assert.Null(recovered.ClosedAt);
        Assert.False(recovered.StillActive);
        Assert.Equal("operator", recovered.AcknowledgedBy);

        var closed = await store.CloseAsync(
            raised.Id,
            "operator",
            "现场确认条件已恢复",
            deviceState: "停机/已检查",
            collectRecordMonthKey: "202612",
            collectRecordId: 1001,
            qualityIncidentId: 55);
        Assert.True(closed.Found);
        Assert.True(closed.Changed);
        Assert.Equal(AlarmIncidentState.Recovered, closed.FromStatus);
        Assert.Equal(AlarmIncidentState.Closed, closed.ToStatus);

        Assert.Empty(await store.ListAttentionAsync());
        var recent = Assert.Single(await store.ListRecentClosedAsync(10));
        Assert.Equal(AlarmIncidentState.Closed, recent.Status);
        Assert.Equal("operator", recent.ClosedBy);
        Assert.Equal("现场确认条件已恢复", recent.CloseReason);
        Assert.NotNull(recent.ClosedAt);
        Assert.Equal(55, recent.QualityIncidentId);

        var transitions = await store.ListTransitionsAsync(raised.Id);
        Assert.Equal(["Raise", "Acknowledge", "RecoverCondition", "Close"], transitions.Select(item => item.Trigger).ToArray());
        var closing = transitions[^1];
        Assert.Equal(AlarmIncidentState.Recovered, closing.FromStatus);
        Assert.Equal(AlarmIncidentState.Closed, closing.ToStatus);
        Assert.Equal("operator", closing.Actor);
        Assert.Equal("现场确认条件已恢复", closing.Reason);
        Assert.Equal("停机/已检查", closing.DeviceState);
        Assert.Equal("202612", closing.CollectRecordMonthKey);
        Assert.Equal(1001, closing.CollectRecordId);
        Assert.Equal(55, closing.QualityIncidentId);
        Assert.True(closing.OccurredAt >= t0);

        // 普通审计日志也写下动作与操作人。
        var factory = context.Scope.ServiceProvider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var audit = await db.AuditLogs.AsNoTracking()
            .Where(item => item.Action == "CloseAlarm" && item.EntityKey == raised.Key)
            .SingleAsync();
        Assert.Equal("operator", audit.UserName);
    }

    [Fact]
    public async Task Operator_cannot_close_others_alarm_and_permissions_guard_actions()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        var t0 = DateTime.Now.AddMinutes(-5);

        await store.RaiseAsync(DeviceAlarm(), t0);
        var first = Assert.Single(await store.ListAttentionAsync());
        await store.AcknowledgeAsync(first.Id, "engineer");
        await store.ApplyAsync([], DateTime.Now);
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.CloseAsync(first.Id, "operator", "越权关闭他人接手的报警"));

        // 操作员不能抑制；工程师抑制必须填写原因且不超过 24 小时。
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.SuppressAsync(first.Id, "operator", "操作员不应能抑制"));
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.SuppressAsync(first.Id, "engineer", "", TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.SuppressAsync(first.Id, "engineer", "计划检修", TimeSpan.FromHours(25)));

        // 已恢复报警工程师仍可关闭；随后新报警验证工程师在 24 小时内可抑制，管理员可关闭被抑制项。
        var engineerClose = await store.CloseAsync(first.Id, "engineer", "复核后关闭");
        Assert.Equal(AlarmIncidentState.Closed, engineerClose.ToStatus);

        await store.RaiseAsync(DeviceAlarm(key: "custom:23:8", deviceId: "DEV-8"), DateTime.Now);
        var second = (await store.ListAttentionAsync()).Single(item => item.Id != first.Id);
        var suppressed = await store.SuppressAsync(second.Id, "engineer", "计划检修", TimeSpan.FromHours(8));
        Assert.True(suppressed.Changed);
        Assert.Equal(AlarmIncidentState.Suppressed, suppressed.ToStatus);
        var suppressedDraft = (await store.ListAttentionAsync()).Single(item => item.Id == second.Id);
        Assert.True(suppressedDraft.IsSuppressed);
        Assert.NotNull(suppressedDraft.SuppressedUntil);
        var adminClose = await store.CloseAsync(second.Id, "admin", "检修完成关闭");
        Assert.Equal(AlarmIncidentState.Closed, adminClose.ToStatus);
    }

    [Fact]
    public async Task Investigate_and_escalate_are_audited_states_and_cannot_skip_ack()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        await store.RaiseAsync(DeviceAlarm(), DateTime.Now.AddMinutes(-3));
        var item = Assert.Single(await store.ListAttentionAsync());

        // 未接手不能直接进入处理中。
        await Assert.ThrowsAsync<DataTrace.Domain.StateMachines.StateTransitionException>(() =>
            store.InvestigateAsync(item.Id, "operator", "试图跳过接手"));

        await store.AcknowledgeAsync(item.Id, "operator");
        var investigate = await store.InvestigateAsync(item.Id, "operator", "开始排查温度探头");
        Assert.True(investigate.Changed);
        Assert.Equal(AlarmIncidentState.Investigating, investigate.ToStatus);

        var escalated = await store.EscalateAsync(item.Id, "operator", "需要设备厂商支援");
        Assert.True(escalated.Changed);
        Assert.Equal(AlarmIncidentState.Escalated, escalated.ToStatus);
        var afterEscalate = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(AlarmIncidentState.Escalated, afterEscalate.Status);
        Assert.True(afterEscalate.NeedsOwner);

        await store.ApplyAsync([], DateTime.Now);
        var recovered = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(AlarmIncidentState.Recovered, recovered.Status);
        await store.CloseAsync(item.Id, "admin", "厂商更换探头后关闭");

        var transitions = await store.ListTransitionsAsync(item.Id);
        Assert.Equal(
            ["Raise", "Acknowledge", "Investigate", "Escalate", "RecoverCondition", "Close"],
            transitions.Select(t => t.Trigger).ToArray());
        Assert.Equal("开始排查温度探头", transitions.Single(t => t.Trigger == "Investigate").Reason);
        Assert.Equal("需要设备厂商支援", transitions.Single(t => t.Trigger == "Escalate").Reason);
        Assert.Equal("operator", transitions.Single(t => t.Trigger == "Escalate").Actor);
    }

    [Fact]
    public async Task Hundred_simultaneous_alarms_cluster_and_identify_primary_root_cause()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        var t0 = new DateTime(2026, 12, 25, 10, 0, 0);

        var alarms = Enumerable.Range(1, 99)
            .Select(i => new LineAlarm(
                $"custom:23:{i}",
                LineAlarmKind.CustomDevice,
                $"设备派生报警 {i}",
                StationId: 23,
                TagDefinitionId: i,
                DeviceId: "DEV-MAIN",
                Severity: AlarmSeverity.High))
            .Append(new LineAlarm(
                "fault:23",
                LineAlarmKind.StationFault,
                "23号工站PLC通讯总故障",
                StationId: 23,
                DeviceId: "DEV-MAIN",
                Severity: AlarmSeverity.Critical))
            .ToList();

        var attention = await store.ApplyAsync(alarms, t0);
        Assert.Equal(100, attention.Count);

        var root = Assert.Single(attention, item => item.IsRootCause);
        Assert.Equal("fault:23", root.Key);
        Assert.Null(root.RootIncidentId);
        Assert.Null(root.ParentIncidentId);
        Assert.All(attention.Where(item => item.Id != root.Id), dep =>
        {
            Assert.False(dep.IsRootCause);
            Assert.Equal(root.Id, dep.RootIncidentId);
            Assert.Equal(root.Id, dep.ParentIncidentId);
            Assert.Equal(root.ClusterKey, dep.ClusterKey);
        });

        var primary = AlarmCorrelationRules.SelectPrimaryRootCause(attention);
        Assert.NotNull(primary);
        Assert.Equal(root.Id, primary!.Id);

        var timeline = await store.ListStormTimelineAsync(10);
        var storm = Assert.Single(timeline);
        Assert.Equal("fault:23", storm.RootCauseKey);
        Assert.Equal(100, storm.TotalIncidents);
        Assert.Equal(99, storm.DependentCount);
        Assert.True(storm.StillActive);
    }

    [Fact]
    public async Task Suppress_requires_reason_and_expiry_and_auto_resumes_when_expired()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        var t0 = DateTime.Now.AddHours(-2);
        var alarm = DeviceAlarm();

        await store.RaiseAsync(alarm, t0);
        var item = Assert.Single(await store.ListAttentionAsync());

        // 管理员暂挂也必须提供原因与有效失效时长。
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.SuppressAsync(item.Id, "admin", "", TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<AlarmPermissionDeniedException>(() =>
            store.SuppressAsync(item.Id, "admin", "临时屏蔽", TimeSpan.Zero));

        var suppressed = await store.SuppressAsync(item.Id, "engineer", "设备点检暂挂", TimeSpan.FromMinutes(30));
        Assert.Equal(AlarmIncidentState.Suppressed, suppressed.ToStatus);

        // 未到期前保持 Suppressed，即使条件短暂消失也不会提前变成当前故障。
        var mid = await store.ApplyAsync([alarm], DateTime.Now.AddMinutes(5));
        Assert.Equal(AlarmIncidentState.Suppressed, Assert.Single(mid).Status);

        // 到期后自动恢复为 Raised，并写入 AutoResumedAt 与审计记录。
        var afterExpiry = await store.ApplyAsync([alarm], DateTime.Now.AddHours(1));
        var resumed = Assert.Single(afterExpiry);
        Assert.Equal(AlarmIncidentState.Raised, resumed.Status);
        Assert.True(resumed.NeedsOwner);
        Assert.NotNull(resumed.AutoResumedAt);

        var transitions = await store.ListTransitionsAsync(item.Id);
        Assert.Contains(transitions, t => t.Trigger == DataTrace.Domain.StateMachines.AlarmIncidentTransitions.TriggerResume && t.Actor == "alarm-monitor");
    }

    [Fact]
    public async Task Recovered_alarms_are_not_counted_as_current_faults_and_actor_is_required()
    {
        await using var context = await InfrastructureContext.CreateAsync();
        var store = CreateStore(context);
        var t0 = DateTime.Now.AddMinutes(-20);

        await store.RaiseAsync(DeviceAlarm(key: "custom:23:1", deviceId: "DEV-1"), t0);
        var active = Assert.Single(await store.ListAttentionAsync());

        // 每次接手、升级、关闭必须有操作人。
        await Assert.ThrowsAsync<ArgumentException>(() => store.AcknowledgeAsync(active.Id, " "));
        await Assert.ThrowsAsync<ArgumentException>(() => store.EscalateAsync(active.Id, "", "升级原因"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CloseAsync(active.Id, "", "关闭原因"));

        await store.AcknowledgeAsync(active.Id, "operator");
        // 条件消失 -> Recovered，不再是当前故障（StillActive == false）。
        await store.ApplyAsync([], t0.AddMinutes(10));
        var recovered = Assert.Single(await store.ListAttentionAsync());
        Assert.Equal(AlarmIncidentState.Recovered, recovered.Status);
        Assert.False(recovered.StillActive);

        var analyticsBeforeClose = await store.GetAnalyticsAsync();
        Assert.Equal(0, analyticsBeforeClose.OpenAlarms);
        Assert.Equal(1, analyticsBeforeClose.RecoveredAlarms);
        Assert.True(analyticsBeforeClose.AverageAcknowledgeMinutes >= 0);
        Assert.True(analyticsBeforeClose.AverageRecoveryMinutes >= 9.9);

        await store.CloseAsync(active.Id, "operator", "现场已复位");
        var analyticsAfterClose = await store.GetAnalyticsAsync();
        Assert.Contains(analyticsAfterClose.CloseReasons!, r => r.Reason == "现场已复位" && r.Count == 1);
        Assert.NotEmpty(analyticsAfterClose.StationRankings!);
        Assert.NotEmpty(analyticsAfterClose.LineRankings!);
    }

    private static AlarmIncidentStore CreateStore(InfrastructureContext context)
    {
        var provider = context.Scope.ServiceProvider;
        var factory = provider.GetRequiredService<IDbContextFactory<ConfigDbContext>>();
        var audit = provider.GetRequiredService<IAuditLogger>();
        return new AlarmIncidentStore(factory, audit, new FakeAlarmActorDirectory());
    }

    private sealed class FakeAlarmActorDirectory : IAlarmActorDirectory
    {
        private static readonly Dictionary<string, string[]> Roles = new(StringComparer.OrdinalIgnoreCase)
        {
            ["operator"] = [AppRoles.Operator],
            ["engineer"] = [AppRoles.Engineer],
            ["admin"] = [AppRoles.Administrator],
            ["viewer"] = [AppRoles.Viewer]
        };

        public Task<IReadOnlyList<string>> GetRolesAsync(string userName, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(
                Roles.TryGetValue(userName, out var roles) ? roles : []);
    }
}
