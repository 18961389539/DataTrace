using System.Text.Json;
using DataTrace.Application.Quality;
using DataTrace.Application.Alarms;
using DataTrace.Application.Identity;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public class QualityIncidentPageTests : WebTestBase
{
    private readonly Mock<IQualityIncidentService> _incidents = new();
    private readonly Mock<IQualityIncidentActorProvider> _actors = new();
    private readonly Mock<ICollectQuery> _collect = new();
    private readonly Mock<IAlarmIncidents> _alarmIncidents = new();
    private readonly Mock<IUserAdministration> _users = new();
    private string _role = AppRoles.Operator;

    public QualityIncidentPageTests()
    {
        _incidents.Setup(service => service.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentListResult
            {
                Items =
                [
                    new QualityIncidentListItem
                    {
                        Id = 7,
                        IncidentNumber = "QI-20261008-000007",
                        Title = "压力超限",
                        StationCode = "ST020",
                        RecipeCode = "MODEL-A",
                        Severity = QualityIncidentSeverity.High,
                        Status = QualityIncidentStatus.InProgress,
                        Owner = "operator",
                        CreatedAt = new DateTime(2026, 10, 8, 10, 0, 0),
                        UpdatedAt = new DateTime(2026, 10, 8, 10, 5, 0),
                        Version = 2,
                        EvidenceCount = 3
                    }
                ],
                Total = 1
            });
        _actors.Setup(provider => provider.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(Actor(_role)));
        _alarmIncidents.Setup(service => service.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AlarmIncidentDraft>());
        _alarmIncidents.Setup(service => service.ListRecentClosedAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AlarmIncidentDraft>());
    }

    [Theory]
    [InlineData(AppRoles.Operator, true)]
    [InlineData(AppRoles.Viewer, false)]
    public void Create_entry_is_visible_only_to_roles_allowed_to_work(string role, bool visible)
    {
        _role = role;
        RegisterServices();
        UseRole(role);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();

        Assert.Equal(visible, cut.FindAll("a[href='/quality/incidents/new']").Count == 1);
        Assert.Contains("QI-20261008-000007", cut.Markup);
        Assert.Contains("压力超限", cut.Markup);
        Assert.DoesNotContain("请从采集记录明细进入", cut.Markup);
    }

    [Fact]
    public void New_incident_offers_business_identifier_source_search_without_internal_ids()
    {
        RegisterServices();
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentNew>();

        Assert.Contains("第一步：选择源采集记录", cut.Markup);
        Assert.Contains("流水号", cut.Markup);
        Assert.Contains("托盘码", cut.Markup);
        Assert.Contains("工站", cut.Markup);
        Assert.Contains("开始日期", cut.Markup);
        Assert.Contains("结束日期", cut.Markup);
        Assert.DoesNotContain("采集记录 ID", cut.Markup);
        Assert.DoesNotContain("记录月份", cut.Markup);
        Assert.Contains("创建异常单", cut.Markup);
        Assert.NotNull(cut.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>());
        _collect.Verify(query => query.GetRecordAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Source_search_uses_business_filters_and_selection_loads_the_selected_record()
    {
        const string monthKey = "202610";
        const long recordId = 83;
        var source = new CollectRecord
        {
            Id = recordId,
            SerialNo = "SN-83",
            PalletCode = "PALLET-83",
            StationId = 2,
            StationCode = "ST020",
            TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
            Judgement = Judgement.Ng
        };
        _collect.Setup(query => query.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult
            {
                Total = 1,
                Items = [new CollectRecordListItem { MonthKey = monthKey, Record = source }]
            });
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(source);
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentNew>();
        TypeInto(cut, "流水号", "SN-83");
        TypeInto(cut, "托盘码", "PALLET-83");
        ClickButton(cut, "搜索记录");

        _collect.Verify(query => query.QueryAsync(
            It.Is<CollectQueryRequest>(request => request.SerialNo == "SN-83"
                                                   && request.PalletCode == "PALLET-83"
                                                   && request.From < request.To
                                                   && request.Take == 50),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("SN-83", cut.Markup);
        ClickButton(cut, "选择此记录");
        Assert.Contains("已选择源记录：SN-83", cut.Markup);
        Assert.Contains("创建异常单", cut.Markup);
        _incidents.Verify(service => service.CreateAsync(
            It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(AppRoles.Operator, false)]
    [InlineData(AppRoles.Engineer, true)]
    public void Source_search_failure_shows_one_safe_inline_error_and_restricts_diagnostics(string role, bool canSeeDiagnostics)
    {
        const string internalFailure = "sqlite-path-secret";
        _role = role;
        _collect.Setup(query => query.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(internalFailure));
        RegisterServices();
        UseRole(role);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentNew>();
        ClickButton(cut, "搜索记录");

        Assert.Contains("源记录搜索暂时失败", cut.Markup);
        Assert.Single(cut.FindAll(".mud-alert"));
        Assert.DoesNotContain("搜索成功，但当前时间范围", cut.Markup);
        Assert.Equal(canSeeDiagnostics, cut.Markup.Contains(internalFailure, StringComparison.Ordinal));
        Assert.Empty(Toast.Messages);
    }

    [Fact]
    public void Incident_list_exposes_role_relevant_work_queues_and_guided_empty_state()
    {
        _role = AppRoles.Engineer;
        _incidents.Setup(service => service.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentListResult { Items = [], Total = 0 });
        RegisterServices();
        UseRole(AppRoles.Engineer);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();

        Assert.Contains("我的待办", cut.Markup);
        Assert.Contains("待接手", cut.Markup);
        Assert.Contains("待复核", cut.Markup);
        Assert.Contains("处置状态", cut.Markup);
        Assert.Contains("目前还没有质量异常单", cut.Markup);
        var queue = cut.Find("[role='group'][aria-label='质量异常工作队列']");
        Assert.Equal("true", queue.QuerySelectorAll("button").Single(button => button.TextContent.Contains("全部异常")).GetAttribute("aria-pressed"));
        Assert.Equal("false", queue.QuerySelectorAll("button").Single(button => button.TextContent.Contains("待接手")).GetAttribute("aria-pressed"));

        ClickButton(cut, "待接手");

        Assert.Equal("true", queue.QuerySelectorAll("button").Single(button => button.TextContent.Contains("待接手")).GetAttribute("aria-pressed"));
        Assert.Equal("false", queue.QuerySelectorAll("button").Single(button => button.TextContent.Contains("全部异常")).GetAttribute("aria-pressed"));
        Assert.Contains("选择记录并建单", cut.Markup);
    }

    [Fact]
    public void Incident_list_distinguishes_empty_data_from_filters_with_no_matches()
    {
        _incidents.Setup(service => service.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .Returns((QualityIncidentQuery query, CancellationToken _) => Task.FromResult(
                new QualityIncidentListResult
                {
                    Items = [],
                    Total = query.Take == 1 && query.Status is null ? 3 : 0
                }));
        RegisterServices();
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();

        Assert.Contains("系统中已有质量异常单，但“全部异常”队列", cut.Markup);
        Assert.Contains("清除筛选并查看全部", cut.Markup);
    }

    [Theory]
    [InlineData(AppRoles.Operator, false)]
    [InlineData(AppRoles.Engineer, true)]
    public void List_failure_uses_safe_inline_message_and_role_gated_diagnostics(string role, bool canSeeDiagnostics)
    {
        const string internalFailure = "database-connection-secret";
        _role = role;
        _incidents.Setup(service => service.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(internalFailure));
        RegisterServices();
        UseRole(role);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();

        Assert.Contains("质量异常单暂时无法加载", cut.Markup);
        Assert.Equal(canSeeDiagnostics, cut.Markup.Contains(internalFailure, StringComparison.Ordinal));
        Assert.Empty(Toast.Messages);
    }

    [Fact]
    public void Unassigned_queue_excludes_incidents_with_an_existing_owner()
    {
        var unassigned = new QualityIncidentListItem
        {
            Id = 21,
            IncidentNumber = "QI-UNASSIGNED",
            Title = "待接手异常",
            StationCode = "ST020",
            RecipeCode = "",
            Status = QualityIncidentStatus.Open,
            Owner = null,
            CreatedAt = DateTime.Today,
            UpdatedAt = DateTime.Today
        };
        var assigned = new QualityIncidentListItem
        {
            Id = 22,
            IncidentNumber = "QI-ASSIGNED",
            Title = "已指派异常",
            StationCode = "ST020",
            RecipeCode = "",
            Status = QualityIncidentStatus.Open,
            Owner = "operator",
            CreatedAt = DateTime.Today,
            UpdatedAt = DateTime.Today
        };
        _incidents.Setup(service => service.ListAsync(It.IsAny<QualityIncidentQuery>(), It.IsAny<CancellationToken>()))
            .Returns((QualityIncidentQuery _, CancellationToken _) => Task.FromResult(
                new QualityIncidentListResult { Items = [unassigned, assigned], Total = 2 }));
        _role = AppRoles.Operator;
        RegisterServices();
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();
        ClickButton(cut, "待接手");

        Assert.Contains("QI-UNASSIGNED", cut.Markup);
        Assert.DoesNotContain("QI-ASSIGNED", cut.Markup);
        _incidents.Verify(service => service.ListAsync(
            It.Is<QualityIncidentQuery>(query => query.Status == QualityIncidentStatus.Open
                                                 && query.Owner == null
                                                 && query.Take == 100),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Verification_record_can_be_found_and_selected_by_business_identifiers()
    {
        const long incidentId = 17;
        const string monthKey = "202610";
        const long recordId = 91;
        var details = new QualityIncidentDetails
        {
            Incident = new QualityIncident
            {
                Id = incidentId,
                IncidentNumber = "QI-20261008-000017",
                Title = "压力超限",
                Description = "验证选择器测试",
                Status = QualityIncidentStatus.InProgress,
                WorkflowStep = QualityWorkflowStep.EffectivenessVerification,
                Owner = "admin",
                CreatedBy = "admin",
                CreatedAt = new DateTime(2026, 10, 8, 10, 0, 0),
                UpdatedAt = new DateTime(2026, 10, 8, 10, 5, 0),
                Version = 1
            },
            Evidence = [],
            Activities = []
        };
        var verification = new CollectRecord
        {
            Id = recordId,
            SerialNo = "VERIFY-91",
            PalletCode = "PALLET-91",
            StationId = 2,
            StationCode = "ST020",
            TriggerTime = new DateTime(2026, 10, 8, 10, 10, 0),
            Judgement = Judgement.Ok
        };
        _incidents.Setup(service => service.GetAsync(incidentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(details);
        _collect.Setup(query => query.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult
            {
                Total = 1,
                Items = [new CollectRecordListItem { MonthKey = monthKey, Record = verification }]
            });
        _role = AppRoles.Operator;
        RegisterServices();
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentDetail>(parameters => parameters.Add(page => page.Id, incidentId));

        Assert.Contains("搜索验证记录", cut.Markup);
        Assert.Contains("验证流水号", cut.Markup);
        Assert.Contains("托盘码", cut.Markup);
        Assert.DoesNotContain("验证记录 ID", cut.Markup);
        Assert.DoesNotContain("验证记录月份", cut.Markup);
        TypeInto(cut, "验证流水号", "VERIFY-91");
        TypeInto(cut, "托盘码", "PALLET-91");
        ClickButton(cut, "搜索验证记录");

        _collect.Verify(query => query.QueryAsync(
            It.Is<CollectQueryRequest>(request => request.SerialNo == "VERIFY-91"
                                                   && request.PalletCode == "PALLET-91"
                                                   && request.Take == 50),
            It.IsAny<CancellationToken>()), Times.Once);
        ClickButton(cut, "选择");
        Assert.Contains("已选 VERIFY-91 · ST020", cut.Markup);
        Assert.NotNull(cut.FindComponent<Microsoft.AspNetCore.Components.Routing.NavigationLock>());
    }

    [Fact]
    public async Task Detail_action_failure_is_one_safe_inline_message_without_duplicate_toast()
    {
        const long incidentId = 31;
        const string internalFailure = "raw-provider-details";
        var details = new QualityIncidentDetails
        {
            Incident = new QualityIncident
            {
                Id = incidentId,
                IncidentNumber = "QI-20261008-000031",
                Title = "轴向尺寸异常",
                Description = "详情错误消息安全测试",
                Status = QualityIncidentStatus.InProgress,
                Owner = "admin",
                CreatedBy = "admin",
                CreatedAt = DateTime.Today,
                UpdatedAt = DateTime.Today,
                Version = 1
            },
            Evidence = [],
            Activities = []
        };
        _incidents.Setup(service => service.GetAsync(incidentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(details);
        _incidents.Setup(service => service.AddWorkNoteAsync(
                incidentId, It.IsAny<QualityIncidentActionCommand>(), It.IsAny<int>(),
                It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(internalFailure));
        _role = AppRoles.Operator;
        RegisterServices();
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentDetail>(parameters => parameters.Add(page => page.Id, incidentId));
        InputForLabel(cut, "本次处置措施").Input("检查治具");
        var button = cut.FindAll("button").Single(element => element.TextContent.Contains("记录措施"));
        Assert.False(button.HasAttribute("disabled"));
        await button.ClickAsync();

        _incidents.Verify(service => service.AddWorkNoteAsync(
            incidentId, It.IsAny<QualityIncidentActionCommand>(), It.IsAny<int>(),
            It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.DoesNotContain(internalFailure, cut.Markup);
        var operationAlerts = cut.FindAll(".mud-alert")
            .Where(alert => alert.TextContent.Contains("操作未完成") || alert.TextContent.Contains("操作暂时无法完成"))
            .ToList();
        Assert.Single(operationAlerts);
        Assert.Empty(Toast.Messages);
    }

    [Fact]
    public void Viewer_with_a_valid_source_record_gets_read_only_access()
    {
        const string monthKey = "202610";
        const long recordId = 82;
        _role = AppRoles.Viewer;
        RegisterServices();
        UseRole(_role);
        RenderPopoverHost();
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = recordId,
                SerialNo = "20261008-000082",
                StationCode = "ST020",
                TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0)
            });

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var cut = Context.Render<QualityIncidentNew>();

        Assert.Contains("只有查看权限", cut.Markup);
        Assert.DoesNotContain("创建异常单", cut.Markup);
        _incidents.Verify(service => service.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Consecutive_ng_alarm_can_be_carried_into_a_new_incident()
    {
        const long alarmId = 93;
        _alarmIncidents.Setup(service => service.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new AlarmIncidentDraft
                {
                    Id = alarmId,
                    Key = "ng:2",
                    Kind = LineAlarmKind.ConsecutiveNg,
                    Message = "ST020 连续 3 件 NG",
                    RaisedAt = new DateTime(2026, 10, 8, 9, 55, 0)
                }
            ]);
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        NavigateToNewIncident($"alarmId={alarmId}");
        var cut = Context.Render<QualityIncidentNew>();

        Assert.Contains("关联质量报警", cut.Markup);
        Assert.Contains("ST020 连续 3 件 NG", cut.Markup);
        Assert.Contains("搜索记录", cut.Markup);
    }

    [Fact]
    public async Task Create_uses_source_evidence_and_rejects_a_partial_scope()
    {
        const string monthKey = "202610";
        const long recordId = 81;
        _role = AppRoles.Operator;
        RegisterServices();
        UseRole(_role);
        RenderPopoverHost();
        var source = new CollectRecord
        {
            Id = recordId,
            SerialNo = "20261008-000081",
            PalletCode = "P0081",
            StationId = 2,
            StationCode = "ST020",
            RecipeCode = "MODEL-A",
            TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
            Judgement = Judgement.Ng
        };
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(source);
        _incidents.Setup(service => service.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var cut = Context.Render<QualityIncidentNew>();
        TypeInto(cut, "异常标题", "ST020压力超限");
        TypeInto(cut, "异常描述", "记录详情创建的处置单");
        await cut.InvokeAsync(() => cut.FindComponents<MudDatePicker>()
            .Single(picker => picker.Instance.Label == "排查开始日期")
            .Instance.DateChanged.InvokeAsync(new DateTime(2026, 10, 8)));
        await cut.InvokeAsync(() => cut.FindComponents<MudTimePicker>()
            .Single(picker => picker.Instance.Label == "排查开始时间")
            .Instance.TimeChanged.InvokeAsync(new TimeSpan(9, 0, 0)));
        cut.Find("form").TriggerEvent("onsubmit", new EventArgs());

        Assert.Contains("必须同时填写开始和结束时间", cut.Markup);
        _incidents.Verify(service => service.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);

        await cut.InvokeAsync(() => cut.FindComponents<MudDatePicker>()
            .Single(picker => picker.Instance.Label == "排查结束日期")
            .Instance.DateChanged.InvokeAsync(new DateTime(2026, 10, 8)));
        await cut.InvokeAsync(() => cut.FindComponents<MudTimePicker>()
            .Single(picker => picker.Instance.Label == "排查结束时间")
            .Instance.TimeChanged.InvokeAsync(new TimeSpan(11, 0, 0)));
        cut.Find("form").TriggerEvent("onsubmit", new EventArgs());

        _incidents.Verify(service => service.CreateAsync(
            It.Is<CreateQualityIncidentRequest>(request => request.MonthKey == monthKey
                                                             && request.RecordId == recordId
                                                             && request.StationId == source.StationId
                                                             && request.ScopeFrom == new DateTime(2026, 10, 8, 9, 0, 0)
                                                             && request.ScopeTo == new DateTime(2026, 10, 8, 11, 0, 0)
                                                             && request.RequestId != Guid.Empty),
            It.Is<QualityIncidentActor>(actor => actor.UserName == "admin"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Queue_selection_is_written_to_the_url_for_refresh_and_back_navigation()
    {
        RegisterServices();
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();
        cut.WaitForAssertion(() => Assert.Contains("QI-20261008-000007", cut.Markup));

        cut.FindAll("button").First(button => button.TextContent.Contains("待接手")).Click();

        cut.WaitForAssertion(() => Assert.Contains("queue=unassigned",
            Context.Services.GetRequiredService<NavigationManager>().Uri));
    }

    [Fact]
    public async Task Workbench_risk_views_show_counts_and_select_near_timeout_queue()
    {
        var now = DateTime.Now;
        var item = new QualityIncidentListItem
        {
            Id = 9,
            IncidentNumber = "QI-HOT",
            Title = "即将超时异常",
            StationCode = "ST020",
            RecipeCode = "MODEL-A",
            Severity = QualityIncidentSeverity.High,
            Status = QualityIncidentStatus.InProgress,
            Owner = "operator",
            CreatedAt = now.AddHours(-7),
            UpdatedAt = now,
            Version = 1,
            EvidenceCount = 1,
            WorkflowStep = QualityWorkflowStep.RootCauseAnalysis,
            DueAt = now.AddHours(1),
            IsNearTimeout = true
        };
        QualityIncidentWorkbenchQuery? lastQuery = null;
        var result = new QualityIncidentWorkbenchResult
        {
            Counts = new QualityIncidentWorkbenchCounts
            {
                MyTodo = 1,
                Unassigned = 2,
                PendingReview = 0,
                NearTimeout = 1,
                Overdue = 0,
                Duplicate = 3,
                HighFrequencyStation = 4,
                HighFrequencyRecipe = 5
            },
            Stations =
            [
                new QualityIncidentFrequencyGroup { Key = "ST020", Label = "ST020", Total = 4, OpenCount = 4, LatestAt = now }
            ],
            Recipes =
            [
                new QualityIncidentFrequencyGroup { Key = "MODEL-A", Label = "MODEL-A", Total = 5, OpenCount = 5, LatestAt = now }
            ],
            Items = new QualityIncidentListResult { Items = [item], Total = 1 }
        };
        _incidents.Setup(service => service.GetWorkbenchAsync(
                It.IsAny<QualityIncidentWorkbenchQuery>(), It.IsAny<CancellationToken>()))
            .Returns((QualityIncidentWorkbenchQuery query, CancellationToken _) =>
            {
                lastQuery = query;
                return Task.FromResult(result);
            });
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();
        cut.WaitForAssertion(() => Assert.Contains("即将超时 1", cut.Markup));
        Assert.Contains("我的待办 1", cut.Markup);
        Assert.Contains("待接手 2", cut.Markup);
        Assert.Contains("重复发生 3", cut.Markup);
        Assert.Contains("同一工站高频异常 4", cut.Markup);
        Assert.Contains("同一配方高频异常 5", cut.Markup);
        Assert.Contains("近 30 天高频", cut.Markup);
        Assert.Contains("工站 ST020 · 4 张", cut.Markup);
        Assert.Contains("型号 MODEL-A · 5 张", cut.Markup);

        ClickButton(cut, "即将超时");

        var nav = Context.Services.GetRequiredService<NavigationManager>();
        cut.WaitForAssertion(() => Assert.Contains("queue=timeout", nav.Uri));
        Assert.Equal(QualityIncidentWorkbenchView.NearTimeout, lastQuery?.View);
        Assert.Contains("QI-HOT", cut.Markup);
        Assert.Contains("即将超时 ·", cut.Markup);
    }

    [Fact]
    public void Detail_shows_nine_step_workflow_required_fields_and_related_alarms()
    {
        const long incidentId = 55;
        const long alarmId = 93;
        var details = new QualityIncidentDetails
        {
            Incident = new QualityIncident
            {
                Id = incidentId,
                IncidentNumber = "QI-20261008-000055",
                Title = "压力超限",
                Description = "根因分析步骤测试",
                Status = QualityIncidentStatus.InProgress,
                WorkflowStep = QualityWorkflowStep.RootCauseAnalysis,
                Owner = "admin",
                CreatedBy = "admin",
                StationId = 2,
                StationCode = "ST020",
                RecipeCode = "MODEL-A",
                CreatedAt = DateTime.Today,
                UpdatedAt = DateTime.Today,
                Version = 3
            },
            Evidence = [],
            Activities = []
        };
        _incidents.Setup(service => service.GetAsync(incidentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(details);
        _incidents.Setup(service => service.GetRelatedAlarmsAsync(incidentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityIncidentRelatedAlarm>
            {
                new()
                {
                    Id = alarmId,
                    Kind = nameof(LineAlarmKind.ConsecutiveNg),
                    Message = "ST020 连续 3 件 NG",
                    Status = "Raised",
                    RaisedAt = DateTime.Today.AddMinutes(-5),
                    IsSource = true
                }
            });
        _role = AppRoles.Operator;
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentDetail>(parameters => parameters.Add(page => page.Id, incidentId));

        var progress = cut.Find("[aria-label='标准工作流进度']");
        Assert.Equal(9, progress.QuerySelectorAll("li.dt-progress-step").Length);
        Assert.Contains("当前步骤「根因分析」必填：原因分类、根因分析", cut.Markup);
        var alarms = cut.Find("[aria-label='相关报警']");
        Assert.Contains("ST020 连续 3 件 NG", alarms.TextContent);
        Assert.Contains("源报警", alarms.TextContent);
        Assert.Equal("1 条", alarms.QuerySelector(".mud-chip")?.TextContent.Trim());
        Assert.Contains("保存根因分析", cut.Markup);
        Assert.DoesNotContain("记录措施", cut.Markup);
        _incidents.Verify(service => service.GetRelatedAlarmsAsync(incidentId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_page_saves_draft_with_step_evidence_operator_and_last_edited_time()
    {
        const string monthKey = "202610";
        const long recordId = 83;
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = recordId,
                SerialNo = "SN-83",
                PalletCode = "PALLET-83",
                StationId = 2,
                StationCode = "ST020",
                RecipeCode = "MODEL-A",
                TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
                Judgement = Judgement.Ng
            });
        Context.JSInterop.Setup<bool>("dtIncidentDraft.set", _ => true).SetResult(true);
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var cut = Context.Render<QualityIncidentNew>();
        cut.WaitForAssertion(() => Assert.Contains("已选择源记录：SN-83", cut.Markup));
        TypeInto(cut, "异常标题", "草稿标题");
        TypeInto(cut, "异常描述", "草稿描述");
        var save = cut.FindAll("button").Single(button => button.TextContent.Contains("保存草稿"));
        await save.ClickAsync();
        cut.WaitForAssertion(() => Assert.Contains("草稿已保存到本机浏览器", Toast.Messages));

        var invocation = Context.JSInterop.Invocations["dtIncidentDraft.set"].Last();
        Assert.Equal($"{monthKey}/{recordId}/", invocation.Arguments[0]);
        using var payload = JsonDocument.Parse((string)invocation.Arguments[1]!);
        Assert.Equal("草稿标题", payload.RootElement.GetProperty("Title").GetString());
        Assert.Equal("草稿描述", payload.RootElement.GetProperty("Description").GetString());
        Assert.Equal((int)QualityWorkflowStep.EvidenceSelected, payload.RootElement.GetProperty("CurrentStep").GetInt32());
        Assert.Equal("SN-83", payload.RootElement.GetProperty("SelectedEvidence").GetProperty("SerialNo").GetString());
        Assert.Equal("admin", payload.RootElement.GetProperty("Operator").GetString());
        Assert.NotEqual(default, payload.RootElement.GetProperty("LastEditedAt").GetDateTime());
        Assert.NotEqual(default, payload.RootElement.GetProperty("SavedAt").GetDateTime());
    }

    [Fact]
    public void Create_page_restores_saved_draft_with_step_operator_and_last_edited_time()
    {
        const string monthKey = "202610";
        const long recordId = 84;
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = recordId,
                SerialNo = "SN-84",
                PalletCode = "PALLET-84",
                StationId = 2,
                StationCode = "ST020",
                RecipeCode = "MODEL-A",
                TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
                Judgement = Judgement.Ng
            });
        var savedAt = new DateTime(2026, 10, 8, 10, 30, 0);
        var json = JsonSerializer.Serialize(new
        {
            Title = "恢复标题",
            Description = "恢复描述",
            Severity = (int)QualityIncidentSeverity.High,
            CurrentStep = (int)QualityWorkflowStep.EvidenceSelected,
            SelectedEvidence = new { SerialNo = "SN-84", PalletCode = "PALLET-84", StationCode = "ST020" },
            Operator = "operator",
            LastEditedAt = savedAt,
            SavedAt = savedAt
        });
        Context.JSInterop.Setup<string>("dtIncidentDraft.get", _ => true).SetResult(json);
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var cut = Context.Render<QualityIncidentNew>();

        cut.WaitForAssertion(() => Assert.Contains(Toast.Messages,
            message => message.Contains("已恢复草稿") && message.Contains("步骤：选择证据")
                       && message.Contains("operator") && message.Contains("10-08 10:30")));
        Assert.Equal("恢复标题", InputForLabel(cut, "异常标题").GetAttribute("value"));
        Assert.Equal("恢复描述", InputForLabel(cut, "异常描述").GetAttribute("value"));
        Assert.Contains("草稿已保存于", cut.Markup);
    }

    [Fact]
    public void List_and_detail_create_entries_land_on_the_same_completable_new_page()
    {
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        var list = Context.Render<QualityIncidents>();
        var create = Assert.Single(list.FindAll("a[href='/quality/incidents/new']"));
        Assert.Contains("新建异常单", create.TextContent);

        var blank = Context.Render<QualityIncidentNew>();
        Assert.Contains("第一步：选择源采集记录", blank.Markup);
        Assert.Contains("搜索记录", blank.Markup);

        const string monthKey = "202610";
        const long recordId = 83;
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = recordId,
                SerialNo = "SN-83",
                PalletCode = "PALLET-83",
                StationId = 2,
                StationCode = "ST020",
                TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
                Judgement = Judgement.Ng
            });
        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var fromDetail = Context.Render<QualityIncidentNew>();
        fromDetail.WaitForAssertion(() => Assert.Contains("已选择源记录：SN-83", fromDetail.Markup));
        Assert.Contains("创建异常单", fromDetail.Markup);
        Assert.Contains("保存草稿", fromDetail.Markup);
    }

    [Fact]
    public void Unsaved_dialog_offers_continue_discard_and_save_draft()
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        _ = Context.Services.GetRequiredService<IDialogService>().ShowAsync<QualityIncidentUnsavedDialog>(
            "未提交的异常内容",
            new DialogParameters<QualityIncidentUnsavedDialog>
            {
                { dialog => dialog.Message, "离开前提示" },
                { dialog => dialog.SaveText, "保存草稿" },
                { dialog => dialog.CanSave, true }
            });
        provider.Render();

        Assert.Contains("继续编辑", provider.Markup);
        Assert.Contains("放弃", provider.Markup);
        Assert.Contains("保存草稿", provider.Markup);
        Assert.DoesNotContain("放弃修改", provider.Markup);
    }

    [Fact]
    public async Task Create_page_leave_protection_covers_internal_navigation_and_refresh_flag()
    {
        const string monthKey = "202610";
        const long recordId = 85;
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = recordId,
                SerialNo = "SN-85",
                PalletCode = "PALLET-85",
                StationId = 2,
                StationCode = "ST020",
                TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
                Judgement = Judgement.Ng
            });
        Context.JSInterop.Setup<bool>("dtIncidentDraft.set", _ => true).SetResult(true);
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var cut = Context.Render<QualityIncidentNew>();
        cut.WaitForAssertion(() => Assert.Contains("已选择源记录：SN-85", cut.Markup));
        var navigationLock = cut.FindComponent<NavigationLock>().Instance;
        Assert.False(navigationLock.ConfirmExternalNavigation);

        TypeInto(cut, "异常描述", "尚未提交的异常描述");
        cut.WaitForAssertion(() => Assert.True(cut.FindComponent<NavigationLock>().Instance.ConfirmExternalNavigation));

        Dialogs.DialogResult = DialogResult.Ok("continue");
        var nav = Context.Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => nav.NavigateTo("/query"));
        Assert.Contains(Dialogs.Shown, item => item.Title == "未提交的异常内容");
        Assert.Contains("/quality/incidents/new", nav.Uri);

        Dialogs.DialogResult = DialogResult.Ok("draft");
        await cut.InvokeAsync(() => nav.NavigateTo("/query"));
        cut.WaitForAssertion(() => Assert.Contains("草稿已保存到本机浏览器", Toast.Messages));
        _incidents.Verify(service => service.CreateAsync(
            It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("/query", nav.Uri);
    }

    [Fact]
    public async Task Create_page_discard_allows_leave_and_successful_submit_releases_protection()
    {
        const string monthKey = "202610";
        const long recordId = 86;
        _collect.Setup(query => query.GetRecordAsync(monthKey, recordId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = recordId,
                SerialNo = "SN-86",
                PalletCode = "PALLET-86",
                StationId = 2,
                StationCode = "ST020",
                TriggerTime = new DateTime(2026, 10, 8, 10, 0, 0),
                Judgement = Judgement.Ng
            });
        _incidents.Setup(service => service.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(42);
        Context.JSInterop.Setup<bool>("dtIncidentDraft.remove", _ => true).SetResult(true);
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        var cut = Context.Render<QualityIncidentNew>();
        cut.WaitForAssertion(() => Assert.Contains("已选择源记录：SN-86", cut.Markup));
        TypeInto(cut, "异常描述", "准备放弃的描述");
        Dialogs.DialogResult = DialogResult.Ok("discard");
        var nav = Context.Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => nav.NavigateTo("/quality/incidents"));
        Assert.Contains("/quality/incidents", nav.Uri);

        NavigateToNewIncident($"month={monthKey}&recordId={recordId}");
        cut = Context.Render<QualityIncidentNew>();
        cut.WaitForAssertion(() => Assert.Contains("已选择源记录：SN-86", cut.Markup));
        TypeInto(cut, "异常标题", "正式异常单");
        TypeInto(cut, "异常描述", "提交后应解除离开保护");
        cut.Find("form").TriggerEvent("onsubmit", new EventArgs());
        cut.WaitForAssertion(() => Assert.Contains("/quality/incidents/42", nav.Uri));
        _incidents.Verify(service => service.CreateAsync(
            It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Detail_handling_form_leave_protection_prompts_before_losing_unsubmitted_measures()
    {
        const long incidentId = 41;
        _incidents.Setup(service => service.GetAsync(incidentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentDetails
            {
                Incident = new QualityIncident
                {
                    Id = incidentId,
                    IncidentNumber = "QI-20261008-000041",
                    Title = "处置草稿保护",
                    Description = "详情页离开保护",
                    Status = QualityIncidentStatus.InProgress,
                    WorkflowStep = QualityWorkflowStep.TemporaryMeasures,
                    Owner = "admin",
                    CreatedBy = "admin",
                    CreatedAt = new DateTime(2026, 10, 8, 10, 0, 0),
                    UpdatedAt = new DateTime(2026, 10, 8, 10, 5, 0),
                    Version = 1
                },
                Evidence = [],
                Activities = []
            });
        _role = AppRoles.Operator;
        RegisterServices();
        UseRole(AppRoles.Operator);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidentDetail>(parameters => parameters.Add(page => page.Id, incidentId));
        cut.WaitForAssertion(() => Assert.Contains("本次处置措施", cut.Markup));
        Assert.False(cut.FindComponent<NavigationLock>().Instance.ConfirmExternalNavigation);

        TypeInto(cut, "本次处置措施", "隔离问题批次");
        cut.WaitForAssertion(() => Assert.True(cut.FindComponent<NavigationLock>().Instance.ConfirmExternalNavigation));

        Dialogs.DialogResult = DialogResult.Ok("continue");
        var nav = Context.Services.GetRequiredService<NavigationManager>();
        await cut.InvokeAsync(() => nav.NavigateTo("/query"));
        Assert.Contains(Dialogs.Shown, item => item.Title == "未提交的处置内容");
        Assert.DoesNotContain("/query", nav.Uri);

        Dialogs.DialogResult = DialogResult.Ok("discard");
        await cut.InvokeAsync(() => nav.NavigateTo("/query"));
        Assert.Contains("/query", nav.Uri);
        _incidents.Verify(service => service.AddWorkNoteAsync(
            It.IsAny<long>(), It.IsAny<QualityIncidentActionCommand>(), It.IsAny<int>(),
            It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void Severity_query_parameter_passes_severity_to_list_query_and_manual_refresh_updates_list()
    {
        RegisterServices();
        UseRole(AppRoles.Engineer);
        RenderPopoverHost();

        var nav = Context.Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/quality/incidents?severity=Critical");

        var cut = Context.Render<QualityIncidents>();
        cut.WaitForAssertion(() => Assert.Contains("更新于", cut.Markup));

        _incidents.Verify(s => s.ListAsync(
            It.Is<QualityIncidentQuery>(q => q.Severity == QualityIncidentSeverity.Critical),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce);

        cut.FindAll("button").First(b => b.TextContent.Trim() == "刷新").Click();
        cut.WaitForAssertion(() => _incidents.Verify(s => s.ListAsync(
            It.Is<QualityIncidentQuery>(q => q.Severity == QualityIncidentSeverity.Critical),
            It.IsAny<CancellationToken>()), Times.AtLeast(2)));
    }

    [Fact]
    public void Hot_station_and_recipe_chips_filter_incidents_on_click()
    {
        _incidents.Setup(s => s.GetWorkbenchAsync(It.IsAny<QualityIncidentWorkbenchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentWorkbenchResult
            {
                Counts = new QualityIncidentWorkbenchCounts { MyTodo = 1 },
                Stations = [new QualityIncidentFrequencyGroup { Key = "2", Label = "ST020", Total = 4 }],
                Recipes = [new QualityIncidentFrequencyGroup { Key = "MODEL-A", Label = "MODEL-A", Total = 3 }],
                Items = new QualityIncidentListResult { Items = [], Total = 0 }
            });
        Config.Snapshot = new DataTrace.Application.Configuration.AppConfigurationSnapshot
        {
            Stations = [new Station { Id = 2, Code = "ST020", Name = "压装工站" }]
        };
        RegisterServices();
        UseRole(AppRoles.Engineer);
        RenderPopoverHost();

        var cut = Context.Render<QualityIncidents>();
        cut.WaitForAssertion(() => Assert.Contains("工站 ST020 · 4 张", cut.Markup));

        cut.FindAll(".mud-chip").First(c => c.TextContent.Contains("工站 ST020")).Click();
        cut.WaitForAssertion(() => _incidents.Verify(s => s.ListAsync(
            It.Is<QualityIncidentQuery>(q => q.StationId == 2),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce));

        cut.FindAll(".mud-chip").First(c => c.TextContent.Contains("型号 MODEL-A")).Click();
        cut.WaitForAssertion(() => _incidents.Verify(s => s.ListAsync(
            It.Is<QualityIncidentQuery>(q => q.Keyword == "MODEL-A"),
            It.IsAny<CancellationToken>()), Times.AtLeastOnce));
    }

    private void RegisterServices()
    {
        Context.Services.AddSingleton(_incidents.Object);
        Context.Services.AddSingleton(_actors.Object);
        Context.Services.AddSingleton(_collect.Object);
        Context.Services.AddSingleton(_alarmIncidents.Object);
        Context.Services.AddSingleton(_users.Object);
    }

    private void NavigateToNewIncident(string query)
        => Context.Services.GetRequiredService<NavigationManager>().NavigateTo($"/quality/incidents/new?{query}");

    private static QualityIncidentActor Actor(string role)
        => new("admin", [role]);
}
