using DataTrace.Application.Alarms;
using DataTrace.Application.Realtime;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public class DashboardFilterTests : WebTestBase
{
    private IRenderedComponent<Dashboard> Render(
        bool shopFloor = false,
        IReadOnlyList<StationRuntimeStatus>? stations = null,
        Action<Mock<IReportService>>? configureReports = null,
        DateTime? collectorAt = null,
        string activeRecipeCode = "",
        CollectionReadinessStatus? readiness = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var hub = new Mock<IRuntimeStatusHub>();
        hub.SetupGet(status => status.Stations).Returns(stations ??
        [
            Station(1, StationRuntimeState.Fault),
            Station(2, StationRuntimeState.Busy, Judgement.Ng),
            Station(3, StationRuntimeState.Idle, Judgement.Ng),
            Station(4, StationRuntimeState.Disabled)
        ]);
        hub.SetupGet(status => status.Plcs).Returns([]);
        hub.SetupGet(status => status.Recent).Returns([]);
        hub.SetupGet(status => status.OpenSessions).Returns([]);
        hub.SetupGet(status => status.InProcessRecipes).Returns([]);
        hub.SetupGet(status => status.LastCollectorAt).Returns(collectorAt ?? DateTime.Now);
        hub.SetupGet(status => status.ActiveRecipeCode).Returns(activeRecipeCode);
        if (readiness is not null)
        {
            hub.SetupGet(status => status.CollectionReadiness).Returns(readiness);
        }

        var reports = new Mock<IReportService>();
        reports.Setup(service => service.GetPieceYieldAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PieceYieldReport());
        reports.Setup(service => service.GetShiftStopsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShiftStopReport());
        reports.Setup(service => service.GetStationJudgementsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<StationJudgementCount>());
        configureReports?.Invoke(reports);
        var spool = new Mock<ISpoolStore>();
        spool.Setup(store => store.DescribeAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new SpoolBacklog(0, null));

        Context.Services.AddSingleton(hub.Object);
        Context.Services.AddSingleton(reports.Object);
        Context.Services.AddSingleton(spool.Object);
        configureServices?.Invoke(Context.Services);
        RenderPopoverHost();
        return Context.Render<Dashboard>(parameters => parameters.AddCascadingValue("ShopFloor", shopFloor));
    }

    private static StationRuntimeStatus Station(
        int id,
        StationRuntimeState state,
        Judgement judgement = Judgement.None,
        IReadOnlyList<StationLiveTag>? tags = null) => new()
        {
            StationId = id,
            StationCode = $"ST{id:000}",
            StationName = $"工站 {id}",
            Sequence = id,
            State = state,
            LastJudgement = judgement,
            LastTags = tags ?? []
        };

    [Fact]
    public void FiltersStationsByAttentionAndCurrentRuntimeState()
    {
        var cut = Render();
        Assert.Equal(4, cut.FindAll(".dash-station").Count);

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("需关注")).Click();
        Assert.Equal(3, cut.FindAll(".dash-station").Count);
        Assert.Contains("显示 3 / 4 台", cut.Markup);

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("采集中")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Single(cut.FindAll(".dash-station"));
            Assert.Contains("ST002", cut.Markup);
        });

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("空闲")).Click();
        Assert.Single(cut.FindAll(".dash-station"));
        Assert.Contains("ST003", cut.Markup);
    }

    [Fact]
    public void SearchesStationsByCodeOrNameAndCombinesWithStateFilter()
    {
        var cut = Render();

        cut.Find(".dt-station-search input").Input("工站 3");
        Assert.Single(cut.FindAll(".dash-station"));
        Assert.Contains("ST003", cut.Markup);

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("采集中")).Click();
        Assert.Empty(cut.FindAll(".dash-station"));
        Assert.Contains("没有找到“工站 3”对应的工站（当前筛选：采集中）", cut.Markup);

        cut.Find(".dt-station-search input").Input("ST002");
        Assert.Single(cut.FindAll(".dash-station"));
        Assert.Contains("ST002", cut.Markup);
    }

    [Fact]
    public void ShopFloorShowsEveryStationWithoutFilterControls()
    {
        var cut = Render(shopFloor: true);

        Assert.Equal(4, cut.FindAll(".dash-station").Count);
        Assert.Empty(cut.FindAll(".dt-station-filters .dt-station-filter"));
    }

    [Fact]
    public void ThirtyStationOverviewKeepsEverySummaryVisibleInStableLineOrder()
    {
        var stations = Enumerable.Range(1, 30)
            .Select(id => Station(
                id,
                id == 30 ? StationRuntimeState.Fault : StationRuntimeState.Idle,
                id == 29 ? Judgement.Ng : Judgement.Ok,
                [Tag($"关键参数{id}", outOfLimit: id == 30)]))
            .ToArray();

        var cut = Render(shopFloor: true, stations: stations);
        var cards = cut.FindAll(".dash-station");
        var titles = cards.Select(card => card.QuerySelector(".dt-station-title")!.TextContent.Trim()).ToArray();

        Assert.Equal(30, cards.Count);
        Assert.Equal(Enumerable.Range(1, 30).Select(id => $"ST{id:000} 工站 {id}"), titles);
        Assert.Equal(30, cut.FindAll(".dt-station-overview").Count);
        Assert.Empty(cut.FindAll(".dt-station-parameters"));
        Assert.Contains("关键参数29", cards[28].TextContent);
        Assert.Contains("最近产品 NG", cards[28].TextContent);
        Assert.Contains("运行故障", cards[29].TextContent);
        Assert.Contains("关键参数30", cards[29].TextContent);
    }

    [Fact]
    public void AttentionIncludesFaultsBusyPreviousNgAndLiveTagIssues()
    {
        var stations = new[]
        {
            Station(1, StationRuntimeState.Fault),
            Station(2, StationRuntimeState.Busy, Judgement.Ng),
            Station(3, StationRuntimeState.Idle, Judgement.Ng),
            Station(4, StationRuntimeState.Disabled, Judgement.Ok),
            Station(5, StationRuntimeState.Busy, tags: [Tag("预警", warning: true)]),
            Station(6, StationRuntimeState.Busy, tags: [Tag("超限", outOfLimit: true)]),
            Station(7, StationRuntimeState.Idle, tags: [Tag("无数据", noData: true)]),
            Station(8, StationRuntimeState.Busy, Judgement.Ok)
        };

        var cut = Render(stations: stations);
        var attentionButton = cut.FindAll(".dt-station-filters .dt-station-filter")
            .Single(button => button.TextContent.Contains("需关注"));
        Assert.Contains("6", attentionButton.TextContent);

        attentionButton.Click();
        Assert.Equal(6, cut.FindAll(".dash-station").Count);
        Assert.Contains("ST002", cut.Markup);
        Assert.Contains("ST005", cut.Markup);
        Assert.Contains("ST006", cut.Markup);
        Assert.Contains("ST007", cut.Markup);
        Assert.DoesNotContain("ST008", cut.Markup);

        var busyButton = cut.FindAll(".dt-station-filters .dt-station-filter")
            .Single(button => button.TextContent.Contains("采集中"));
        Assert.Contains("4", busyButton.TextContent);
    }

    [Fact]
    public void PinAbnormalStationsAboveSequenceWhenEnabled()
    {
        var stations = new[]
        {
            Station(1, StationRuntimeState.Idle, Judgement.Ok),
            Station(2, StationRuntimeState.Idle, Judgement.Ok),
            Station(3, StationRuntimeState.Fault),
            Station(4, StationRuntimeState.Idle, Judgement.Ng)
        };
        var cut = Render(stations: stations);
        string[] Titles() => cut.FindAll(".dt-station-title").Select(title => title.TextContent.Trim()).ToArray();

        Assert.Equal(["ST001 工站 1", "ST002 工站 2", "ST003 工站 3", "ST004 工站 4"], Titles());

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("异常优先")).Click();
        Assert.Equal(["ST003 工站 3", "ST004 工站 4", "ST001 工站 1", "ST002 工站 2"], Titles());

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("默认顺序")).Click();
        Assert.Equal(["ST001 工站 1", "ST002 工站 2", "ST003 工站 3", "ST004 工站 4"], Titles());

        cut.FindAll(".dt-station-filter").Single(button => button.TextContent.Contains("异常优先")).Click();
        cut.FindAll(".dt-station-filters .dt-station-filter").Single(button => button.TextContent.Contains("需关注")).Click();
        Assert.Equal(["ST003 工站 3", "ST004 工站 4"], Titles());
    }

    [Fact]
    public void First_kpi_card_is_labeled_shift_ok()
    {
        var cut = Render();
        Assert.StartsWith("本班OK", cut.Find(".dt-kpi-card .dt-kpi-label").TextContent.Trim());
    }

    [Fact]
    public void InitialKpiFailureShowsUnavailableIndependentlyOfCollectorHeartbeat()
    {
        var cut = Render(
            collectorAt: DateTime.Now,
            configureReports: reports =>
            {
                reports.Setup(service => service.GetPieceYieldAsync(
                        It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
                    .Returns(Task.FromException<PieceYieldReport>(new InvalidOperationException("report unavailable")));
                reports.Setup(service => service.GetStationJudgementsAsync(
                        It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .Returns(Task.FromException<IReadOnlyList<StationJudgementCount>>(new InvalidOperationException("station stats unavailable")));
            });

        Assert.Contains("心跳正常", cut.Markup);
        Assert.Contains("统计更新失败，统计不可用", cut.Markup);
        Assert.Contains("重试统计", cut.Markup);
        Assert.All(cut.FindAll(".dt-kpi-card").Take(2),
            card => Assert.Equal("不可用", card.QuerySelector(".dt-kpi-value")?.TextContent.Trim()));
        Assert.All(cut.FindAll(".dt-kpi-card").Where(card => card.TextContent.Contains("本班 NG")),
            card => Assert.Equal("不可用", card.QuerySelector(".dt-kpi-value")?.TextContent.Trim()));
        Assert.DoesNotContain("0 件", cut.FindAll(".dt-kpi-card")[0].QuerySelector(".dt-kpi-value")?.TextContent ?? "");
        // 工单卡不依赖班次统计，报表失败时它仍显示档案状态。
        Assert.Equal("无", cut.FindAll(".dt-kpi-card")[2].QuerySelector(".dt-kpi-value")?.TextContent.Trim());
        Assert.All(cut.FindAll(".dt-kpi-updated").Take(2),
            updated => Assert.Contains("不可用", updated.TextContent));
        Assert.Contains("工单更新于", cut.FindAll(".dt-kpi-updated")[2].TextContent);
        Assert.Contains("不可用", cut.Find(".dt-line-summary").TextContent);
        Assert.Contains("数据最后更新", cut.Find(".dt-line-summary").TextContent);
        Assert.Equal("unavailable", cut.Find(".dt-kpi-card").GetAttribute("data-stats-state"));
    }

    [Fact]
    public void Work_order_card_shows_the_current_order()
    {
        Config.WorkOrders.AddRange(
        [
            new WorkOrder
            {
                Id = 1, Code = "WO-OLD", Status = WorkOrderStatus.InProgress,
                RecipeId = 7, Recipe = new Recipe { Id = 7, Code = "A100", Name = "型号A" },
                PlannedQuantity = 500, StartDate = new DateTime(2026, 10, 20), CreatedAt = new DateTime(2026, 10, 20)
            },
            new WorkOrder
            {
                Id = 2, Code = "WO-NEW", Status = WorkOrderStatus.InProgress, IsCurrent = true,
                RecipeId = 8, Recipe = new Recipe { Id = 8, Code = "B200", Name = "型号B", Model = "MB" },
                PlannedQuantity = 800, StartDate = new DateTime(2026, 10, 28), CreatedAt = new DateTime(2026, 10, 28)
            },
            new WorkOrder
            {
                Id = 3, Code = "WO-WAIT", Status = WorkOrderStatus.Pending,
                CreatedAt = new DateTime(2026, 10, 27)
            }
        ]);
        var cut = Render(activeRecipeCode: "A100");

        // 直通率卡仍带 NG 来源说明。
        Assert.Contains("本班没有不合格件", cut.FindAll(".dt-kpi-card")[1].TextContent);

        var card = cut.FindAll(".dt-kpi-card")[2];
        // 大字就是当前工单号，小字给型号/名称/计划与生产中的张数。
        Assert.Equal("WO-NEW", card.QuerySelector(".dt-kpi-value")?.TextContent.Trim());
        Assert.Contains("MB", card.TextContent);
        Assert.Contains("型号B", card.TextContent);
        Assert.Contains("计划 800 件", card.TextContent);
        // 卡片只讲当前工单，不再汇总生产中的张数。
        Assert.DoesNotContain("生产中 2 张", card.TextContent);
        // 当前工单型号 B200 与当前型号 A100 不一致时会明确提示。
        Assert.Contains("当前型号不一致（当前 A100）", card.TextContent);
        // 没有起点（老数据或未重新设为当前）时不臆造完成数。
        Assert.Contains("完成数从下次设为当前起统计", card.TextContent);
    }

    [Fact]
    public void Work_order_card_estimates_completed_and_remaining_from_current_since()
    {
        var since = DateTime.Now.AddHours(-2);
        Config.WorkOrders.Add(new WorkOrder
        {
            Id = 2,
            Code = "WO-CUR",
            Status = WorkOrderStatus.InProgress,
            IsCurrent = true,
            CurrentSince = since,
            RecipeId = 8,
            Recipe = new Recipe { Id = 8, Code = "B200", Name = "型号B", Model = "MB" },
            PlannedQuantity = 800
        });
        var cut = Render(activeRecipeCode: "B200", configureReports: reports =>
            reports.Setup(service => service.GetPieceYieldAsync(
                    since, It.IsAny<DateTime>(), null, "B200", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PieceYieldReport
                {
                    ByShift = [new DailyThroughput { Total = 300, Ok = 290, Ng = 10 }]
                }));

        var card = cut.FindAll(".dt-kpi-card")[2];
        Assert.Contains("已完成 300 件（OK 290 · NG 10） · 剩余 500 件", card.TextContent);
    }

    [Fact]
    public void Shift_ng_card_lists_per_station_counts()
    {
        var cut = Render(configureReports: reports =>
            reports.Setup(service => service.GetStationJudgementsAsync(
                    It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<StationJudgementCount>
                {
                    new() { StationId = 2, StationCode = "OP140", Ok = 40, Ng = 7 },
                    new() { StationId = 1, StationCode = "OP130", Ok = 50, Ng = 3 }
                }));

        // 当前间隔卡已被本班 NG 卡替换。
        Assert.DoesNotContain("当前间隔", cut.Markup);
        var card = cut.FindAll(".dt-kpi-card")[3];
        Assert.Contains("本班 NG", card.TextContent);
        Assert.Equal("10", card.QuerySelector(".dt-kpi-value")?.TextContent.Trim());
        Assert.Contains("按工站 NG 数量：OP130 3 件 · OP140 7 件", cut.Markup);

        // 工站卡片也带上本班 OK/NG（默认工站 id=1 为 ST001）。
        Assert.Contains("OK 50", cut.Markup);
        Assert.Contains("NG 3", cut.Markup);
    }

    [Fact]
    public void Work_order_card_has_no_mismatch_note_when_models_match()
    {
        Config.WorkOrders.Add(new WorkOrder
        {
            Id = 2,
            Code = "WO-NEW",
            Status = WorkOrderStatus.InProgress,
            IsCurrent = true,
            RecipeId = 8,
            Recipe = new Recipe { Id = 8, Code = "B200", Name = "型号B", Model = "MB" },
            PlannedQuantity = 800,
            CreatedAt = new DateTime(2026, 10, 28)
        });
        var cut = Render(activeRecipeCode: "B200");

        var card = cut.FindAll(".dt-kpi-card")[2];
        Assert.DoesNotContain("当前型号不一致", card.TextContent);
        Assert.DoesNotContain("未设置当前型号", card.TextContent);
    }

    [Fact]
    public void LaterKpiFailureKeepsOldNumbersAndShowsLastSuccessTime()
    {
        var calls = 0;
        var cut = Render(configureReports: reports => reports
            .Setup(service => service.GetPieceYieldAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                return calls == 1
                    ? Task.FromResult(new PieceYieldReport
                    {
                        ByShift = [new DailyThroughput { Total = 12, Ok = 10, Ng = 2, QualityNg = 2 }]
                    })
                    : Task.FromException<PieceYieldReport>(new InvalidOperationException("report unavailable"));
            }));

        Assert.Equal("10 件", cut.Find(".dt-kpi-card .dt-kpi-value").TextContent.Trim());
        Assert.Contains("总数 12 件", cut.Find(".dt-kpi-card .dt-kpi-hint").TextContent);

        cut.Find(".dt-kpi-refresh button").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("统计更新失败，以下为", cut.Markup);
            Assert.Contains("的结果", cut.Markup);
            Assert.Contains("直通率", cut.Markup);
            Assert.Equal("10 件", cut.Find(".dt-kpi-card .dt-kpi-value").TextContent.Trim());
            Assert.Equal("83.3%", cut.FindAll(".dt-kpi-card")[1].QuerySelector(".dt-kpi-value")?.TextContent.Trim());
            Assert.Contains("10 件", cut.Find(".dt-kpi-card").TextContent);
            Assert.Contains("83.3%", cut.Markup);
            Assert.Contains("统计更新失败，以下为", cut.Find(".dt-kpi-updated").TextContent);
            Assert.Contains("重试统计", cut.Markup);
            Assert.Contains("心跳正常", cut.Markup);
            Assert.Equal("stale", cut.Find(".dt-kpi-card").GetAttribute("data-stats-state"));
        });
    }

    [Fact]
    public void Line_summary_and_each_kpi_show_caliber_sample_and_last_update()
    {
        var cut = Render(configureReports: reports => reports
            .Setup(service => service.GetPieceYieldAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PieceYieldReport
            {
                ByShift = [new DailyThroughput { Total = 12, Ok = 10, Ng = 2, QualityNg = 2 }]
            }));

        var summary = cut.Find(".dt-line-summary");
        Assert.Contains("整线汇总", summary.TextContent);
        Assert.Contains("总产量", summary.TextContent);
        Assert.Contains("当前运行工站数", summary.TextContent);
        Assert.Contains("报警工站数", summary.TextContent);
        Assert.Contains("停线工站数", summary.TextContent);
        Assert.Contains("12", summary.TextContent);
        Assert.Contains("数据最后更新于", cut.Find(".dt-line-updated").TextContent);

        var cards = cut.FindAll(".dt-kpi-card");
        Assert.Equal(4, cards.Count);
        Assert.All(cards, card =>
        {
            Assert.False(string.IsNullOrWhiteSpace(card.QuerySelector(".dt-kpi-caliber")?.TextContent));
            Assert.False(string.IsNullOrWhiteSpace(card.QuerySelector(".dt-kpi-sample")?.TextContent));
        });
        Assert.Contains("样本数量：本班完成总数 12 件", cards[0].TextContent);
        Assert.Contains("统计口径", cards[0].TextContent);
        Assert.Contains("直通率", cards[1].TextContent);
        Assert.Contains("83.3%", cards[1].TextContent);
        Assert.Contains("OK 10", cards[1].TextContent);
        Assert.Contains("NG 2", cards[1].TextContent);
    }

    private static StationLiveTag Tag(string name, bool warning = false, bool outOfLimit = false, bool noData = false)
        => new()
        {
            Name = name,
            Display = noData ? "-" : "11",
            NumericValue = noData ? null : 11,
            TextValue = null,
            LowerLimit = 10,
            UpperLimit = 12,
            Warning = warning,
            OutOfLimit = outOfLimit
        };

    [Fact]
    public void AttentionIncludesStationsWithOpenDeviceAlarms()
    {
        // seeded via WebTestBase.AlarmBoard before first service resolve
        AlarmBoard.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("custom:8:1", LineAlarmKind.CustomDevice, "工站 ST008 电机过热：当前 90，限值 80（高于）")
        ]));

        var stations = new[]
        {
            Station(8, StationRuntimeState.Idle, Judgement.Ok),
            Station(9, StationRuntimeState.Idle, Judgement.Ok)
        };
        var cut = Render(stations: stations);
        var attentionButton = cut.FindAll(".dt-station-filters .dt-station-filter")
            .Single(button => button.TextContent.Contains("需关注"));
        Assert.Contains("1", attentionButton.TextContent);

        attentionButton.Click();
        Assert.Single(cut.FindAll(".dash-station"));
        Assert.Contains("ST008", cut.Markup);
        Assert.Contains("报警 1", cut.Markup);
        Assert.DoesNotContain("ST009", cut.Markup);
    }


    [Fact]
    public void Startup_recovery_shows_recovering_instead_of_running_heartbeat()
    {
        var cut = Render(
            collectorAt: DateTime.Now,
            readiness: new CollectionReadinessStatus(
                false,
                "恢复尚未完成：确认 PLC 当前状态",
                DateTime.Now,
                RecoveryPhase.InProgress,
                RecoveryStep.ConfirmPlcState));

        Assert.Contains("恢复中 · 确认 PLC 当前状态", cut.Markup);
        Assert.DoesNotContain("心跳正常", cut.Markup);
        Assert.Contains("启动恢复尚未完成", cut.Markup);
    }

    [Fact]
    public void Blocked_recovery_shows_reconciliation_failure_instead_of_running_heartbeat()
    {
        var cut = Render(
            collectorAt: DateTime.Now,
            readiness: new CollectionReadinessStatus(
                false,
                "SessionIndex 日志存在未对账项",
                DateTime.Now,
                RecoveryPhase.Blocked,
                RecoveryStep.ReconcileIndexes));

        Assert.Contains("启动核对未完成", cut.Markup);
        Assert.Contains("SessionIndex 日志存在未对账项", cut.Markup);
        Assert.DoesNotContain("心跳正常", cut.Markup);
    }

    [Fact]
    public void Station_all_filter_count_matches_configured_station_scope()
    {
        var layoutStore = new Mock<DataTrace.Web.Services.IDashboardLayoutStore>();
        layoutStore.Setup(s => s.Load(It.IsAny<string>())).Returns(new DataTrace.Web.Services.DashboardLayoutConfig
        {
            StationIds = [1, 2]
        });

        var cut = Render(configureServices: services => services.AddSingleton(layoutStore.Object));
        var allButton = cut.FindAll(".dt-station-filters .dt-station-filter")
            .Single(button => button.TextContent.Contains("全部"));
        Assert.Contains("2", allButton.TextContent);
        Assert.Contains("显示 2 / 2 台", cut.Markup);
    }

    [Fact]
    public void Station_card_renders_custom_scope_label()
    {
        RenderPopoverHost();
        var cut = Context.Render<DataTrace.Web.Components.Shared.StationCard>(parameters => parameters
            .Add(card => card.Station, Station(1, StationRuntimeState.Idle, Judgement.Ok))
            .Add(card => card.ScopeLabel, "近 7 天")
            .Add(card => card.ShiftCounts, new StationJudgementCount
            {
                StationId = 1,
                StationCode = "ST001",
                Ok = 10,
                Ng = 1
            }));

        Assert.Contains("近 7 天", cut.Markup);
        Assert.DoesNotContain(">本班<", cut.Markup);
    }

    [Fact]
    public void Multiple_disconnected_plcs_aggregate_into_single_expandable_alert()
    {
        var cut = Context.Render<DataTrace.Web.Components.Dashboard.DashboardAlerts>(parameters => parameters
            .Add(a => a.CollectEnabled, true)
            .Add(a => a.Plcs, new[]
            {
                new PlcRuntimeStatus { Name = "PLC-1", Connected = false, LastError = "超时", AffectedStations = ["ST001"] },
                new PlcRuntimeStatus { Name = "PLC-2", Connected = false, LastError = "拒绝连接", AffectedStations = ["ST002"] }
            }));

        Assert.Contains("共有 2 台 PLC 连接异常（PLC-1、PLC-2），影响 2 个工站", cut.Markup);
        Assert.DoesNotContain("拒绝连接", cut.Markup);

        cut.FindAll("button").Single(b => b.TextContent.Contains("展开明细")).Click();
        Assert.Contains("拒绝连接", cut.Markup);
    }

    [Fact]
    public void Unacknowledged_alarm_filter_excludes_acknowledged_incidents()
    {
        var layoutStore = new Mock<DataTrace.Web.Services.IDashboardLayoutStore>();
        layoutStore.Setup(s => s.Load(It.IsAny<string>())).Returns(new DataTrace.Web.Services.DashboardLayoutConfig
        {
            AlarmFilter = "unacknowledged"
        });

        AlarmBoard.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("fault:8", LineAlarmKind.StationFault, "ST008 故障", StationId: 8),
            new LineAlarm("fault:9", LineAlarmKind.StationFault, "ST009 故障", StationId: 9)
        ]));

        var incidents = new Mock<IAlarmIncidents>();
        incidents.Setup(x => x.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new AlarmIncidentDraft
                {
                    Id = 1,
                    Key = "fault:8",
                    Kind = LineAlarmKind.StationFault,
                    Message = "ST008 故障",
                    StationId = 8,
                    AcknowledgedAt = DateTime.Now,
                    AcknowledgedBy = "op1"
                },
                new AlarmIncidentDraft
                {
                    Id = 2,
                    Key = "fault:9",
                    Kind = LineAlarmKind.StationFault,
                    Message = "ST009 故障",
                    StationId = 9
                }
            ]);

        var stations = new[]
        {
            Station(8, StationRuntimeState.Idle, Judgement.Ok),
            Station(9, StationRuntimeState.Idle, Judgement.Ok)
        };
        var cut = Render(
            stations: stations,
            configureServices: services =>
            {
                services.AddSingleton(layoutStore.Object);
                services.AddSingleton(incidents.Object);
            });

        var attentionButton = cut.FindAll(".dt-station-filters .dt-station-filter")
            .Single(button => button.TextContent.Contains("需关注"));
        Assert.Contains("1", attentionButton.TextContent);
        attentionButton.Click();
        Assert.Contains("ST009", cut.Markup);
        Assert.DoesNotContain("ST008", cut.Markup);
    }

    [Fact]
    public void AttentionIncludesDriftWarningAndUnconfiguredJudgement()
    {
        AlarmBoard.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("drift:4:1", LineAlarmKind.ProcessDrift, "工站 ST004 点位温度过程漂移", StationId: 4)
        ]));

        var stations = new[]
        {
            Station(1, StationRuntimeState.Idle, Judgement.Ok, [Tag("预警", warning: true)]),
            Station(2, StationRuntimeState.Busy, Judgement.Ng),
            Station(3, StationRuntimeState.Idle, Judgement.None, [UnconfiguredTag("托盘号")]),
            Station(4, StationRuntimeState.Idle, Judgement.Ok),
            Station(5, StationRuntimeState.Idle, Judgement.Ok, [Tag("压力")])
        };

        var cut = Render(stations: stations);
        var attentionButton = cut.FindAll(".dt-station-filters .dt-station-filter")
            .Single(button => button.TextContent.Contains("需关注"));
        Assert.Contains("4", attentionButton.TextContent);

        attentionButton.Click();
        Assert.Equal(4, cut.FindAll(".dash-station").Count);
        Assert.Contains("ST001", cut.Markup);
        Assert.Contains("ST002", cut.Markup);
        Assert.Contains("ST003", cut.Markup);
        Assert.Contains("ST004", cut.Markup);
        Assert.DoesNotContain("ST005", cut.Markup);
        Assert.Contains("质量风险", cut.Markup);
        Assert.Contains("未配置判定", cut.Markup);
    }

    [Fact]
    public void RecoveredPendingAlarmsAreCountedApartFromCurrentFaults()
    {
        AlarmBoard.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("fault:1", LineAlarmKind.StationFault, "工站 ST001 采集故障。（已恢复，仍待接手）", StationId: 1),
            new LineAlarm("fault:2", LineAlarmKind.StationFault, "工站 ST002 采集故障。", StationId: 2)
        ]));

        var stations = new[]
        {
            Station(1, StationRuntimeState.Idle, Judgement.Ok),
            Station(2, StationRuntimeState.Fault)
        };
        var cut = Render(stations: stations);

        var recovered = cut.Find("[data-bucket=recovered-unowned]");
        var current = cut.Find("[data-bucket=current-fault]");
        Assert.Contains("1 项", recovered.TextContent);
        Assert.Contains("待接手事项", recovered.TextContent);
        Assert.DoesNotContain("2 项", recovered.TextContent);
        Assert.Contains("运行故障", current.TextContent);
        Assert.Contains("2 项", current.TextContent);
    }

    [Fact]
    public void LaterKpiFailureRetryRestoresFreshStats()
    {
        var calls = 0;
        var cut = Render(configureReports: reports => reports
            .Setup(service => service.GetPieceYieldAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                return calls == 2
                    ? Task.FromException<PieceYieldReport>(new InvalidOperationException("report unavailable"))
                    : Task.FromResult(new PieceYieldReport
                    {
                        ByShift = [new DailyThroughput { Total = 12, Ok = 10, Ng = 2, QualityNg = 2 }]
                    });
            }));

        cut.Find(".dt-kpi-refresh button").Click();
        cut.WaitForAssertion(() => Assert.Contains("统计更新失败，以下为", cut.Markup));

        cut.Find(".dt-kpi-error button").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("统计更新失败", cut.Markup);
            Assert.Equal("10 件", cut.Find(".dt-kpi-card .dt-kpi-value").TextContent.Trim());
            Assert.Equal("fresh", cut.Find(".dt-kpi-card").GetAttribute("data-stats-state"));
        });
    }

    [Fact]
    public void DesktopKpiUsesVerticalHierarchyAndKeepsStationNamesReadable()
    {
        var cut = Render(configureReports: reports =>
        {
            reports.Setup(service => service.GetPieceYieldAsync(
                    It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PieceYieldReport
                {
                    ByShift = [new DailyThroughput { Total = 12, Ok = 10, Ng = 2, QualityNg = 2 }],
                    Drag = new PieceYieldDrag { StationCode = "ST040", PointName = "压力", PieceCount = 2 },
                    FirstNg = new PieceFirstNg { StationCode = "ST040", PieceCount = 2 }
                });
            reports.Setup(service => service.GetStationJudgementsAsync(
                    It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<StationJudgementCount>
                {
                    new() { StationId = 1, StationCode = "ST040-LONG", Ok = 8, Ng = 2 }
                });
        });

        var cards = cut.FindAll(".dt-kpi-card");
        Assert.All(cards, card =>
        {
            Assert.NotNull(card.QuerySelector(".dt-kpi-main .dt-kpi-label"));
            Assert.NotNull(card.QuerySelector(".dt-kpi-main .dt-kpi-value"));
            Assert.NotNull(card.QuerySelector(".dt-kpi-basis .dt-kpi-sample"));
            Assert.False(string.IsNullOrWhiteSpace(card.QuerySelector(".dt-kpi-sample")?.TextContent));
        });
        Assert.Contains("统计口径", cards[0].TextContent);
        Assert.Contains("样本数量：本班完成总数 12 件", cards[0].TextContent);
        Assert.Contains("班次口径", cards[0].TextContent);
        Assert.NotNull(cards[1].QuerySelector(".dt-kpi-aux"));
        Assert.Contains("首因：", cards[1].TextContent);
        Assert.Contains("不合格多出在 ST040 压力，2 件", cards[1].TextContent);
        Assert.Contains("最先坏在 ST040，2 件", cards[1].TextContent);
        Assert.Contains("ST040-LONG", cut.Find(".dt-ng-bar-label").TextContent);
        Assert.DoesNotContain("10-12 08:00…", cut.Markup);
        Assert.DoesNotContain(">不…<", cut.Markup);
    }

    private static StationLiveTag UnconfiguredTag(string name)
        => new()
        {
            Name = name,
            Display = "A12",
            NumericValue = null,
            TextValue = "A12",
            LowerLimit = null,
            UpperLimit = null
        };
}
