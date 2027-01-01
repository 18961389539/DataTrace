using System.Text;
using AngleSharp.Dom;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class RecordDetailUnitTests : WebTestBase
{
    [Theory]
    [InlineData("bar", "bar")]
    [InlineData(null, "单位未知")]
    public async Task Detail_uses_the_saved_unit_for_values_limits_and_csv(string? unitSnapshot, string displayedUnit)
    {
        var store = new Mock<IRuntimeStore>();
        store.Setup(s => s.GetRecordAsync("202610", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = 42,
                SerialNo = "SN-42",
                PalletCode = "P-42",
                StationCode = "ST-42",
                TriggerTime = new DateTime(2026, 10, 12, 9, 0, 0),
                CompleteTime = new DateTime(2026, 10, 12, 9, 0, 1),
                TagValues =
                [
                    new TagValue
                    {
                        TagName = "压力",
                        UnitSnapshot = unitSnapshot,
                        NumericValue = 12.5,
                        LowerLimit = 10,
                        UpperLimit = 20,
                        WarningLowerLimit = 11,
                        WarningUpperLimit = 19
                    }
                ]
            });
        RegisterDetailServices(store);
        RenderPopoverHost();

        var cut = Context.Render<RecordDetail>(parameters => parameters
            .Add(page => page.MonthKey, "202610")
            .Add(page => page.RecordId, 42));

        Assert.Contains($"12.5 {displayedUnit}", cut.Markup);
        Assert.Contains($"10 ~ 20 {displayedUnit}", cut.Markup);
        Assert.Contains($"11 ~ 19 {displayedUnit}", cut.Markup);

        var csv = await ExportCsvAsync(cut);
        Assert.Contains("点位名称,数值,单位,判定", csv);
        Assert.Contains($"压力,12.5,{displayedUnit},正常,10,20,11,19,", csv);
    }

    [Fact]
    public async Task Detail_and_export_share_units_and_precision_for_pressure_temperature_and_displacement()
    {
        var store = new Mock<IRuntimeStore>();
        store.Setup(s => s.GetRecordAsync("202610", 43, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = 43,
                SerialNo = "SN-43",
                PalletCode = "P-43",
                StationCode = "ST040",
                TriggerTime = new DateTime(2026, 10, 12, 9, 0, 0),
                CompleteTime = new DateTime(2026, 10, 12, 9, 0, 1),
                TagValues =
                [
                    new TagValue
                    {
                        TagName = "压力", UnitSnapshot = "kN", NumericValue = 13.5766,
                        LowerLimit = 5, UpperLimit = 20
                    },
                    new TagValue
                    {
                        TagName = "工站温度", UnitSnapshot = "℃", NumericValue = 53.0106,
                        LowerLimit = 0, UpperLimit = 80
                    },
                    new TagValue
                    {
                        TagName = "位移", UnitSnapshot = "mm", NumericValue = 12.3456,
                        LowerLimit = 10, UpperLimit = 15
                    }
                ]
            });
        RegisterDetailServices(store);
        RenderPopoverHost();

        var cut = Context.Render<RecordDetail>(parameters => parameters
            .Add(page => page.MonthKey, "202610")
            .Add(page => page.RecordId, 43));

        Assert.Contains("13.577 kN", cut.Markup);
        Assert.Contains("5 ~ 20 kN", cut.Markup);
        Assert.Contains("53.011 ℃", cut.Markup);
        Assert.Contains("0 ~ 80 ℃", cut.Markup);
        Assert.Contains("12.346 mm", cut.Markup);
        Assert.Contains("10 ~ 15 mm", cut.Markup);
        Assert.DoesNotContain("13.5766", cut.Markup);
        Assert.DoesNotContain("53.0106", cut.Markup);

        var csv = await ExportCsvAsync(cut);
        Assert.Contains("压力,13.577,kN,正常,5,20,", csv);
        Assert.Contains("工站温度,53.011,℃,正常,0,80,", csv);
        Assert.Contains("位移,12.346,mm,正常,10,15,", csv);
    }

    [Fact]
    public async Task Missing_historical_unit_is_not_inferred_from_the_current_tag_configuration()
    {
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 40,
                    Code = "ST040",
                    Name = "压装",
                    Tags =
                    [
                        new TagDefinition { Id = 7, StationId = 40, Name = "压力", Unit = "kN" }
                    ]
                }
            ]
        };
        var store = new Mock<IRuntimeStore>();
        store.Setup(s => s.GetRecordAsync("202610", 44, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = 44,
                SerialNo = "SN-44",
                PalletCode = "P-44",
                StationId = 40,
                StationCode = "ST040",
                TriggerTime = new DateTime(2026, 10, 12, 9, 0, 0),
                CompleteTime = new DateTime(2026, 10, 12, 9, 0, 1),
                TagValues =
                [
                    new TagValue
                    {
                        TagId = 7,
                        TagName = "压力",
                        UnitSnapshot = null,
                        NumericValue = 13.5766,
                        LowerLimit = 5,
                        UpperLimit = 20
                    }
                ]
            });
        RegisterDetailServices(store);
        RenderPopoverHost();

        var cut = Context.Render<RecordDetail>(parameters => parameters
            .Add(page => page.MonthKey, "202610")
            .Add(page => page.RecordId, 44));

        Assert.Contains("13.577 单位未知", cut.Markup);
        Assert.Contains("5 ~ 20 单位未知", cut.Markup);
        Assert.DoesNotContain("13.577 kN", cut.Markup);
        Assert.DoesNotContain("5 ~ 20 kN", cut.Markup);

        var csv = await ExportCsvAsync(cut);
        Assert.Contains("压力,13.577,单位未知,正常,5,20,", csv);
        Assert.DoesNotContain("压力,13.577,kN,", csv);
    }

    [Fact]
    public async Task Tag_judgement_column_names_normal_unconfigured_missing_out_of_limit_and_warning()
    {
        var store = new Mock<IRuntimeStore>();
        store.Setup(s => s.GetRecordAsync("202610", 45, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = 45,
                SerialNo = "SN-45",
                PalletCode = "P-45",
                StationCode = "ST040",
                TriggerTime = new DateTime(2026, 10, 12, 9, 0, 0),
                CompleteTime = new DateTime(2026, 10, 12, 9, 0, 1),
                TagValues =
                [
                    new TagValue
                    {
                        TagName = "压力", UnitSnapshot = "kN", NumericValue = 12,
                        LowerLimit = 5, UpperLimit = 20
                    },
                    new TagValue
                    {
                        TagName = "配方号", NumericValue = 1
                    },
                    new TagValue
                    {
                        TagName = "力值", UnitSnapshot = "kN", NumericValue = null,
                        LowerLimit = 5, UpperLimit = 20
                    },
                    new TagValue
                    {
                        TagName = "峰值压力", UnitSnapshot = "kN", NumericValue = 25,
                        LowerLimit = 5, UpperLimit = 20, IsOutOfLimit = true
                    },
                    new TagValue
                    {
                        TagName = "温度", UnitSnapshot = "℃", NumericValue = 78,
                        LowerLimit = 0, UpperLimit = 80,
                        WarningLowerLimit = 10, WarningUpperLimit = 70, IsWarning = true
                    }
                ]
            });
        RegisterDetailServices(store);
        RenderPopoverHost();

        var cut = Context.Render<RecordDetail>(parameters => parameters
            .Add(page => page.MonthKey, "202610")
            .Add(page => page.RecordId, 45));

        Assert.Equal("正常", JudgementText(cut, "压力"));
        Assert.Equal("未配置判定", JudgementText(cut, "配方号"));
        Assert.Equal("无数据", JudgementText(cut, "力值"));
        Assert.Contains("超差", JudgementText(cut, "峰值压力"));
        Assert.Contains("预警", JudgementText(cut, "温度"));

        var csv = await ExportCsvAsync(cut);
        Assert.Contains("压力,12,kN,正常,5,20,", csv);
        Assert.Contains("配方号,1,单位未知,未配置判定,", csv);
        // 无读数导出为 "-"，CSV 公式防护会给非数值负号前加单引号。
        Assert.Contains("力值,'-,kN,无数据,5,20,", csv);
        Assert.Contains("峰值压力,25,kN,超差,5,20,", csv);
        Assert.Contains("温度,78,℃,预警,0,80,10,70,", csv);
    }

    [Fact]
    public void Detail_shows_product_trace_link_and_cavity_rows()
    {
        var store = new Mock<IRuntimeStore>();
        store.Setup(s => s.GetRecordAsync("202610", 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = 7,
                SerialNo = "SN-7",
                PalletCode = "P-7",
                PalletSessionId = 99,
                StationCode = "OP30",
                TriggerTime = new DateTime(2026, 10, 12, 9, 0, 0),
                CompleteTime = new DateTime(2026, 10, 12, 9, 0, 1),
                Products =
                [
                    new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok },
                    new ProductRecord { PositionIndex = 2, Occupied = true, Judgement = Judgement.Ng, NgReason = "压力超限" }
                ]
            });
        Context.Services.AddSingleton(store.Object);
        Context.Services.AddSingleton(Mock.Of<ICurveFileStore>());
        Context.Services.AddSingleton(Mock.Of<ICollectArchiveStore>());
        Context.Services.AddSingleton(Mock.Of<IQualityIncidentService>());
        RenderPopoverHost();

        var cut = Context.Render<RecordDetail>(parameters => parameters
            .Add(page => page.MonthKey, "202610")
            .Add(page => page.RecordId, 7));

        Assert.Contains("产品履历", cut.Markup);
        Assert.Contains("腔位", cut.Markup);
        Assert.Contains("压力超限", cut.Markup);
        var link = cut.FindAll("a").Single(a => a.TextContent.Contains("产品履历"));
        var href = link.GetAttribute("href") ?? "";
        Assert.Contains("view=trace", href);
        Assert.Contains("trace=SN-7", href);
        Assert.Contains("sessionId=99", href);
    }

    [Fact]
    public async Task Detail_shows_complete_acquisition_path_from_work_order_to_mes()
    {
        var store = new Mock<IRuntimeStore>();
        store.Setup(s => s.GetRecordAsync("202610", 8, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectRecord
            {
                Id = 8,
                SerialNo = "SN-8",
                PalletCode = "P-8",
                PalletSessionId = 55,
                StationId = 3,
                StationCode = "OP30",
                RecipeCode = "R-100",
                TriggerTime = new DateTime(2026, 10, 12, 9, 0, 0),
                CompleteTime = new DateTime(2026, 10, 12, 9, 0, 1),
                DurationMs = 320,
                ResultCode = ResultCodes.QualityRejected,
                Judgement = Judgement.Ng,
                TagValues =
                [
                    new TagValue { TagName = "压力", NumericValue = 25, LowerLimit = 10, UpperLimit = 20, IsOutOfLimit = true }
                ]
            });
        store.Setup(s => s.GetSessionAsync("202610", 55, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PalletSession
            {
                Id = 55,
                SerialNo = "SN-8",
                PalletCode = "P-8",
                StartTime = new DateTime(2026, 10, 12, 8, 59, 0),
                EndTime = new DateTime(2026, 10, 12, 9, 1, 0),
                Status = SessionStatus.Closed,
                Judgement = Judgement.Ng
            });
        Config.Snapshot = new AppConfigurationSnapshot
        {
            Stations =
            [
                new Station
                {
                    Id = 3, Code = "OP30", Name = "压装", Sequence = 2, Enabled = true,
                    PlcConnectionId = 7, TriggerAddress = "D100"
                }
            ],
            PlcConnections =
            [
                new PlcConnection
                {
                    Id = 7, Name = "PLC-主站", Brand = PlcBrand.ModbusTcp,
                    Host = "192.168.1.10", Port = 502, TimeoutMs = 2000, Enabled = true
                }
            ],
            Recipes = [new Recipe { Id = 1, Code = "R-100", Name = "型号A" }]
        };
        Config.WorkOrders.Add(new WorkOrder
        {
            Id = 1,
            Code = "WO-001",
            Model = "型号A",
            Status = WorkOrderStatus.InProgress,
            StartDate = new DateTime(2026, 10, 1),
            EndDate = new DateTime(2026, 10, 31)
        });
        Config.MesOutbox[("202610", 55)] = new MesSessionOutbox
        {
            Status = MesOutboxStatus.Sent,
            AttemptCount = 1,
            LastAttemptAt = new DateTime(2026, 10, 12, 9, 1, 5)
        };
        AlarmBoard.Replace(new LineAlarmSnapshot(
        [
            new LineAlarm("ng:3", LineAlarmKind.ConsecutiveNg, "工站 OP30 连续不合格")
        ]));
        Context.Services.AddSingleton(store.Object);
        Context.Services.AddSingleton(Mock.Of<ICurveFileStore>());
        Context.Services.AddSingleton(Mock.Of<ICollectArchiveStore>());
        Context.Services.AddSingleton(Mock.Of<IQualityIncidentService>());
        RenderPopoverHost();

        var cut = Context.Render<RecordDetail>(parameters => parameters
            .Add(page => page.MonthKey, "202610")
            .Add(page => page.RecordId, 8));

        var path = cut.Find(".dt-record-path").TextContent;
        Assert.Contains("工单", path);
        Assert.Contains("托盘", path);
        Assert.Contains("工站", path);
        Assert.Contains("PLC", path);
        Assert.Contains("配方", path);
        Assert.Contains("采集值", path);
        Assert.Contains("判定规则", path);
        Assert.Contains("报警", path);
        Assert.Contains("MES 状态", path);
        Assert.Contains("WO-001", path);
        Assert.Contains("会话 #55", path);
        Assert.Contains("OP30 压装", path);
        Assert.Contains("PLC-主站", path);
        Assert.Contains("192.168.1.10:502", path);
        Assert.Contains("型号A", path);
        Assert.Contains("1 项点位", path);
        Assert.Contains("工站 OP30 连续不合格", path);
        Assert.Contains("已推送", path);
    }

    private void RegisterDetailServices(Mock<IRuntimeStore> store)
    {
        Context.Services.AddSingleton(store.Object);
        Context.Services.AddSingleton(Mock.Of<ICurveFileStore>());
        Context.Services.AddSingleton(Mock.Of<ICollectArchiveStore>());
        Context.Services.AddSingleton(Mock.Of<IQualityIncidentService>());
    }

    private async Task<string> ExportCsvAsync(IRenderedComponent<RecordDetail> cut)
    {
        await cut.InvokeAsync(() => cut.FindAll("button")
            .Single(button => button.TextContent.Contains("导出本记录"))
            .Click());

        var download = Assert.Single(Context.JSInterop.Invocations["dtDownload"]);
        return Encoding.UTF8.GetString(Convert.FromBase64String((string)download.Arguments[1]!))
            .TrimStart('\uFEFF');
    }

    private static string JudgementText(IRenderedComponent<RecordDetail> cut, string tagName)
    {
        var cell = cut.FindAll("[data-label='判定']")
            .Single(item => item.ParentElement?.QuerySelector("[data-label='点位']")?.TextContent.Trim() == tagName);
        return cell.TextContent.Trim();
    }
}
