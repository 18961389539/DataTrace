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
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public class WorkbenchTodoServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 10, 0, 0);

    private static Station Station(int id, string code, int plcId, int sequence = 1) => new()
    {
        Id = id,
        Code = code,
        Name = code + " 工站",
        PlcConnectionId = plcId,
        Sequence = sequence,
        Enabled = true
    };

    private static TagQualityFinding Finding(int tagId, bool suppressed = false) => new(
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
        Now.AddMinutes(-5),
        30,
        suppressed ? 0.3 : 0.9,
        suppressed,
        suppressed ? "设备停机" : null);

    private static TagQualityDiagnosisReport DiagnosisReport(params TagQualityFinding[] findings)
        => new(Now, TimeSpan.FromHours(1), findings, findings.Length, 100, "测试报告");

    [Fact]
    public async Task Missing_services_degrade_to_zero_without_throwing()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var report = await new WorkbenchTodoService(services).BuildAsync(AppRoles.Operator, "op", Now);

        Assert.Equal(AppRoles.Operator, report.Role);
        Assert.Equal(4, report.Items.Count);
        Assert.All(report.Items, item => Assert.Equal(0, item.Count));
        Assert.Equal(0, report.TotalCount);
        Assert.Empty(report.Notes);
    }

    [Fact]
    public async Task Failing_alarm_source_adds_note_and_other_rows_still_load()
    {
        var alarms = new Mock<IAlarmIncidents>();
        alarms.Setup(a => a.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        var trace = new Mock<IProductTraceabilityService>();
        trace.Setup(t => t.ListPendingRetestAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProductReworkRecord { ProductSerialNo = "SN-001", Result = ProductReworkResult.Pending }
            ]);

        var provider = new ServiceCollection()
            .AddSingleton(alarms.Object)
            .AddSingleton(trace.Object)
            .BuildServiceProvider();

        var report = await new WorkbenchTodoService(provider).BuildAsync(AppRoles.Operator, "op", Now);

        var alarmRow = Assert.Single(report.Items, item => item.Key == "alarms-to-take");
        Assert.Equal(0, alarmRow.Count);
        Assert.True(alarmRow.IsDegraded);
        var retestRow = Assert.Single(report.Items, item => item.Key == "retest-pending");
        Assert.Equal(1, retestRow.Count);
        Assert.False(retestRow.IsDegraded);
        Assert.Contains(report.Notes, note => note.Contains("报警"));
        Assert.DoesNotContain(report.Notes, note => note.Contains("复测"));
    }

    [Fact]
    public async Task Engineer_report_aggregates_communication_diagnosis_config_mes_equipment_and_reviews()
    {
        var config = new FakeConfigRepository
        {
            Snapshot = new AppConfigurationSnapshot { Stations = [Station(1, "ST-01", plcId: 2)] }
        };
        config.PendingReviews.Add(new ConfigurationReviewRecord(
            1, 11, 3, "engineer-a", Now.AddMinutes(-30), null, null,
            ConfigurationReviewDecision.Pending, null, false, null, null, null, null, null));
        config.PendingReviews.Add(new ConfigurationReviewRecord(
            2, 12, 3, "engineer-b", Now.AddHours(-2), "admin", Now.AddHours(-1),
            ConfigurationReviewDecision.Approved, "ok", true, null, null, null, null, null));

        var hub = new Mock<IRuntimeStatusHub>();
        hub.SetupGet(h => h.Stations).Returns((IReadOnlyList<StationRuntimeStatus>)
        [
            new StationRuntimeStatus { StationId = 1, StationCode = "ST-01", State = StationRuntimeState.Fault }
        ]);
        hub.SetupGet(h => h.Plcs).Returns((IReadOnlyList<PlcRuntimeStatus>)
        [
            new PlcRuntimeStatus { PlcConnectionId = 2, Name = "PLC-2", Connected = false, State = PlcConnectionState.Disconnected, FailureStreak = 2 },
            new PlcRuntimeStatus { PlcConnectionId = 3, Name = "PLC-3", Connected = false, State = PlcConnectionState.Disconnected, FailureStreak = 1 },
            new PlcRuntimeStatus { PlcConnectionId = 9, Name = "PLC-9", Connected = true, State = PlcConnectionState.Connected }
        ]);

        var diagnosis = new Mock<ITagQualityDiagnosisService>();
        diagnosis.SetupGet(d => d.Current).Returns(DiagnosisReport(Finding(1), Finding(2), Finding(3, suppressed: true)));

        var drafts = new Mock<IConfigDraftStore>();
        drafts.Setup(d => d.ListKeysAsync("", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["station:1", "plc:2"]);

        var mes = new Mock<IMesReconciliationService>();
        mes.Setup(m => m.BuildAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MesReconciliationReport
            {
                GeneratedAt = Now,
                Differences =
                [
                    new MesReconciliationDifference(MesReconciliationDifferenceKind.DeadLetter, "WO-01", "A", "2026-12", null, null, "SN-1", "P1", null, "超时", Now),
                    new MesReconciliationDifference(MesReconciliationDifferenceKind.RetryWaiting, "WO-01", "A", "2026-12", null, null, "SN-2", "P1", null, "等待重试", Now),
                    new MesReconciliationDifference(MesReconciliationDifferenceKind.ManualReview, "WO-01", "A", "2026-12", null, null, "SN-3", "P1", null, "人工核对", Now)
                ]
            });

        var trace = new Mock<IProductTraceabilityService>();
        trace.Setup(t => t.ListEquipmentAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TestEquipment { Id = 1, Code = "EQ-01", Name = "扭矩仪", Enabled = true, NextCalibrationDueAt = Now.AddDays(5) },
                new TestEquipment { Id = 2, Code = "EQ-02", Name = "气密仪", Enabled = true, NextCalibrationDueAt = Now.AddDays(90) },
                new TestEquipment { Id = 3, Code = "EQ-03", Name = "未校准设备", Enabled = true }
            ]);

        var provider = new ServiceCollection()
            .AddSingleton<IConfigRepository>(config)
            .AddSingleton(hub.Object)
            .AddSingleton(diagnosis.Object)
            .AddSingleton(drafts.Object)
            .AddSingleton(mes.Object)
            .AddSingleton(trace.Object)
            .BuildServiceProvider();

        var report = await new WorkbenchTodoService(provider).BuildAsync(AppRoles.Engineer, "eng", Now);

        Assert.Equal(AppRoles.Engineer, report.Role);
        Assert.Empty(report.Notes);
        Assert.Equal(7, report.Items.Count);
        Assert.Equal(2, report.Items.Single(i => i.Key == "comm-fault-stations").Count); // ST-01 去重 + 未关联工站的 PLC-3
        Assert.Equal(2, report.Items.Single(i => i.Key == "data-anomaly-tags").Count); // 被抑制的不算
        Assert.Equal(2, report.Items.Single(i => i.Key == "config-drafts").Count);
        Assert.Equal(3, report.Items.Single(i => i.Key == "mes-upload-failures").Count);
        Assert.Equal(1, report.Items.Single(i => i.Key == "equipment-calibration-due").Count);
        Assert.Equal(1, report.Items.Single(i => i.Key == "config-reviews-pending").Count); // 仅 Pending
        Assert.Equal(11, report.TotalCount);
        Assert.Equal("/diagnostics#diag-plc", report.Items.Single(i => i.Key == "comm-fault-stations").Href);
        Assert.Equal("/config/settings#versions", report.Items.Single(i => i.Key == "config-reviews-pending").Href);
    }

    [Fact]
    public async Task Mes_failures_fall_back_to_summary_when_difference_rows_are_empty()
    {
        var mes = new Mock<IMesReconciliationService>();
        mes.Setup(m => m.BuildAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MesReconciliationReport
            {
                GeneratedAt = Now,
                Summary =
                [
                    new MesReconciliationSummaryRow("WO-01", "A", 10, 10, 7, 0, 1, 2)
                ]
            });

        var provider = new ServiceCollection().AddSingleton(mes.Object).BuildServiceProvider();
        var report = await new WorkbenchTodoService(provider).BuildAsync(AppRoles.Engineer, "eng", Now);

        Assert.Equal(3, report.Items.Single(i => i.Key == "mes-upload-failures").Count);
        Assert.Equal("/mes-reconciliation", report.Items.Single(i => i.Key == "mes-upload-failures").Href);
    }

    [Fact]
    public async Task Operator_total_count_excludes_workorder_quantity_metric()
    {
        var config = new FakeConfigRepository();
        config.WorkOrders.Add(new WorkOrder
        {
            Id = 1,
            Code = "WO-100",
            PlannedQuantity = 500,
            IsCurrent = true,
            Status = WorkOrderStatus.InProgress
        });
        var alarms = new Mock<IAlarmIncidents>();
        alarms.Setup(a => a.ListAttentionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new AlarmIncidentDraft { Key = "a1", Message = "过载", ExplicitStatus = AlarmIncidentState.Raised, Severity = AlarmSeverity.Critical }
            ]);

        var provider = new ServiceCollection()
            .AddSingleton<IConfigRepository>(config)
            .AddSingleton(alarms.Object)
            .BuildServiceProvider();

        var report = await new WorkbenchTodoService(provider).BuildAsync(AppRoles.Operator, "op", Now);

        Assert.Equal(1, report.TotalCount);
        Assert.Equal(500, report.Items.Single(i => i.Key == "workorder-unfinished").Count);
        Assert.True(report.Items.Single(i => i.Key == "workorder-unfinished").IsQuantityMetric);
    }
}
