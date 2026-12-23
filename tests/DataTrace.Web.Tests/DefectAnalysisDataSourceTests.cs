using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class DefectAnalysisDataSourceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"dt-defect-source-{Guid.NewGuid():N}.db");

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
    public async Task Data_source_reads_config_facts_and_service_produces_batch_finding_with_verified_root_cause()
    {
        var start = new DateTime(2027, 1, 10, 8, 0, 0, DateTimeKind.Local);
        IDbContextFactory<ConfigDbContext> factory = new TestFactory(_path);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.PlcConnections.Add(new PlcConnection { Id = 1, Name = "PLC1", Host = "127.0.0.1", Port = 6000, Enabled = true });
            db.Stations.Add(new Station
            {
                Id = 30,
                PlcConnectionId = 1,
                Code = "ST030",
                Name = "压装工站",
                Sequence = 1,
                Enabled = true
            });
            db.TestEquipments.Add(new TestEquipment
            {
                Id = 1,
                Code = "EQ-01",
                Name = "压装设备",
                StationCode = "ST030",
                CalibrationDate = new DateTime(2026, 1, 1),
                NextCalibrationDueAt = new DateTime(2026, 12, 31),
                Enabled = true
            });
            for (var index = 0; index < 80; index++)
            {
                db.ProductGenealogyBindings.Add(new ProductGenealogyBinding
                {
                    ProductSerialNo = $"P-{index + 1:000}",
                    ComponentBatchNo = "B024",
                    IsActive = true
                });
            }

            db.AlarmIncidents.Add(new AlarmIncident
            {
                Id = 11,
                Key = "ng:30",
                StationId = 30,
                Message = "连续不合格",
                RaisedAt = start.AddMinutes(-1),
                ClearedAt = start.AddMinutes(1)
            });
            db.QualityIncidents.Add(new QualityIncident
            {
                Id = 7,
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-2027-001",
                Title = "压装压力异常",
                Description = "已关闭并验证",
                Severity = QualityIncidentSeverity.High,
                Status = QualityIncidentStatus.Closed,
                StationCode = "ST030",
                RecipeCode = "A01",
                CreatedAt = start.AddHours(1),
                UpdatedAt = start.AddHours(3),
                ClosedAt = start.AddHours(3),
                RootCauseCategory = "设备故障",
                RootCauseAnalysis = "压力传感器零点漂移，已更换并验证",
                VerificationResult = "连续 3 批验证合格"
            });
            db.QualityIncidents.Add(new QualityIncident
            {
                Id = 8,
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-2027-OPEN",
                Title = "尚未关闭的异常",
                Description = "未验证",
                Severity = QualityIncidentSeverity.Medium,
                Status = QualityIncidentStatus.Open,
                StationCode = "ST030",
                RecipeCode = "A01",
                CreatedAt = start.AddHours(1),
                UpdatedAt = start.AddHours(2),
                RootCauseCategory = "待确认"
            });
            await db.SaveChangesAsync();
        }

        var rows = new List<ConfigurationBacktestRecordRow>();
        for (var index = 0; index < 800; index++)
        {
            var isBatch = index < 80;
            var isDefect = isBatch ? index < 10 : index >= 80 && index < 92;
            var record = new CollectRecord
            {
                Id = index + 1,
                PalletSessionId = 1000 + index,
                SerialNo = $"P-{index + 1:000}",
                StationId = 30,
                StationCode = "ST030",
                RecipeCode = "A01",
                TriggerTime = start.AddSeconds(index),
                CompleteTime = start.AddSeconds(index + 1),
                ResultCode = ResultCodes.Success,
                Judgement = isDefect ? Judgement.Ng : Judgement.Ok,
                ShiftCode = "20270110-0800",
                ConfigurationRevisionId = 7,
                WorkOrderCodeSnapshot = "WO-001"
            };
            rows.Add(new ConfigurationBacktestRecordRow("202701", record));
        }

        ConfigurationBacktestQuery? capturedQuery = null;
        var analytics = new Mock<IRuntimeAnalytics>();
        analytics.Setup(item => item.QueryForConfigBacktestAsync(
                It.IsAny<ConfigurationBacktestQuery>(), It.IsAny<CancellationToken>()))
            .Callback<ConfigurationBacktestQuery, CancellationToken>((query, _) => capturedQuery = query)
            .ReturnsAsync(rows);
        var service = new DefectCauseAnalysisService(
            new DefectAnalysisDataSource(analytics.Object, factory),
            new DefectCauseAnalysisOptions());

        var report = await service.AnalyzeAsync(new DefectCauseAnalysisRequest
        {
            From = start,
            To = start.AddHours(2),
            IncludePriorPeriod = false,
            StationCode = "ST030",
            RecipeCode = "A01"
        });

        Assert.NotNull(capturedQuery);
        Assert.Equal("ST030", capturedQuery!.StationCode);
        Assert.Equal("A01", capturedQuery.RecipeCode);
        Assert.Equal(30001, capturedQuery.MaxRecords);
        Assert.Equal(start, capturedQuery.From);
        Assert.Equal(800, report.SampleSize);
        Assert.Equal(22, report.DefectCount);

        var batch = Assert.Single(report.Findings, item => item.Dimension == DefectAnalysisDimension.ComponentBatch && item.GroupLabel == "B024");
        Assert.Equal(DefectRiskPriority.High, batch.Priority);
        Assert.Equal(80, batch.SampleSize);
        Assert.Equal(10, batch.DefectCount);
        Assert.Equal(720, batch.ControlSampleSize);
        Assert.Equal(12, batch.ControlDefectCount);
        Assert.NotEmpty(batch.RawRecords);
        Assert.All(batch.RawRecords, link => Assert.StartsWith("/query/202701/", link.Url));

        // 该模拟范围全部记录都属于同一台测试设备、同一校准状态：覆盖情况必须明确提示“无对照”，不能硬凑线索。
        var equipmentCoverage = report.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.TestEquipment);
        Assert.Equal("无对照", equipmentCoverage.Status);
        Assert.Equal(800, equipmentCoverage.SampleCount);
        Assert.Equal(1, equipmentCoverage.GroupCount);
        var calibrationCoverage = report.DimensionCoverage.Single(item => item.Dimension == DefectAnalysisDimension.CalibrationStatus);
        Assert.Equal("无对照", calibrationCoverage.Status);
        Assert.Equal(800, calibrationCoverage.SampleCount);
        Assert.Equal(1, calibrationCoverage.GroupCount);

        var alarm = Assert.Single(report.Findings, item => item.Dimension == DefectAnalysisDimension.Alarm);
        Assert.Contains("连续不合格", alarm.GroupLabel);
        Assert.Equal(DefectRiskPriority.High, alarm.Priority);
        Assert.Equal(361, alarm.SampleSize);
        Assert.Equal(22, alarm.DefectCount);

        var verified = Assert.Single(report.VerifiedRootCauses);
        Assert.Equal("QI-2027-001", verified.IncidentNumber);
        Assert.Equal("设备故障", verified.RootCauseCategory);
        Assert.DoesNotContain(report.VerifiedRootCauses, item => item.IncidentNumber == "QI-2027-OPEN");
        Assert.Contains("已验证根因", report.Summary);
        Assert.Contains("零部件批次 B024", report.Summary);
    }

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }
}
