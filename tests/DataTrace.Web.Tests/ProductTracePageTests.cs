using System.Security.Claims;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>产品数字档案页面：八段式档案展示、正反向追溯、绑定/返工/设备操作入口与 PDF 质量报告。</summary>
public class ProductTracePageTests : WebTestBase
{
    private static readonly DateTime T0 = new(2027, 1, 5, 10, 0, 0, DateTimeKind.Local);
    private readonly Mock<IProductTraceabilityService> _service = new();

    private static ProductMeasurementItem Measurement() => new(
        "202701", 1001, 101, "OP10", "压装工站", T0, "压力", "kN", 12.5, null,
        8, 12, true, false, "NG", "型号覆盖", "r2", "Normal", null);

    private static ProductDigitalDossier SampleDossier()
    {
        var measurement = Measurement();
        return new ProductDigitalDossier
        {
            SerialNo = "P-001",
            BasicInfo = new ProductBasicInfo(
                "P-001", "R-A", "A100 电机控制器", "WO-2027-001", "A100",
                ["PLT-01"], T0, T0.AddMinutes(4), 1, 3, "流程异常",
                new ProductJudgementSummary(Judgement.Ng, Judgement.Ok, 1, 0, ["压装尺寸超差"],
                    "首次判定 NG；返工 1 次；返工原因：压装尺寸超差；最终判定 OK")),
            StationHistory =
            [
                new ProductStationHistoryItem(
                    "202701", 1001, 101, 10, "OP10", "压装工站", 10,
                    T0, T0.AddSeconds(2), 2000, ResultCodes.QualityRejected, "质量不合格",
                    Judgement.Ng, "R-A", "压力超限", 1, 1, 1)
            ],
            Measurements = [measurement],
            Curves =
            [
                new ProductCurveItem(
                    "202701", 1001, 101, "OP10", "压装工站", T0, 1, "PRESS", "压力位移曲线",
                    120, "curves/202701/201.dtcurve", 4096,
                    [new ProductCurveFeatureItem("压力", "Y", 120, "峰值 12.4")])
            ],
            Attachments =
            [
                new ProductAttachmentItem("202701", 1001, "OP10", "压装工站", T0, "检测图片",
                    "archives/202701/1001.jpg", 2048, "质量不合格")
            ],
            Anomalies =
            [
                new TraceAnomaly(TraceAnomalyKind.SkippedStation, "OP20", "拧紧工站",
                    "跳站：OP20 拧紧工站 无记录，但后续工站已有生产记录", "202701", 101)
            ],
            Alarms =
            [
                new ProductAlarmItem(1, "OP10.PRESS", "压力超限报警", AlarmSeverity.High, "已发生待接手",
                    T0, T0, 2, 10, "OP10", "202701", 1001, 1)
            ],
            QualityIncidents =
            [
                new ProductQualityIncidentItem(1, "QI-2027-001", "压装压力超限",
                    QualityIncidentStatus.Open, QualityIncidentSeverity.High, "OP10", "202701", 1001, T0)
            ],
            ReworkRecords =
            [
                new ProductReworkRecord
                {
                    Id = 1,
                    ProductSerialNo = "P-001",
                    Kind = ProductReworkKind.Rework,
                    StationCode = "OP10",
                    Reason = "压装尺寸超差",
                    Operator = "admin",
                    OccurredAt = T0.AddMinutes(20),
                    Result = ProductReworkResult.Ok
                }
            ],
            MesUploads =
            [
                new MesUploadItem(1, "202701", 101, "EV-001", "P-001", "PLT-01", "OP10", "session",
                    MesOutboxStatus.Sent, "已推送", 2, T0, T0, null, "MES-ACK-1")
            ],
            Genealogy =
            [
                new ProductGenealogyBinding
                {
                    Id = 1,
                    ProductSerialNo = "P-001",
                    ComponentSerialNo = "CMP-002",
                    ComponentBatchNo = "BATCH-B",
                    ComponentPartNo = "PART-01",
                    ComponentName = "压力传感器",
                    Supplier = "供应商乙",
                    StationCode = "OP10",
                    BoundAt = T0.AddMinutes(30),
                    BoundBy = "admin",
                    IsActive = true
                },
                new ProductGenealogyBinding
                {
                    Id = 2,
                    ProductSerialNo = "P-001",
                    ComponentSerialNo = "CMP-001",
                    ComponentBatchNo = "BATCH-A",
                    ComponentPartNo = "PART-01",
                    ComponentName = "压力传感器",
                    Supplier = "供应商甲",
                    StationCode = "OP10",
                    BoundAt = T0.AddMinutes(5),
                    BoundBy = "admin",
                    IsActive = false,
                    UnboundAt = T0.AddMinutes(29),
                    UnboundBy = "admin",
                    UnbindReason = "来料不良更换"
                }
            ],
            ProcessSnapshots =
            [
                new ProductProcessSnapshotItem(
                    "202701", 1001, 101, "OP10", "压装工站", T0, "R-A", 7, "Model=A100",
                    [measurement])
            ],
            Equipment =
            [
                new EquipmentCalibrationItem(
                    new TestEquipment
                    {
                        Id = 1,
                        Code = "EQ-001",
                        Name = "压力测试仪",
                        StationCode = "OP10",
                        Model = "PT-200",
                        SerialNumber = "SN-EQ-1",
                        CalibrationDate = DateTime.Today.AddDays(-1),
                        NextCalibrationDueAt = DateTime.Today.AddDays(10),
                        CalibrationCertificateNo = "CAL-2027-01",
                        CalibrationAgency = "计量院",
                        Enabled = true
                    },
                    EquipmentCalibrationStatus.ExpiringSoon,
                    10)
            ],
            SessionRoutes =
            [
                new ProductSessionRoute(
                    "202701",
                    101,
                    "按采集时配置修订 #7 还原工艺路线",
                    true,
                    [
                        new ProductStationRouteItem(10, "OP10", "压装工站", 10, TraceStationStatus.Visited, 1, "已过站：OP10 压装工站"),
                        new ProductStationRouteItem(20, "OP20", "拧紧工站", 20, TraceStationStatus.Skipped, 0, "跳站：OP20 拧紧工站 无记录，但后续工站已有生产记录")
                    ],
                    [])
            ],
            JudgementHistory =
            [
                new ProductJudgementHistoryItem(
                    T0, T0.AddMinutes(4), "生产判定", Judgement.None, Judgement.Ng,
                    "首次生产判定 NG", "", "OP10", 101, "202701", 1001, null),
                new ProductJudgementHistoryItem(
                    T0.AddMinutes(20), T0.AddMinutes(21), "返工补录", Judgement.Ng, Judgement.Ok,
                    "返工 · OK · 压装尺寸超差", "admin", "OP10", 101, "202701", 1001, 1)
            ],
            GeneratedAt = T0.AddHours(1)
        };
    }

