using DataTrace.Application.Quality;
using DataTrace.Application.Reporting;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class ShiftHandoverContentGeneratorTests : IDisposable
{
    private static readonly DateTime ShiftStart = new(2026, 12, 22, 8, 0, 0, DateTimeKind.Local);
    private static readonly DateTime ShiftEnd = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Local);
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"dt-handover-generator-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch
            {
                // 临时文件清理失败不影响测试结论。
            }
        }
    }

    [Fact]
    public async Task Generator_builds_shift_metrics_example_focus_anomalies_and_handover_items()
    {
        var factory = await SeedAsync();
        var now = ShiftEnd.AddMinutes(5);
        var reports = new Mock<IReportService>();
        reports.Setup(item => item.GetPieceYieldAsync(ShiftStart, ShiftEnd, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PieceYieldReport
            {
                ByShift =
                [
                    new DailyThroughput
                    {
                        Day = ShiftStart, ShiftEnd = ShiftEnd, ShiftLabel = "12-22 08:00–20:00",
                        Ok = 1142, Ng = 26, None = 3
                    }
                ]
            });

        var trends = new Mock<ITrendPredictionService>();
        TrendPredictionRequest? trendRequest = null;
        trends.Setup(item => item.AnalyzeAsync(It.IsAny<TrendPredictionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<TrendPredictionRequest, CancellationToken>((request, _) => trendRequest = request)
            .ReturnsAsync(BuildTrendReport());
        var defects = new Mock<IDefectCauseAnalysisService>();
        DefectCauseAnalysisRequest? defectRequest = null;
        defects.Setup(item => item.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DefectCauseAnalysisRequest, CancellationToken>((request, _) => defectRequest = request)
            .ReturnsAsync(BuildDefectReport());
        var generator = new ShiftHandoverContentGenerator(reports.Object, defects.Object, trends.Object, factory);

        var content = await generator.GenerateAsync(ShiftStart, ShiftEnd, now);

        Assert.Equal(1200, content.Metrics.PlannedQuantity);
        Assert.Equal(1168, content.Metrics.ActualQuantity);
        Assert.Equal(1142, content.Metrics.GoodQuantity);
        Assert.Equal(26, content.Metrics.DefectQuantity);
        Assert.Equal(1142d / 1168, content.Metrics.PassRate, 6);
        Assert.Equal(2, content.Metrics.UnresolvedAlarmCount);
        Assert.Equal(5, content.Metrics.PendingMesCount);

        Assert.Equal(
            [ShiftHandoverAnomalyKind.Alarm, ShiftHandoverAnomalyKind.DefectCause, ShiftHandoverAnomalyKind.Trend, ShiftHandoverAnomalyKind.QualityIncident, ShiftHandoverAnomalyKind.Mes],
            content.Anomalies.Select(item => item.Kind).ToArray());

        var alarm = content.Anomalies.Single(item => item.Kind == ShiftHandoverAnomalyKind.Alarm);
        Assert.Equal("ST020 通信超时（12 次）", alarm.Title);
        Assert.Contains("12 次", alarm.Detail);
        Assert.Contains("压装一工位", alarm.Detail);
        Assert.Equal("/alarms", alarm.LinkUrl);

        var trend = content.Anomalies.Single(item => item.Kind == ShiftHandoverAnomalyKind.Trend);
        Assert.Equal("ST030 压装压力均值持续上升", trend.Title);
        Assert.Contains("预计约 3.4 小时后接近规格上限 20 kN", trend.Detail);
        Assert.Equal("/quality/trend-prediction", trend.LinkUrl);

        var defect = content.Anomalies.Single(item => item.Kind == ShiftHandoverAnomalyKind.DefectCause);
        Assert.Equal("零部件批次 B024 不良率偏高", defect.Title);
        Assert.Contains("12.50%", defect.Detail);
        Assert.Contains("10/80", defect.Detail);
        Assert.Contains("1.67%", defect.Detail);
        Assert.Contains("12/720", defect.Detail);
        Assert.Equal("/query/202612/1001", defect.LinkUrl);
        Assert.Equal("查看原始不良记录", defect.LinkLabel);

        var incident = content.Anomalies.Single(item => item.Kind == ShiftHandoverAnomalyKind.QualityIncident);
        Assert.Equal("质量异常单 QI-2026-001 待关闭", incident.Title);
        Assert.Contains("待处理", incident.Detail);
        Assert.Contains("张三", incident.Detail);
        Assert.Equal("/quality/incidents/7", incident.LinkUrl);

        var mes = content.Anomalies.Single(item => item.Kind == ShiftHandoverAnomalyKind.Mes);
        Assert.Equal("待上传 MES 5 条", mes.Title);
        Assert.Equal("/mes-reconciliation", mes.LinkUrl);

        var itemTexts = content.AutoItems.Select(item => item.Text).ToList();
        Assert.Contains(itemTexts, text => text.Contains("检查 ST020 网络连接", StringComparison.Ordinal));
        Assert.Contains(itemTexts, text => text.Contains("ST030 压装压力 趋势核查", StringComparison.Ordinal) && text.Contains("工装磨损", StringComparison.Ordinal));
        Assert.Contains(itemTexts, text => text.Contains("跟踪 B024 批次质量异常单", StringComparison.Ordinal));
        Assert.Contains(itemTexts, text => text.Contains("跟踪质量异常单 QI-2026-001 关闭", StringComparison.Ordinal));
        Assert.Contains(itemTexts, text => text.Contains("跟踪 MES 待上传消息（5 条）", StringComparison.Ordinal));
        Assert.DoesNotContain(itemTexts, text => text.Contains("已恢复", StringComparison.Ordinal));
        Assert.Contains(content.AutoItems, item => item.LinkUrl == "/query/202612/1001");

        Assert.Contains("2026-12-22 白班", content.AutoSummary);
        Assert.Contains("计划产量 1,200", content.AutoSummary);
        Assert.Contains("实际产量 1,168", content.AutoSummary);
        Assert.Contains("合格数量 1,142", content.AutoSummary);
        Assert.Contains("不良数量 26", content.AutoSummary);
        Assert.Contains("合格率 97.77%", content.AutoSummary);
        Assert.Contains("未解除报警 2", content.AutoSummary);
        Assert.Contains("待上传 MES 5", content.AutoSummary);
        Assert.Contains("重点异常 5 项", content.AutoSummary);

        Assert.NotNull(trendRequest);
        Assert.Equal(ShiftStart, trendRequest!.From);
        Assert.Equal(ShiftEnd, trendRequest.To);
        Assert.Equal(60, trendRequest.BucketMinutes);
        Assert.NotNull(defectRequest);
        Assert.Equal(ShiftStart, defectRequest!.From);
        Assert.Equal(ShiftEnd, defectRequest.To);
        Assert.False(defectRequest.IncludePriorPeriod);
        reports.Verify(item => item.GetPieceYieldAsync(ShiftStart, ShiftEnd, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Generator_keeps_report_available_when_trend_or_defect_analysis_fails()
    {
        var factory = await SeedAsync();
        var now = ShiftEnd.AddMinutes(5);
        var reports = new Mock<IReportService>();
        reports.Setup(item => item.GetPieceYieldAsync(ShiftStart, ShiftEnd, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PieceYieldReport
            {
                ByShift = [new DailyThroughput { Day = ShiftStart, ShiftEnd = ShiftEnd, Ok = 10, Ng = 1 }]
            });
        var trends = new Mock<ITrendPredictionService>();
        trends.Setup(item => item.AnalyzeAsync(It.IsAny<TrendPredictionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("trend unavailable"));
        var defects = new Mock<IDefectCauseAnalysisService>();
        defects.Setup(item => item.AnalyzeAsync(It.IsAny<DefectCauseAnalysisRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("defect unavailable"));
        var generator = new ShiftHandoverContentGenerator(reports.Object, defects.Object, trends.Object, factory);

        var content = await generator.GenerateAsync(ShiftStart, ShiftEnd, now);

        Assert.Equal(11, content.Metrics.ActualQuantity);
        Assert.Equal(10, content.Metrics.GoodQuantity);
        Assert.Equal(1, content.Metrics.DefectQuantity);
        Assert.Contains("趋势预测分析暂不可用", content.AutoSummary);
        Assert.Contains("不良原因分析暂不可用", content.AutoSummary);
        Assert.DoesNotContain("trend unavailable", content.AutoSummary);
        Assert.DoesNotContain("defect unavailable", content.AutoSummary);
        Assert.Contains(content.Anomalies, item => item.Kind == ShiftHandoverAnomalyKind.Alarm);
        Assert.Contains(content.Anomalies, item => item.Kind == ShiftHandoverAnomalyKind.QualityIncident);
    }

    private async Task<TestFactory> SeedAsync()
    {
        var factory = new TestFactory(_path);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.PlcConnections.Add(new PlcConnection { Id = 1, Name = "PLC1", Host = "127.0.0.1", Port = 6000, Enabled = true });
        db.Stations.AddRange(
            new Station { Id = 20, PlcConnectionId = 1, Code = "ST020", Name = "压装一工位", Sequence = 1, Enabled = true },
            new Station { Id = 30, PlcConnectionId = 1, Code = "ST030", Name = "压装二工位", Sequence = 2, Enabled = true });
        db.WorkOrders.AddRange(
            new WorkOrder
            {
                Code = "WO-1",
                PlannedQuantity = 1200,
                Status = WorkOrderStatus.InProgress,
                StartDate = ShiftStart.Date,
                EndDate = ShiftStart.Date
            },
            new WorkOrder
            {
                Code = "WO-CANCELLED",
                PlannedQuantity = 999,
                Status = WorkOrderStatus.Cancelled,
                StartDate = ShiftStart.Date,
                EndDate = ShiftStart.Date
            },
            new WorkOrder
            {
                Code = "WO-OTHER-DAY",
                PlannedQuantity = 800,
                Status = WorkOrderStatus.InProgress,
                StartDate = ShiftStart.Date.AddDays(2),
                EndDate = ShiftStart.Date.AddDays(2)
            });
        db.AlarmIncidents.AddRange(
            new AlarmIncident
            {
                Key = "comm:20",
                StationId = 20,
                Message = "通信超时",
                OccurrenceCount = 11,
                Severity = AlarmSeverity.High,
                Status = AlarmIncidentState.Raised,
                RaisedAt = ShiftStart.AddHours(2)
            },
            new AlarmIncident
            {
                Key = "comm:20",
                StationId = 20,
                Message = "通信超时",
                OccurrenceCount = 1,
                Severity = AlarmSeverity.High,
                Status = AlarmIncidentState.Raised,
                RaisedAt = ShiftStart.AddHours(5)
            },
            new AlarmIncident
            {
                Key = "cleared:20",
                StationId = 20,
                Message = "已恢复报警",
                OccurrenceCount = 1,
                Severity = AlarmSeverity.Info,
                Status = AlarmIncidentState.Recovered,
                RaisedAt = ShiftStart.AddHours(-2),
                ClearedAt = ShiftStart.AddMinutes(-50),
                ClosedAt = ShiftStart.AddMinutes(-30)
            });
        db.MesOutbox.AddRange(
            Outbox(MesOutboxStatus.Pending), Outbox(MesOutboxStatus.Pending), Outbox(MesOutboxStatus.Sending),
            Outbox(MesOutboxStatus.RetryWaiting), Outbox(MesOutboxStatus.DeadLetter),
            Outbox(MesOutboxStatus.Sent), Outbox(MesOutboxStatus.ManuallyResolved));
        db.QualityIncidents.AddRange(
            new QualityIncident
            {
                Id = 7,
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-2026-001",
                Title = "批次来料异常",
                Description = "待处理",
                Severity = QualityIncidentSeverity.High,
                Status = QualityIncidentStatus.Open,
                StationCode = "ST030",
                RecipeCode = "A01",
                Owner = "张三",
                CreatedAt = ShiftStart.AddHours(1),
                UpdatedAt = ShiftStart.AddHours(4)
            },
            new QualityIncident
            {
                Id = 8,
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-2026-OLD",
                Title = "已关闭异常",
                Description = "已关闭",
                Severity = QualityIncidentSeverity.High,
                Status = QualityIncidentStatus.Closed,
                StationCode = "ST030",
                RecipeCode = "A01",
                Owner = "李四",
                CreatedAt = ShiftStart.AddDays(-1),
                UpdatedAt = ShiftStart.AddHours(1),
                ClosedAt = ShiftStart.AddHours(1)
            });
        await db.SaveChangesAsync();
        return factory;
    }

    private static MesOutboxItem Outbox(MesOutboxStatus status)
        => new()
        {
            MonthKey = "202612",
            PalletSessionId = 1,
            SerialNo = "SN-001",
            PalletCode = "P-001",
            CreatedAt = ShiftStart.AddHours(1),
            Status = status
        };

    private static TrendPredictionReport BuildTrendReport()
    {
        var result = TrendPredictionEngine.Analyze(new TrendPredictionInput
        {
            TagId = 31,
            TagName = "压装压力",
            StationId = 30,
            StationCode = "ST030",
            StationName = "压装二工位",
            Unit = "kN",
            Buckets = new[] { 15.2, 15.8, 16.4, 17.1, 17.8 }
                .Select((value, index) => new TrendBucket(ShiftStart.AddHours(index), value, 30, 0, 20)).ToList()
        });
        Assert.Equal(TrendAlertLevel.Warning, result.AlertLevel);
        return new TrendPredictionReport
        {
            GeneratedAt = ShiftEnd,
            From = ShiftStart,
            To = ShiftEnd,
            BucketMinutes = 60,
            ScannedTagCount = 1,
            TagsWithDataCount = 1,
            Tags = [result],
            Summary = "发现 1 个预警点位"
        };
    }

    private static DefectCauseAnalysisReport BuildDefectReport()
        => new()
        {
            GeneratedAt = ShiftEnd,
            From = ShiftStart,
            To = ShiftEnd,
            SampleSize = 800,
            DefectCount = 22,
            DefectRate = 22d / 800,
            Summary = "零部件批次 B024 不良率偏高",
            Findings =
            [
                new DefectFinding
                {
                    Id = "ComponentBatch:batch:B024",
                    Dimension = DefectAnalysisDimension.ComponentBatch,
                    DimensionName = "零部件批次",
                    GroupValue = "batch:B024",
                    GroupLabel = "B024",
                    SampleSize = 80,
                    DefectCount = 10,
                    CurrentRate = 0.125,
                    ControlSampleSize = 720,
                    ControlDefectCount = 12,
                    ControlRate = 12d / 720,
                    AbsoluteDelta = 0.125 - 12d / 720,
                    RateRatio = 7.5,
                    ZScore = 5.2,
                    Priority = DefectRiskPriority.High,
                    PriorityRationale = "显著高于同期其余样本",
                    SuggestedAction = "核对批次 B024 来料",
                    RawRecords =
                    [
                        new DefectRawRecordLink("202612", 1001, "SN-001", "ST030", ShiftStart.AddHours(1), Judgement.Ng)
                    ]
                }
            ]
        };

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }
}
