using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>
/// 产品追溯模块测试：跳站/漏站/重复过站检测、首末次合格与返工原因、校准状态，
/// 以及一物一码数字档案聚合、正反向追溯、零部件绑定拆解重绑、设备校准与迁移模型同步。
/// </summary>
public sealed class ProductTraceabilityTests : IDisposable
{
    private readonly List<string> _dbFiles = [];

    private static readonly DateTime T0 = new(2027, 1, 5, 10, 0, 0, DateTimeKind.Local);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _dbFiles)
        {
            TryDelete(file);
            TryDelete(file + "-wal");
            TryDelete(file + "-shm");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论。
        }
    }

    private string NewDbPath()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-product-trace-{Guid.NewGuid():N}.db");
        _dbFiles.Add(path);
        return path;
    }

    private static IDbContextFactory<ConfigDbContext> Factory(string path)
        => new TestFactory(path);

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }

    private async Task<(IDbContextFactory<ConfigDbContext> Factory, string Path)> CreateConfigDbAsync()
    {
        var path = NewDbPath();
        var factory = Factory(path);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        return (factory, path);
    }

    private static async Task SeedStationsAsync(IDbContextFactory<ConfigDbContext> factory, string recipeCode = "R-A")
    {
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.PlcConnections.AnyAsync())
        {
            db.PlcConnections.Add(new PlcConnection
            {
                Id = 1,
                Name = "一号线主 PLC",
                Host = "127.0.0.1",
                Port = 6000,
                Enabled = true
            });
        }

        if (!await db.Recipes.AnyAsync(x => x.Code == recipeCode))
        {
            db.Recipes.Add(new Recipe { Code = recipeCode, Name = "A100 电机控制器", Model = "A100" });
        }

        foreach (var (id, code, name, sequence) in new[]
                 {
                     (10, "OP10", "压装工站", 10),
                     (20, "OP20", "拧紧工站", 20),
                     (30, "OP30", "测试工站", 30),
                     (40, "OP40", "包装工站", 40)
                 })
        {
            if (!await db.Stations.AnyAsync(x => x.Id == id))
            {
                db.Stations.Add(new Station
                {
                    Id = id,
                    PlcConnectionId = 1,
                    Code = code,
                    Name = name,
                    Sequence = sequence,
                    Enabled = true
                });
            }
        }

        await db.SaveChangesAsync();
    }

    private static CollectSessionTrace BuildTrace(string serialNo = "P-001")
    {
        var session = new PalletSession
        {
            Id = 101,
            SerialNo = serialNo,
            PalletCode = "PLT-01",
            StartTime = T0,
            EndTime = T0.AddMinutes(4),
            Status = SessionStatus.Closed,
            Judgement = Judgement.Ng,
            RecipeSnapshot = """{"Model":"A100","Limits":{"压力":12}}""",
            RouteSnapshot = TraceRouteSnapshotJson.Serialize(
            [
                new TraceRouteStation(10, "OP10", "压装工站", 10),
                new TraceRouteStation(20, "OP20", "拧紧工站", 20),
                new TraceRouteStation(30, "OP30", "测试工站", 30),
                new TraceRouteStation(40, "OP40", "包装工站", 40)
            ])
        };

        var record10 = new CollectRecord
        {
            Id = 1001,
            PalletSessionId = 101,
            SerialNo = serialNo,
            PalletCode = "PLT-01",
            StationId = 10,
            StationCode = "OP10",
            TriggerTime = T0,
            CompleteTime = T0.AddSeconds(2),
            DurationMs = 2000,
            ResultCode = ResultCodes.QualityRejected,
            Judgement = Judgement.Ng,
            ErrorMessage = "压力超限",
            RecipeCode = "R-A",
            ConfigurationRevisionId = 7,
            WorkOrderCodeSnapshot = "WO-2027-001",
            WorkOrderModelSnapshot = "A100",
            ArchivePath = "archives/202701/1001.jpg",
            ArchiveFileSize = 2048,
            TagValues =
            [
                new TagValue
                {
                    Id = 1,
                    CollectRecordId = 1001,
                    TagId = 11,
                    TagName = "压力",
                    UnitSnapshot = "kN",
                    PositionIndex = 1,
                    NumericValue = 12.5,
                    LowerLimit = 8,
                    UpperLimit = 12,
                    IsOutOfLimit = true,
                    VerdictSnapshot = "NG",
                    LimitSource = "型号覆盖",
                    RuleVersion = "r2",
                    Quality = DataQuality.Normal
                }
            ],
            Curves =
            [
                new CurveRecord
                {
                    Id = 201,
                    CollectRecordId = 1001,
                    CurveDefinitionId = 1,
                    CurveCode = "PRESS",
                    CurveName = "压力位移曲线",
                    PositionIndex = 1,
                    PointCount = 120,
                    RelativePath = "curves/202701/201.dtcurve",
                    FileSize = 4096,
                    Features =
                    [
                        new CurveFeature
                        {
                            Id = 1,
                            CurveRecordId = 201,
                            SeriesName = "压力",
                            Role = SeriesRole.Y,
                            PointCount = 120,
                            Peak = 12.4,
                            Mean = 6.2,
                            StdDev = 1.1
                        }
                    ]
                }
            ]
        };

        var record30 = new CollectRecord
        {
            Id = 1002,
            PalletSessionId = 101,
            SerialNo = serialNo,
            PalletCode = "PLT-01",
            StationId = 30,
            StationCode = "OP30",
            TriggerTime = T0.AddMinutes(2),
            CompleteTime = T0.AddMinutes(2).AddSeconds(1),
            DurationMs = 1000,
            ResultCode = ResultCodes.Success,
            Judgement = Judgement.Ok,
            RecipeCode = "R-A"
        };

        var duplicate30 = new CollectRecord
        {
            Id = 1003,
            PalletSessionId = 101,
            SerialNo = serialNo,
            PalletCode = "PLT-01",
            StationId = 30,
            StationCode = "OP30",
            TriggerTime = T0.AddMinutes(2).AddSeconds(30),
            CompleteTime = T0.AddMinutes(2).AddSeconds(31),
            DurationMs = 1000,
            ResultCode = ResultCodes.Success,
            Judgement = Judgement.Ok,
            RecipeCode = "R-A"
        };

        return new CollectSessionTrace
        {
            MonthKey = "202701",
            SessionId = 101,
            Session = session,
            Records = [record10, record30, duplicate30]
        };
    }

    // ---------- 纯规则 ----------

    [Fact]
    public void Anomaly_detector_reports_skipped_missing_and_duplicate_stations()
    {
        var route = new List<TraceRouteStation>
        {
            new(10, "OP10", "压装工站", 10),
            new(20, "OP20", "拧紧工站", 20),
            new(30, "OP30", "测试工站", 30),
            new(40, "OP40", "包装工站", 40)
        };
        var records = new[]
        {
            new CollectRecord { Id = 1, StationId = 10, StationCode = "OP10", TriggerTime = T0 },
            new CollectRecord { Id = 2, StationId = 30, StationCode = "OP30", TriggerTime = T0.AddMinutes(1) },
            new CollectRecord { Id = 3, StationId = 30, StationCode = "OP30", TriggerTime = T0.AddMinutes(2) }
        };

        var anomalies = ProductTraceAnalyzer.DetectStationAnomalies(records, route, "202701", 101);

        Assert.Contains(anomalies, a => a.Kind == TraceAnomalyKind.SkippedStation && a.StationCode == "OP20");
        Assert.Contains(anomalies, a => a.Kind == TraceAnomalyKind.MissingStation && a.StationCode == "OP40");
        Assert.Contains(anomalies, a => a.Kind == TraceAnomalyKind.DuplicateStation && a.StationCode == "OP30");
        Assert.DoesNotContain(anomalies, a => a.StationCode == "OP10");
    }

    [Fact]
    public void Judgement_summary_tracks_first_pass_final_pass_and_rework_reasons()
    {
        var trace = BuildTrace();
        var rework = new[]
        {
            new ProductReworkRecord
            {
                Id = 1,
                ProductSerialNo = "P-001",
                Kind = ProductReworkKind.Rework,
                Reason = "压装尺寸超差",
                OccurredAt = T0.AddMinutes(10),
                Result = ProductReworkResult.Pending
            },
            new ProductReworkRecord
            {
                Id = 2,
                ProductSerialNo = "P-001",
                Kind = ProductReworkKind.Rework,
                Reason = "压装尺寸超差",
                OccurredAt = T0.AddMinutes(20),
                Result = ProductReworkResult.Ok
            },
            new ProductReworkRecord
            {
                Id = 3,
                ProductSerialNo = "P-001",
                Kind = ProductReworkKind.Retest,
                Reason = "复测压力",
                OccurredAt = T0.AddMinutes(25),
                Result = ProductReworkResult.Ok
            }
        };

        var summary = ProductTraceAnalyzer.SummarizeJudgement([trace], rework);

        Assert.Equal(Judgement.Ng, summary.FirstPass);
        Assert.Equal(Judgement.Ok, summary.Final);
        Assert.Equal(2, summary.ReworkCount);
        Assert.Equal(1, summary.RetestCount);
        Assert.Equal(["压装尺寸超差"], summary.ReworkReasons);
        Assert.Contains("最终判定 OK", summary.Explanation);

        var pending = ProductTraceAnalyzer.SummarizeJudgement(
            [trace],
            [
                new ProductReworkRecord
                {
                    Kind = ProductReworkKind.Rework,
                    Reason = "重新压装",
                    OccurredAt = T0.AddMinutes(30),
                    Result = ProductReworkResult.Pending
                }
            ]);
        Assert.Equal(Judgement.Ng, pending.FirstPass);
        Assert.Equal(Judgement.None, pending.Final);
        Assert.Equal(1, pending.ReworkCount);
    }

    [Fact]
    public void Calibration_status_covers_not_calibrated_expiring_valid_and_expired()
    {
        var asOf = new DateTime(2027, 1, 15);
        var notCalibrated = new TestEquipment { Code = "EQ-0" };
        var expiring = new TestEquipment
        {
            Code = "EQ-1",
            CalibrationDate = asOf.AddMonths(-11),
            NextCalibrationDueAt = asOf.AddDays(10)
        };
        var valid = new TestEquipment
        {
            Code = "EQ-2",
            CalibrationDate = asOf.AddDays(-5),
            NextCalibrationDueAt = asOf.AddDays(120)
        };
        var expired = new TestEquipment
        {
            Code = "EQ-3",
            CalibrationDate = asOf.AddYears(-2),
            NextCalibrationDueAt = asOf.AddDays(-3)
        };

        Assert.Equal(EquipmentCalibrationStatus.NotCalibrated,
            ProductTraceAnalyzer.EvaluateCalibration(notCalibrated, asOf).Status);
        var expiringResult = ProductTraceAnalyzer.EvaluateCalibration(expiring, asOf);
        Assert.Equal(EquipmentCalibrationStatus.ExpiringSoon, expiringResult.Status);
        Assert.Equal(10, expiringResult.DaysUntilDue);
        Assert.Equal(EquipmentCalibrationStatus.Valid,
            ProductTraceAnalyzer.EvaluateCalibration(valid, asOf).Status);
        var expiredResult = ProductTraceAnalyzer.EvaluateCalibration(expired, asOf);
        Assert.Equal(EquipmentCalibrationStatus.Expired, expiredResult.Status);
        Assert.Equal(-3, expiredResult.DaysUntilDue);
    }

    // ---------- 服务与持久化 ----------

    [Fact]
    public async Task Dossier_aggregates_all_sections_and_genealogy_operations()
    {
        var (factory, _) = await CreateConfigDbAsync();
        await SeedStationsAsync(factory);

        await using (var seed = await factory.CreateDbContextAsync())
        {
            seed.AlarmIncidents.Add(new AlarmIncident
            {
                Id = 1,
                Key = "OP10.PRESS",
                Kind = 1,
                Severity = AlarmSeverity.High,
                Status = AlarmIncidentState.Raised,
                Message = "压力超限报警",
                RaisedAt = T0.AddSeconds(1),
                StationId = 10,
                CollectRecordMonthKey = "202701",
                CollectRecordId = 1001
            });
            var incident = new QualityIncident
            {
                Id = 1,
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-2027-001",
                Title = "压装压力超限",
                Description = "压力超上限",
                Severity = QualityIncidentSeverity.High,
                Status = QualityIncidentStatus.Open,
                StationId = 10,
                StationCode = "OP10",
                RecipeCode = "R-A",
                CreatedBy = "admin",
                CreatedAt = T0.AddMinutes(5),
                UpdatedAt = T0.AddMinutes(5)
            };
            seed.QualityIncidents.Add(incident);
            seed.QualityIncidentEvidence.Add(new QualityIncidentEvidence
            {
                Incident = incident,
                MonthKey = "202701",
                RecordId = 1001,
                Purpose = QualityEvidencePurpose.Source,
                SerialNo = "P-001",
                PalletCode = "PLT-01",
                StationCode = "OP10",
                RecipeCode = "R-A",
                TriggerTime = T0,
                Judgement = Judgement.Ng,
                ResultCode = ResultCodes.QualityRejected
            });
            seed.MesOutbox.Add(new MesOutboxItem
            {
                Id = 1,
                EventId = "EV-001",
                MonthKey = "202701",
                PalletSessionId = 101,
                SerialNo = "P-001",
                PalletCode = "PLT-01",
                StationCode = "OP10",
                MessageType = "session",
                CreatedAt = T0.AddMinutes(5),
                AttemptCount = 2,
                Status = MesOutboxStatus.Sent,
                CustomerReceiptNo = "MES-ACK-1"
            });
            await seed.SaveChangesAsync();
        }

        var queries = new FakeCollectQuery(
            serial => serial == "P-001" ? [BuildTrace()] : [],
            (_, recordId) => BuildTrace().Records.FirstOrDefault(record => record.Id == recordId));
        var audit = new RecordingAuditLogger();
        var service = new ProductTraceabilityService(factory, queries, audit);

        await service.SaveEquipmentAsync(new SaveTestEquipmentRequest(
            0, "EQ-001", "压力测试仪", "OP10", "PT-200", "SN-EQ-1",
            DateTime.Today.AddDays(-1), DateTime.Today.AddDays(10), "CAL-2027-01", "计量院",
            true, "压装工位", "admin"));

        var first = await service.BindComponentAsync(new BindComponentRequest(
            "P-001", "CMP-001", "BATCH-A", "PART-01", "压力传感器", "供应商甲", "OP10", "首件", "admin"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.BindComponentAsync(
            new BindComponentRequest("P-OTHER", "CMP-001", "BATCH-A", "PART-01", "压力传感器", "供应商甲", "OP10", null, "admin")));

        var rebound = await service.ReplaceComponentAsync(new ReplaceComponentRequest(
            first.Id, "来料不良更换",
            "admin",
            new BindComponentRequest("P-001", "CMP-002", "BATCH-B", "PART-01", "压力传感器", "供应商乙", "OP10", "替换", "admin")));

        await service.AddReworkAsync(new AddProductReworkRequest(
            "P-001", ProductReworkKind.Rework, "OP10", "压装尺寸超差", "admin",
            T0.AddMinutes(20), ProductReworkResult.Ok, "202701", 1001, "返工后复测合格",
            ConfirmJudgementChange: true));

        var dossier = await service.GetDossierAsync("P-001");

        Assert.NotNull(dossier);
        Assert.Equal("P-001", dossier!.SerialNo);
        Assert.Equal("R-A", dossier.BasicInfo.RecipeCode);
        Assert.Equal("A100 电机控制器", dossier.BasicInfo.RecipeName);
        Assert.Equal("WO-2027-001", dossier.BasicInfo.WorkOrderCode);
        Assert.Equal(1, dossier.BasicInfo.SessionCount);
        Assert.Equal(3, dossier.BasicInfo.RecordCount);
        Assert.Equal(3, dossier.StationHistory.Count);
        Assert.Equal(Judgement.Ng, dossier.BasicInfo.Judgement.FirstPass);
        Assert.Equal(Judgement.Ok, dossier.BasicInfo.Judgement.Final);
        Assert.Equal(1, dossier.BasicInfo.Judgement.ReworkCount);
        Assert.Contains("压装尺寸超差", dossier.BasicInfo.Judgement.ReworkReasons);

        Assert.Contains(dossier.Anomalies, x => x.Kind == TraceAnomalyKind.SkippedStation && x.StationCode == "OP20");
        Assert.Contains(dossier.Anomalies, x => x.Kind == TraceAnomalyKind.MissingStation && x.StationCode == "OP40");
        Assert.Contains(dossier.Anomalies, x => x.Kind == TraceAnomalyKind.DuplicateStation && x.StationCode == "OP30");

        var measurement = Assert.Single(dossier.Measurements);
        Assert.Equal("压力", measurement.TagName);
        Assert.Equal(12.5, measurement.NumericValue);
        Assert.True(measurement.IsOutOfLimit);
        Assert.Equal("r2", measurement.RuleVersion);
        Assert.Contains("kN", measurement.DisplayValue);

        var curve = Assert.Single(dossier.Curves);
        Assert.Equal("PRESS", curve.CurveCode);
        Assert.Equal("压力", Assert.Single(curve.Features).SeriesName);
        var attachment = Assert.Single(dossier.Attachments);
        Assert.Equal("检测图片", attachment.Kind);

        var alarm = Assert.Single(dossier.Alarms);
        Assert.Equal("OP10.PRESS", alarm.Key);
        Assert.Equal("OP10", alarm.StationCode);
        var quality = Assert.Single(dossier.QualityIncidents);
        Assert.Equal("QI-2027-001", quality.IncidentNumber);
        var mes = Assert.Single(dossier.MesUploads);
        Assert.Equal(MesOutboxStatus.Sent, mes.Status);
        Assert.Equal("MES-ACK-1", mes.CustomerReceiptNo);

        Assert.Equal(3, dossier.ProcessSnapshots.Count);
        Assert.Contains("Model=A100", dossier.ProcessSnapshots[0].SessionRecipeSnapshot);
        Assert.Equal(7, dossier.ProcessSnapshots[0].ConfigurationRevisionId);

        var equipment = Assert.Single(dossier.Equipment);
        Assert.Equal("EQ-001", equipment.Equipment.Code);
        Assert.Equal(EquipmentCalibrationStatus.ExpiringSoon, equipment.Status);

        Assert.Equal(2, dossier.Genealogy.Count);
        Assert.Single(dossier.ActiveGenealogy);
        Assert.Equal("CMP-002", dossier.ActiveGenealogy[0].ComponentSerialNo);

        var forward = await service.TraceForwardAsync("BATCH-A");
        var forwardProduct = Assert.Single(forward.Products);
        Assert.Equal("P-001", forwardProduct.ProductSerialNo);
        Assert.Equal(1, forwardProduct.ActiveBindingCount);
        Assert.Equal(2, forwardProduct.TotalBindingCount);
        Assert.False(Assert.Single(forwardProduct.Matches).IsActive);

        var backward = await service.TraceBackwardAsync("P-001");
        Assert.Equal("CMP-002", Assert.Single(backward.Active).ComponentSerialNo);
        Assert.Equal("CMP-001", Assert.Single(backward.History).ComponentSerialNo);
        Assert.Equal("来料不良更换", backward.History[0].UnbindReason);

        await service.UnbindComponentAsync(new UnbindComponentRequest(rebound.Id, "整机报废拆解", "admin"));
        var afterUnbind = await service.GetDossierAsync("P-001");
        Assert.NotNull(afterUnbind);
        Assert.Empty(afterUnbind!.ActiveGenealogy);
        Assert.Equal(2, afterUnbind.Genealogy.Count);

        Assert.Contains("TraceBindComponent", audit.Actions);
        Assert.Contains("TraceReplaceComponent", audit.Actions);
        Assert.Contains("TraceAddRework", audit.Actions);
        Assert.Contains("TraceCreateEquipment", audit.Actions);
        Assert.Contains("TraceUnbindComponent", audit.Actions);
    }

    [Fact]
    public async Task Workbench_queries_return_pending_retests_and_only_suspect_active_batches()
    {
        var (factory, _) = await CreateConfigDbAsync();
        await SeedStationsAsync(factory);
        var service = new ProductTraceabilityService(factory, new FakeCollectQuery(_ => []));

        await service.BindComponentAsync(new BindComponentRequest(
            "P-101", "CMP-101", "BATCH-A", "PART-01", "压力传感器", "供应商甲", "OP10", null, "admin"));
        await service.BindComponentAsync(new BindComponentRequest(
            "P-102", "CMP-102", "BATCH-B", "PART-01", "压力传感器", "供应商甲", "OP10", null, "admin"));
        await service.BindComponentAsync(new BindComponentRequest(
            "P-103", "CMP-103", "BATCH-C", "PART-01", "压力传感器", "供应商甲", "OP10", null, "admin"));

        await service.AddReworkAsync(new AddProductReworkRequest(
            "P-101", ProductReworkKind.Rework, "OP10", "待复测", "admin", T0, ProductReworkResult.Pending));
        await service.AddReworkAsync(new AddProductReworkRequest(
            "P-102", ProductReworkKind.Rework, "OP10", "待复测", "admin", T0.AddMinutes(1), ProductReworkResult.Pending));
        await service.AddReworkAsync(new AddProductReworkRequest(
            "P-103", ProductReworkKind.Rework, "OP10", "已合格", "admin", T0.AddMinutes(2), ProductReworkResult.Ok,
            ConfirmJudgementChange: true));

        var pending = await service.ListPendingRetestAsync();
        Assert.Equal(["P-102", "P-101"], pending.Select(x => x.ProductSerialNo).ToArray());
        var batches = await service.ListSuspectComponentBatchesAsync();
        Assert.Equal(["BATCH-A", "BATCH-B"], batches.ToArray());
    }

    [Fact]
    public async Task Dossier_returns_null_for_unknown_serial_and_validates_inputs()
    {
        var (factory, _) = await CreateConfigDbAsync();
        await SeedStationsAsync(factory);
        var queries = new FakeCollectQuery(_ => []);
        var service = new ProductTraceabilityService(factory, queries);

        Assert.Null(await service.GetDossierAsync(""));
        Assert.Null(await service.GetDossierAsync("NOT-EXIST"));
        Assert.Equal(0, (await service.TraceForwardAsync(" ")).TotalProducts);

        await Assert.ThrowsAsync<ArgumentException>(() => service.BindComponentAsync(
            new BindComponentRequest("P-001", "", "", "PART-01", "零件", "", "OP10", null, "admin")));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddReworkAsync(
            new AddProductReworkRequest("P-001", ProductReworkKind.Rework, "OP10", " ", "admin", T0)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveEquipmentAsync(
            new SaveTestEquipmentRequest(0, "EQ-X", "测试仪", "OP10", "", "",
                new DateTime(2027, 1, 10), new DateTime(2027, 1, 1), null, null, true, null, "admin")));
    }

    [Fact]
    public async Task Configuration_migrations_include_traceability_tables_and_match_model()
    {
        var path = NewDbPath();
        var factory = Factory(path);
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());

            var connection = db.Database.GetDbConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            var tables = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    tables.Add(reader.GetString(0));
                }
            }

            Assert.Contains("ProductGenealogyBindings", tables);
            Assert.Contains("ProductReworkRecords", tables);
            Assert.Contains("TestEquipments", tables);
        }
    }

    private sealed class FakeCollectQuery(
        Func<string, IReadOnlyList<CollectSessionTrace>> resolver,
        Func<string, long, CollectRecord?>? recordResolver = null) : ICollectQuery
    {
        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(
            string serialNo,
            CancellationToken cancellationToken = default)
            => Task.FromResult(resolver(serialNo));

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(
            long sessionId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectSessionTrace>>([]);

        public Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => Task.FromResult(recordResolver?.Invoke(monthKey, recordId));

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
    }

    private sealed class RecordingAuditLogger : IAuditLogger
    {
        public List<string> Actions { get; } = [];

        public Task WriteAsync(
            string userName,
            string action,
            string entityType,
            string? entityKey,
            string? oldValue,
            string? newValue,
            CancellationToken cancellationToken = default,
            string outcome = "Success",
            string source = "Blazor Server UI",
            string? sourceIp = null,
            string? correlationId = null)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public Task<(IReadOnlyList<AuditLog> Items, int Total)> QueryAsync(
            string? keyword = null,
            string? action = null,
            DateTime? fromInclusive = null,
            int skip = 0,
            int take = 50,
            IReadOnlyList<string>? keywordMatchedActions = null,
            IReadOnlyList<string>? keywordMatchedEntityTypes = null,
            DateTime? toInclusive = null,
            string? user = null,
            string? entityType = null,
            string? outcome = null,
            string? source = null,
            string? correlationId = null,
            long? idAtMost = null,
            bool newestFirst = true,
            string? serialNumber = null,
            string? station = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<(IReadOnlyList<AuditLog>, int)>(([], 0));

        public Task<long> GetLatestIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);

        public Task<DateTime?> GetOldestTimeAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);

        public Task<int> DeleteRangeAsync(DateTime fromInclusive, DateTime toExclusive, long idAtMost, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<(int Count, long? MinId, long? MaxId)> GetRangeStatsAsync(DateTime fromInclusive, DateTime toExclusive, long idAtMost, CancellationToken cancellationToken = default)
            => Task.FromResult((0, (long?)null, (long?)null));

        public Task<IReadOnlyList<string>> ListActionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListUsersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListEntityTypesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