    private void RegisterService()
    {
        _service.Setup(s => s.GetDossierAsync("P-001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(SampleDossier());
        _service.Setup(s => s.TraceForwardAsync("BATCH-A", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductForwardTraceResult("BATCH-A", 1,
            [
                new ProductForwardTraceItem("P-001", 1, 2, T0,
                    [
                        new ProductGenealogyBinding
                        {
                            Id = 2,
                            ProductSerialNo = "P-001",
                            ComponentSerialNo = "CMP-001",
                            ComponentBatchNo = "BATCH-A",
                            ComponentPartNo = "PART-01",
                            IsActive = false
                        }
                    ])
            ]));
        _service.Setup(s => s.AddReworkAsync(It.IsAny<AddProductReworkRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductReworkRecord { Id = 9, ProductSerialNo = "P-001" });
        _service.Setup(s => s.BindComponentAsync(It.IsAny<BindComponentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductGenealogyBinding { Id = 10, ProductSerialNo = "P-001", ComponentSerialNo = "CMP-NEW" });
        Context.Services.AddSingleton(_service.Object);
    }

    private async Task<(IRenderedComponent<ProductTrace> Cut, string DossierHtml)> RenderWithDossierAsync()
    {
        RegisterService();
        RenderPopoverHost();
        var cut = Context.Render<ProductTrace>();
        TypeInto(cut, "产品 SN", "P-001");
        ClickButton(cut, "查询档案");
        cut.WaitForAssertion(() => Assert.Contains("1. 基本生产信息", cut.Markup));
        return (cut, cut.Markup);
    }

    [Fact]
    public async Task Dossier_page_shows_all_sections_and_key_traceability_data()
    {
        var (cut, html) = await RenderWithDossierAsync();

        foreach (var heading in new[]
                 {
                     "1. 基本生产信息",
                     "2. 工站生产履历",
                     "3. 关键测量数据",
                     "4. 曲线与检测图片",
                     "5. 报警与异常",
                     "6. 返工与复测",
                     "7. MES 上传记录",
                     "8. 物料与零部件批次",
                     "9. 工艺参数历史快照",
                     "10. 测试设备与校准信息"
                 })
        {
            Assert.Contains(heading, html);
        }

        Assert.Contains("P-001", html);
        Assert.Contains("A100 电机控制器", html);
        Assert.Contains("WO-2027-001", html);
        Assert.Contains("首次判定 NG", html);
        Assert.Contains("最终判定 OK", html);
        Assert.Contains("跳站", html);
        Assert.Contains("压力位移曲线", html);
        Assert.Contains("检测图片", html);
        Assert.Contains("OP10.PRESS", html);
        Assert.Contains("QI-2027-001", html);
        Assert.Contains("压装尺寸超差", html);
        Assert.Contains("MES-ACK-1", html);
        Assert.Contains("CMP-002", html);
        Assert.Contains("CMP-001", html);
        Assert.Contains("来料不良更换", html);
        Assert.Contains("Model=A100", html);
        Assert.Contains("EQ-001", html);
        Assert.Contains("即将到期", html);
        Assert.Contains("生成 PDF 质量报告", cut.Markup);
    }

    [Fact]
    public async Task Dossier_starts_with_summary_of_verdict_abnormal_station_measurement_rework_and_mes()
    {
        var (cut, html) = await RenderWithDossierAsync();

        var summary = cut.Find("[data-testid=dossier-summary]");
        Assert.True(html.IndexOf("dossier-summary", StringComparison.Ordinal)
                    < html.IndexOf("1. 基本生产信息", StringComparison.Ordinal));
        Assert.Equal("🟢 OK", cut.Find("[data-testid=summary-verdict]").TextContent.Trim());
        Assert.Contains("最终结论", summary.TextContent);
        Assert.Equal("OP10 压装工站", cut.Find("[data-summary-field=first-abnormal-station] dd").TextContent.Trim());
        Assert.Equal("压装工站压力超过上限", cut.Find("[data-summary-field=abnormal-reason] dd").TextContent.Trim());
        Assert.Equal("12.50 kN", cut.Find("[data-summary-field=actual-value] dd").TextContent.Trim());
        Assert.Equal("规格上限", cut.Find("[data-summary-field=limit] dt").TextContent.Trim());
        Assert.Equal("12.00 kN", cut.Find("[data-summary-field=limit] dd").TextContent.Trim());
        Assert.Equal("4.17%", cut.Find("[data-summary-field=exceed-ratio] dd").TextContent.Trim());
        Assert.Equal("返工完成", cut.Find("[data-summary-field=rework] dd").TextContent.Trim());
        Assert.Equal("已上传", cut.Find("[data-summary-field=mes] dd").TextContent.Trim());
        Assert.Equal("查看异常曲线", cut.Find("[data-testid=summary-action]").TextContent.Trim());
        Assert.Equal("#dossier-curves", cut.Find("[data-testid=summary-action]").GetAttribute("href"));
        Assert.Equal(9, cut.FindAll("[data-summary-field]").Count);
    }

    [Fact]
    public async Task Dossier_final_ok_separates_process_completion_from_judgement_coverage()
    {
        var (cut, html) = await RenderWithDossierAsync();
        var boundary = cut.Find("[data-testid=dossier-ok-boundary]");

        Assert.Contains("最终判定 OK", html);
        Assert.Contains("工序完成度", boundary.TextContent);
        Assert.Contains("参与判定的检查范围", boundary.TextContent);
        Assert.Contains("未判定原因", boundary.TextContent);
        Assert.Contains("按已配置检查项合格", cut.Find("[data-testid=dossier-ok-boundary-text]").TextContent);
        Assert.Contains("标识字段", boundary.TextContent);
        Assert.Contains("非质量字段", boundary.TextContent);
        Assert.Contains("应判定但缺失", boundary.TextContent);
    }

    [Fact]
    public async Task Dossier_shows_route_statuses_and_judgement_change_history()
    {
        var (cut, html) = await RenderWithDossierAsync();

        var routeBlock = cut.Find("[data-testid=dossier-routes]");
        Assert.Contains("路线已确认", routeBlock.TextContent);
        Assert.Contains("已过站", routeBlock.TextContent);
        Assert.Contains("跳站", routeBlock.TextContent);
        Assert.Contains("按采集时配置修订 #7 还原", routeBlock.TextContent);
        var history = cut.Find("[data-testid=judgement-history]");
        Assert.Contains("生产判定", history.TextContent);
        Assert.Contains("返工补录", history.TextContent);
        Assert.Contains("NG → OK", history.TextContent);
        Assert.Contains("admin", history.TextContent);
        Assert.Contains("发生时间", html);
        Assert.Contains("登记时间", html);
    }

    [Fact]
    public async Task Dossier_warns_route_unconfirmed_without_fabricating_missing_stations()
    {
        RegisterService();
        var sample = SampleDossier();
        var unconfirmed = new ProductDigitalDossier
        {
            SerialNo = sample.SerialNo,
            BasicInfo = sample.BasicInfo,
            StationHistory = sample.StationHistory,
            Measurements = sample.Measurements,
            Curves = sample.Curves,
            Attachments = sample.Attachments,
            Anomalies = [],
            Alarms = sample.Alarms,
            QualityIncidents = sample.QualityIncidents,
            ReworkRecords = sample.ReworkRecords,
            MesUploads = sample.MesUploads,
            Genealogy = sample.Genealogy,
            ProcessSnapshots = sample.ProcessSnapshots,
            Equipment = sample.Equipment,
            SessionRoutes =
            [
                new ProductSessionRoute(
                    "202701", 101, "历史工艺路线无法还原，无法确认是否存在跳站/漏站", false,
                    [
                        new ProductStationRouteItem(10, "OP10", "压装工站", 10, TraceStationStatus.Visited, 1, "已过站"),
                        new ProductStationRouteItem(20, "OP20", "拧紧工站", 20, TraceStationStatus.Unconfirmed, 0, "无法确认：OP20 拧紧工站")
                    ],
                    [])
            ],
            GeneratedAt = T0.AddHours(1)
        };
        _service.Setup(s => s.GetDossierAsync("P-001", It.IsAny<CancellationToken>())).ReturnsAsync(unconfirmed);
        RenderPopoverHost();
        var cut = Context.Render<ProductTrace>();
        TypeInto(cut, "产品 SN", "P-001");
        ClickButton(cut, "查询档案");
        cut.WaitForAssertion(() => Assert.Contains("工站路线判定", cut.Markup));

        Assert.Contains("路线无法确认", cut.Find("[data-testid=dossier-routes]").TextContent);
        Assert.Contains("历史工艺路线无法还原", cut.Find("[data-testid=route-unconfirmed]").TextContent);
        Assert.Contains("无法确认", cut.Find("[data-testid=dossier-routes]").TextContent);
        Assert.DoesNotContain("漏站：", cut.Find("[data-testid=dossier-routes]").TextContent);
        Assert.DoesNotContain("跳站：", cut.Find("[data-testid=dossier-routes]").TextContent);
    }

    [Fact]
    public async Task Rework_requiring_judgement_change_confirmation_can_be_confirmed_and_submitted()
    {
        var (cut, _) = await RenderWithDossierAsync();
        var requests = new List<AddProductReworkRequest>();
        _service.Setup(s => s.AddReworkAsync(It.IsAny<AddProductReworkRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AddProductReworkRequest request, CancellationToken _) =>
            {
                requests.Add(request);
                if (!request.ConfirmJudgementChange)
                {
                    throw new ReworkJudgementChangeConfirmationRequiredException(
                        request.ProductSerialNo, Judgement.Ok, Judgement.Ng, "该返工记录为补录，登记后将把最终判定由 OK 改为 NG。");
                }

                return new ProductReworkRecord
                {
                    Id = 99,
                    ProductSerialNo = request.ProductSerialNo,
                    Kind = request.Kind,
                    StationCode = request.StationCode,
                    Reason = request.Reason,
                    Operator = request.Operator,
                    OccurredAt = request.OccurredAt,
                    RegisteredAt = DateTime.Now,
                    SessionId = request.SessionId,
                    Result = request.Result,
                    CollectMonthKey = request.CollectMonthKey,
                    CollectRecordId = request.CollectRecordId
                };
            });

        InputForLabel(cut, "返工/复测原因").Change("补录早班返工");
        ClickButton(cut, "登记返工/复测");
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find("[data-testid=rework-confirm-warning]")));
        Assert.Single(requests);
        Assert.False(requests[0].ConfirmJudgementChange);
        Assert.Contains("确认", cut.Find("[data-testid=rework-confirm-warning]").TextContent);

        ClickButton(cut, "确认并登记");
        cut.WaitForAssertion(() => Assert.Equal(2, requests.Count));
        Assert.True(requests[1].ConfirmJudgementChange);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid=rework-confirm-warning]")));
    }

    [Fact]
    public async Task Forward_trace_lists_matching_products_and_opens_dossier()
    {
        RegisterService();
        RenderPopoverHost();
        var cut = Context.Render<ProductTrace>();

        ClickButton(cut, "正向追溯（零部件 → 成品）");
        TypeInto(cut, "零部件 SN / 批次 / 物料号", "BATCH-A");
        ClickButton(cut, "开始正向追溯");
        cut.WaitForAssertion(() => Assert.Contains("正向追溯结果", cut.Markup));

        Assert.Contains("P-001", cut.Markup);
        Assert.Contains("已拆解", cut.Markup);
        ClickButton(cut, "查看档案");
        cut.WaitForAssertion(() => Assert.Contains("1. 基本生产信息", cut.Markup));
        _service.Verify(s => s.GetDossierAsync("P-001", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Rework_and_binding_actions_call_service_and_reload_dossier()
    {
        var (cut, _) = await RenderWithDossierAsync();

        InputForLabel(cut, "返工/复测原因").Change("螺纹滑牙");
        ClickButton(cut, "登记返工/复测");
        cut.WaitForAssertion(() =>
            _service.Verify(s => s.AddReworkAsync(
                It.Is<AddProductReworkRequest>(r => r.ProductSerialNo == "P-001" && r.Reason == "螺纹滑牙" && r.Operator == "admin"),
                It.IsAny<CancellationToken>()), Times.Once));

        ClickButton(cut, "绑定零部件");
        cut.WaitForAssertion(() => Assert.Contains("绑定零部件到 P-001", cut.Markup));
        InputForLabel(cut, "零部件 SN").Change("CMP-NEW");
        InputForLabel(cut, "批次号").Change("BATCH-NEW");
        InputForLabel(cut, "物料号").Change("PART-09");
        ClickButton(cut, "确认绑定");
        cut.WaitForAssertion(() =>
            _service.Verify(s => s.BindComponentAsync(
                It.Is<BindComponentRequest>(r => r.ProductSerialNo == "P-001"
                                                 && r.ComponentSerialNo == "CMP-NEW"
                                                 && r.ComponentBatchNo == "BATCH-NEW"),
                It.IsAny<CancellationToken>()), Times.Once));

        cut.WaitForAssertion(() =>
            _service.Verify(s => s.GetDossierAsync("P-001", It.IsAny<CancellationToken>()), Times.AtLeast(3)));
    }

    [Fact]
    public async Task Pdf_export_builds_report_and_downloads_with_audit()
    {
        var (cut, _) = await RenderWithDossierAsync();

        ClickButton(cut, "生成 PDF 质量报告");
        cut.WaitForAssertion(() =>
            Assert.Contains(Context.JSInterop.Invocations, i => i.Identifier == "dtDownload"));

        var download = Context.JSInterop.Invocations.Single(i => i.Identifier == "dtDownload");
        Assert.StartsWith("datatrace_product_report_P-001_", download.Arguments[0]?.ToString());
        Assert.Equal("application/pdf", download.Arguments[2]?.ToString());
        var base64 = download.Arguments[1]?.ToString() ?? "";
        var bytes = Convert.FromBase64String(base64);
        Assert.True(bytes.Length > 1000);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));

        Audit.Verify(a => a.WriteAsync(
            "admin", "Export", "ProductTrace", "P-001",
            null, It.Is<string>(v => v.StartsWith("pdf=datatrace_product_report_P-001_")),
            It.IsAny<CancellationToken>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Once);
    }

    [Fact]
    public async Task Viewer_role_cannot_see_edit_actions()
    {
        UseRole(AppRoles.Viewer);
        RegisterService();
        RenderPopoverHost();
        var cut = Context.Render<ProductTrace>();
        TypeInto(cut, "产品 SN", "P-001");
        ClickButton(cut, "查询档案");
        cut.WaitForAssertion(() => Assert.Contains("1. 基本生产信息", cut.Markup));

        Assert.DoesNotContain("登记返工/复测", cut.Markup);
        Assert.DoesNotContain("绑定零部件", cut.Markup);
        Assert.DoesNotContain("登记测试设备", cut.Markup);
    }
}
