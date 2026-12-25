using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Mes;
using DataTrace.Application.Quality;
using DataTrace.Application.Realtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public class WorkbenchTodoTests : WebTestBase
{
    public WorkbenchTodoTests()
    {
        Context.Services.AddSingleton<RoleWorkspaceService>();
    }

    private static TagQualityFinding Finding(int tagId) => new(
        $"f-{tagId}",
        TagAnomalyKind.StuckValue,
        1,
        "ST-01",
        "压装",
        tagId,
        $"压力{tagId}",
        "压力长期不变",
        "检查地址或设备更新",
        "连续 10 个周期无变化",
        DateTime.Now.AddMinutes(-5),
        30,
        0.9,
        false,
        null);

    [Fact]
    public void Operator_workbench_lists_todo_counts_and_links()
    {
        UseRole(AppRoles.Operator);
        Config.WorkOrders.Add(new WorkOrder
        {
            Id = 1,
            Code = "WO-01",
            PlannedQuantity = 20,
            IsCurrent = true,
            Status = WorkOrderStatus.InProgress
        });

        var alarms = new Mock<IAlarmIncidents>();
        alarms.Setup(a => a.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new AlarmIncidentDraft { Key = "a1", Message = "主轴过载", ExplicitStatus = AlarmIncidentState.Raised, Severity = AlarmSeverity.Critical },
                new AlarmIncidentDraft { Key = "a2", Message = "已关闭报警", ExplicitStatus = AlarmIncidentState.Closed }
            ]);
        var trace = new Mock<IProductTraceabilityService>();
        trace.Setup(t => t.ListPendingRetestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProductReworkRecord { ProductSerialNo = "SN-001", Result = ProductReworkResult.Pending },
                new ProductReworkRecord { ProductSerialNo = "SN-002", Result = ProductReworkResult.Pending }
            ]);
        var incidents = new Mock<IQualityIncidentService>();
        incidents.Setup(i => i.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentListResult { Items = [], Total = 0 });
        incidents.Setup(i => i.GetWorkbenchAsync(It.IsAny<QualityIncidentWorkbenchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentWorkbenchResult
            {
                Counts = new QualityIncidentWorkbenchCounts { PendingReview = 3 },
                Stations = [],
                Recipes = [],
                Items = new QualityIncidentListResult { Items = [], Total = 0 }
            });
        Context.Services.AddSingleton(alarms.Object);
        Context.Services.AddSingleton(trace.Object);
        Context.Services.AddSingleton(incidents.Object);

        var cut = Context.Render<Workbench>();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll("tr[data-todo-key]").Count));

        Assert.Contains("操作员工作台", cut.Find(".dt-page-title").TextContent);
        Assert.Equal("1", cut.Find("[data-testid=todo-count-alarms-to-take]").TextContent.Trim());
        Assert.Equal("2", cut.Find("[data-testid=todo-count-retest-pending]").TextContent.Trim());
        Assert.Equal("20", cut.Find("[data-testid=todo-count-workorder-unfinished]").TextContent.Trim());
        Assert.Equal("3", cut.Find("[data-testid=todo-count-incidents-confirm]").TextContent.Trim());
        Assert.Contains("共 6 项待处理", cut.Find("[data-testid=todo-total]").TextContent);
        Assert.Equal("/alarms?group=NeedsOwner", cut.Find("tr[data-todo-key=\"alarms-to-take\"] a").GetAttribute("href"));
        Assert.Equal("/query?judge=Ng", cut.Find("tr[data-todo-key=\"retest-pending\"] a").GetAttribute("href"));
        Assert.Equal("/config/workorders", cut.Find("tr[data-todo-key=\"workorder-unfinished\"] a").GetAttribute("href"));
        Assert.Equal("/quality/incidents?queue=review", cut.Find("tr[data-todo-key=\"incidents-confirm\"] a").GetAttribute("href"));
        Assert.Contains("主轴过载", cut.Find("tr[data-todo-key=\"alarms-to-take\"]").TextContent);
        Assert.Equal(5, cut.FindAll(".dt-workbench-card").Count);
    }

    [Fact]
    public void Engineer_workbench_shows_todos_and_refreshes_on_realtime_change()
    {
        UseRole(AppRoles.Engineer);
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station { Id = 1, Code = "ST-01", Name = "压装", PlcConnectionId = 2, Sequence = 1, Enabled = true }
            ]
        };
        Config.PendingReviews.Add(new ConfigurationReviewRecord(
            1, 11, 3, "engineer-a", DateTime.Now.AddMinutes(-30), null, null,
            ConfigurationReviewDecision.Pending, null, false, null, null, null, null, null));

        RuntimeStatus.UpsertStation(new StationRuntimeStatus
        {
            StationId = 1,
            StationCode = "ST-01",
            State = StationRuntimeState.Fault
        });
        RuntimeStatus.UpsertPlc(new PlcRuntimeStatus
        {
            PlcConnectionId = 3,
            Name = "PLC-3",
            Connected = false,
            State = PlcConnectionState.Disconnected,
            FailureStreak = 2
        });

        var diagnosis = new Mock<ITagQualityDiagnosisService>();
        diagnosis.SetupGet(d => d.Current)
            .Returns(new TagQualityDiagnosisReport(DateTime.Now, TimeSpan.FromHours(1), [Finding(1), Finding(2)], 2, 100, "2 项待处置"));
        var drafts = new Mock<IConfigDraftStore>();
        drafts.Setup(d => d.ListKeysAsync("", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["station:1", "plc:2"]);
        var mes = new Mock<IMesReconciliationService>();
        mes.Setup(m => m.BuildAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MesReconciliationReport
            {
                GeneratedAt = DateTime.Now,
                Differences =
                [
                    new MesReconciliationDifference(MesReconciliationDifferenceKind.DeadLetter, "WO-01", "A", "2026-12", null, null, "SN-1", "P1", null, "超时", DateTime.Now),
                    new MesReconciliationDifference(MesReconciliationDifferenceKind.RetryWaiting, "WO-01", "A", "2026-12", null, null, "SN-2", "P1", null, "待重试", DateTime.Now),
                    new MesReconciliationDifference(MesReconciliationDifferenceKind.BusinessRejected, "WO-01", "A", "2026-12", null, null, "SN-3", "P1", null, "业务拒收", DateTime.Now)
                ]
            });
        var trace = new Mock<IProductTraceabilityService>();
        trace.Setup(t => t.ListEquipmentAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TestEquipment { Id = 1, Code = "EQ-01", Name = "扭矩仪", Enabled = true, NextCalibrationDueAt = DateTime.Now.AddDays(5) },
                new TestEquipment { Id = 2, Code = "EQ-02", Name = "气密仪", Enabled = true, NextCalibrationDueAt = DateTime.Now.AddDays(90) }
            ]);
        Context.Services.AddSingleton(diagnosis.Object);
        Context.Services.AddSingleton<IConfigDraftStore>(drafts.Object);
        Context.Services.AddSingleton(mes.Object);
        Context.Services.AddSingleton(trace.Object);

        var cut = Context.Render<Workbench>();
        cut.WaitForAssertion(() => Assert.Equal(7, cut.FindAll("tr[data-todo-key]").Count));

        Assert.Contains("工程师工作台", cut.Find(".dt-page-title").TextContent);
        Assert.Contains("mud-button-filled", cut.FindAll("button").First(b => b.TextContent.Contains("工程师模式")).ClassName);
        Assert.DoesNotContain("仪表盘个性化", cut.Markup);
        Assert.Equal("2", cut.Find("[data-testid=todo-count-comm-fault-stations]").TextContent.Trim());
        Assert.Equal("2", cut.Find("[data-testid=todo-count-data-anomaly-tags]").TextContent.Trim());
        Assert.Equal("2", cut.Find("[data-testid=todo-count-config-drafts]").TextContent.Trim());
        Assert.Equal("3", cut.Find("[data-testid=todo-count-mes-upload-failures]").TextContent.Trim());
        Assert.Equal("1", cut.Find("[data-testid=todo-count-equipment-calibration-due]").TextContent.Trim());
        Assert.Equal("1", cut.Find("[data-testid=todo-count-config-reviews-pending]").TextContent.Trim());
        Assert.Contains("共 11 项待处理", cut.Find("[data-testid=todo-total]").TextContent);
        Assert.Equal("/diagnostics#diag-plc", cut.Find("tr[data-todo-key=\"comm-fault-stations\"] a").GetAttribute("href"));
        Assert.Equal("/diagnostics/tag-quality", cut.Find("tr[data-todo-key=\"data-anomaly-tags\"] a").GetAttribute("href"));
        Assert.Equal("/config/settings#versions", cut.Find("tr[data-todo-key=\"config-reviews-pending\"] a").GetAttribute("href"));

        RuntimeStatus.UpsertStation(new StationRuntimeStatus
        {
            StationId = 4,
            StationCode = "ST-04",
            State = StationRuntimeState.Fault
        });
        cut.WaitForAssertion(() =>
            Assert.Equal("3", cut.Find("[data-testid=todo-count-comm-fault-stations]").TextContent.Trim()));
    }

    [Fact]
    public void Quality_engineer_workbench_tracks_incidents_streaks_actions_batches_and_recurrence()
    {
        UseRole(AppRoles.QualityEngineer);
        var now = DateTime.Now;
        var incidents = new Mock<IQualityIncidentService>();
        incidents.Setup(i => i.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentListResult
            {
                Total = 2,
                Items =
                [
                    new QualityIncidentListItem
                    {
                        IncidentNumber = "QI-001",
                        Title = "压装力超上限",
                        StationCode = "ST-01",
                        RecipeCode = "R01",
                        CreatedAt = now,
                        WorkflowStep = QualityWorkflowStep.EffectivenessVerification
                    },
                    new QualityIncidentListItem
                    {
                        IncidentNumber = "QI-000",
                        Title = "历史已关闭异常",
                        StationCode = "ST-01",
                        RecipeCode = "R01",
                        CreatedAt = now.AddDays(-1),
                        WorkflowStep = QualityWorkflowStep.Closed,
                        Status = QualityIncidentStatus.Closed
                    }
                ]
            });
        incidents.Setup(i => i.GetWorkbenchAsync(It.IsAny<QualityIncidentWorkbenchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentWorkbenchResult
            {
                Counts = new QualityIncidentWorkbenchCounts
                {
                    Duplicate = 2,
                    PendingReview = 1,
                    TodayNew = 1,
                    AwaitingVerification = 1
                },
                Stations = [],
                Recipes = [],
                Items = new QualityIncidentListResult
                {
                    Total = 2,
                    Items =
                    [
                        new QualityIncidentListItem
                        {
                            IncidentNumber = "QI-001",
                            Title = "压装力超上限",
                            StationCode = "ST-01",
                            RecipeCode = "R01",
                            CreatedAt = now,
                            WorkflowStep = QualityWorkflowStep.EffectivenessVerification
                        }
                    ]
                }
            });

        var hub = new Mock<IRuntimeStatusHub>();
        hub.SetupGet(h => h.Stations).Returns((IReadOnlyList<StationRuntimeStatus>)[]);
        hub.SetupGet(h => h.Plcs).Returns((IReadOnlyList<PlcRuntimeStatus>)[]);
        hub.SetupGet(h => h.NgStreaks).Returns((IReadOnlyList<StationNgStreak>)
        [
            new StationNgStreak(1, "ST-01", 3, StationStreakKind.Quality),
            new StationNgStreak(2, "ST-02", 2, StationStreakKind.Quality),
            new StationNgStreak(3, "ST-03", 4, StationStreakKind.Process)
        ]);
        hub.SetupGet(h => h.DriftNotices).Returns((IReadOnlyList<TagDriftNotice>)
        [
            new TagDriftNotice(1, "ST-01", 10, "温度", "连续 7 点下降")
        ]);
        hub.SetupGet(h => h.WarningStreaks).Returns((IReadOnlyList<TagWarningStreak>)
        [
            new TagWarningStreak(2, "ST-02", 20, "压力", 3)
        ]);

        var trace = new Mock<IProductTraceabilityService>();
        trace.Setup(t => t.ListSuspectComponentBatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(["BATCH-A", "BATCH-B"]);

        Context.Services.AddSingleton(incidents.Object);
        Context.Services.AddSingleton(hub.Object);
        Context.Services.AddSingleton(trace.Object);

        var cut = Context.Render<Workbench>();
        cut.WaitForAssertion(() => Assert.Equal(6, cut.FindAll("tr[data-todo-key]").Count));

        Assert.Contains("质量工程师工作台", cut.Find(".dt-page-title").TextContent);
        Assert.Equal("1", cut.Find("[data-testid=todo-count-quality-new-today]").TextContent.Trim());
        Assert.Equal("1", cut.Find("[data-testid=todo-count-quality-consecutive-ng]").TextContent.Trim());
        Assert.Equal("2", cut.Find("[data-testid=todo-count-quality-capability-decline]").TextContent.Trim());
        Assert.Equal("1", cut.Find("[data-testid=todo-count-quality-actions-to-verify]").TextContent.Trim());
        Assert.Equal("2", cut.Find("[data-testid=todo-count-quality-abnormal-batches]").TextContent.Trim());
        Assert.Equal("2", cut.Find("[data-testid=todo-count-quality-recurrence]").TextContent.Trim());
        Assert.Contains("共 9 项待处理", cut.Find("[data-testid=todo-total]").TextContent);
        Assert.Equal("/quality/incidents?queue=duplicate", cut.Find("tr[data-todo-key=\"quality-recurrence\"] a").GetAttribute("href"));
        Assert.Equal("/trace", cut.Find("tr[data-todo-key=\"quality-abnormal-batches\"] a").GetAttribute("href"));
        Assert.Equal("/alarms?kind=ConsecutiveNg", cut.Find("tr[data-todo-key=\"quality-consecutive-ng\"] a").GetAttribute("href"));
        Assert.Contains("ST-01（连续 3 件）", cut.Find("tr[data-todo-key=\"quality-consecutive-ng\"]").TextContent);
        Assert.Contains("QI-001", cut.Find("tr[data-todo-key=\"quality-actions-to-verify\"]").TextContent);
        Assert.Contains(cut.FindAll(".dt-workbench-card"), card => card.GetAttribute("data-card-key") == "closed-report");
    }

    [Fact]
    public void Viewer_workbench_shows_empty_todo_and_read_only_cards()
    {
        UseRole(AppRoles.Viewer);

        var cut = Context.Render<Workbench>();
        cut.WaitForAssertion(() => Assert.Contains("当前角色暂无待办事项", cut.Markup));

        Assert.Contains("只读工作台", cut.Find(".dt-page-title").TextContent);
        Assert.Empty(cut.FindAll("tr[data-todo-key]"));
        Assert.Contains("共 0 项待处理", cut.Find("[data-testid=todo-total]").TextContent);
        var cardKeys = cut.FindAll(".dt-workbench-card").Select(card => card.GetAttribute("data-card-key")).ToList();
        Assert.Equal(["dashboard", "query", "reports"], cardKeys);
    }

    [Fact]
    public void Operator_workbench_filters_only_actionable_items_and_shows_actionable_chip()
    {
        UseRole(AppRoles.Operator);
        var alarms = new Mock<IAlarmIncidents>();
        alarms.Setup(a => a.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new AlarmIncidentDraft { Key = "a1", Message = "主轴过载", ExplicitStatus = AlarmIncidentState.Raised }
            ]);
        Context.Services.AddSingleton(alarms.Object);

        var cut = Context.Render<Workbench>();
        cut.WaitForAssertion(() => Assert.Equal(4, cut.FindAll("tr[data-todo-key]").Count));
        Assert.Contains("1 类待处理", cut.Markup);

        cut.Find("input[type='checkbox']").Change(true);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("tr[data-todo-key]")));
        Assert.Equal("alarms-to-take", cut.Find("tr[data-todo-key]").GetAttribute("data-todo-key"));
    }

    [Fact]
    public void Admin_workbench_supports_switching_modes_and_returning_to_admin_view()
    {
        UseRole(AppRoles.Administrator);

        var cut = Context.Render<Workbench>();
        cut.WaitForAssertion(() => Assert.Contains("管理员工作台", cut.Find(".dt-page-title").TextContent));
        Assert.Contains("mud-button-filled", cut.FindAll("button").First(b => b.TextContent.Contains("管理员视角")).ClassName);

        cut.FindAll("button").First(b => b.TextContent.Contains("操作员模式")).Click();
        cut.WaitForAssertion(() => Assert.Contains("操作员模式工作台", cut.Find(".dt-page-title").TextContent));

        cut.FindAll("button").First(b => b.TextContent.Contains("管理员视角")).Click();
        cut.WaitForAssertion(() => Assert.Contains("管理员工作台", cut.Find(".dt-page-title").TextContent));
    }
}
