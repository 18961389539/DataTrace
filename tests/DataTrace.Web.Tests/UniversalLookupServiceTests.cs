using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DataTrace.Web.Tests;

public sealed class UniversalLookupServiceTests : IDisposable
{
    private readonly List<string> _dbFiles = [];
    private readonly Mock<ICollectQuery> _runtime = new();
    private readonly Mock<IProductTraceabilityService> _trace = new();
    private readonly Mock<IRuntimeAnalytics> _analytics = new();

    public UniversalLookupServiceTests()
    {
        _runtime.Setup(runtime => runtime.QuerySessionsAsync(It.IsAny<SessionQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SessionQueryRequest request, CancellationToken token) => new SessionQueryResult { Total = 0, Items = [] });
        _analytics.Setup(analytics => analytics.ListWorkOrderSnapshotsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _trace.Setup(trace => trace.GetDossierAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProductDigitalDossier?)null);
        _trace.Setup(trace => trace.TraceForwardAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string keyword, CancellationToken token) => new ProductForwardTraceResult(keyword, 0, []));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in _dbFiles)
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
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
    }

    private async Task<IDbContextFactory<ConfigDbContext>> CreateDbAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-universal-lookup-{Guid.NewGuid():N}.db");
        _dbFiles.Add(path);
        IDbContextFactory<ConfigDbContext> factory = new TestFactory(path);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private UniversalLookupService Service(IDbContextFactory<ConfigDbContext> factory)
        => new(factory, _runtime.Object, _trace.Object, _analytics.Object);

    private static ProductDigitalDossier Dossier(string serial) => new()
    {
        SerialNo = serial,
        BasicInfo = new ProductBasicInfo(
            serial, "R01", "标准型号", "WO-01", "A100", ["PLT-01"],
            new DateTime(2026, 12, 23, 9, 0, 0), new DateTime(2026, 12, 23, 9, 5, 0), 1, 3, "已完成",
            new ProductJudgementSummary(Judgement.Ok, Judgement.Ok, 0, 0, [], "")),
        StationHistory = [],
        Measurements = [],
        Curves = [],
        Attachments = [],
        Anomalies = [],
        Alarms = [],
        QualityIncidents = [],
        ReworkRecords = [],
        MesUploads = [],
        Genealogy = [],
        ProcessSnapshots = [],
        Equipment = [],
        GeneratedAt = new DateTime(2026, 12, 23, 10, 0, 0)
    };

    private static SessionListItem Session(string pallet, string serial, long id = 1, string? workOrder = null)
        => new()
        {
            MonthKey = "202612",
            Session = new PalletSession
            {
                Id = id,
                PalletCode = pallet,
                SerialNo = serial,
                StartTime = new DateTime(2026, 12, 23, 8, 0, 0).AddMinutes(id),
                EndTime = new DateTime(2026, 12, 23, 8, 6, 0).AddMinutes(id),
                Status = SessionStatus.Closed,
                WorkOrderCodeSnapshot = workOrder
            }
        };

    private static ProductGenealogyBinding Binding(string serial, string componentSerial, string batch, bool active = true)
        => new()
        {
            Id = 1,
            ProductSerialNo = serial,
            ComponentSerialNo = componentSerial,
            ComponentBatchNo = batch,
            ComponentPartNo = "PART-01",
            ComponentName = "压力传感器",
            Supplier = "供应商甲",
            StationCode = "ST010",
            BoundAt = new DateTime(2026, 12, 23, 8, 30, 0),
            BoundBy = "admin",
            IsActive = active
        };

    [Fact]
    public async Task Product_serial_resolves_to_product_dossier_candidate()
    {
        var factory = await CreateDbAsync();
        _trace.Setup(trace => trace.GetDossierAsync("SN-001", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Dossier("SN-001"));

        var result = await Service(factory).LookupAsync("  SN-001  ");

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(UniversalLookupKind.ProductSerial, candidate.Kind);
        Assert.Equal("SN-001", candidate.Title);
        Assert.Equal("/trace?sn=SN-001", candidate.TargetUrl);
        Assert.Contains("标准型号", candidate.Subtitle);
        Assert.Contains("最终 OK", candidate.Subtitle);
        Assert.Equal([UniversalLookupKind.ProductSerial], result.DetectedKinds);
        Assert.False(result.NeedsDisambiguation);
    }

    [Fact]
    public async Task Pallet_matches_exact_serial_products_and_ignores_partial_pallet_codes()
    {
        var factory = await CreateDbAsync();
        SessionQueryRequest? captured = null;
        _runtime.Setup(runtime => runtime.QuerySessionsAsync(It.IsAny<SessionQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SessionQueryRequest request, CancellationToken _) =>
            {
                captured = request;
                return new SessionQueryResult
                {
                    Total = 4,
                    Items =
                    [
                        Session("PLT-01", "P-001", 1),
                        Session("PLT-01", "P-001", 2),
                        Session("PLT-01", "P-002", 3),
                        Session("PLT-010", "P-003", 4)
                    ]
                };
            });

        var result = await Service(factory).LookupAsync("PLT-01");

        Assert.Equal("PLT-01", captured?.PalletCode);
        Assert.Equal(["P-001", "P-002"], result.Candidates.Select(candidate => candidate.Title).OrderBy(x => x).ToArray());
        Assert.All(result.Candidates, candidate => Assert.Equal(UniversalLookupKind.Pallet, candidate.Kind));
        var repeated = Assert.Single(result.Candidates, candidate => candidate.Title == "P-001");
        Assert.Equal(2, repeated.MatchCount);
        Assert.Equal("/trace?sn=P-001", repeated.TargetUrl);
        Assert.DoesNotContain(result.Candidates, candidate => candidate.Title == "P-003");
        Assert.Equal([UniversalLookupKind.Pallet], result.DetectedKinds);
    }

    [Fact]
    public async Task Work_order_resolves_order_and_its_product_sessions()
    {
        var factory = await CreateDbAsync();
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.WorkOrders.Add(new WorkOrder
            {
                Id = 7,
                Code = "WO-01",
                Model = "A100",
                PlannedQuantity = 100,
                Status = WorkOrderStatus.InProgress,
                IsCurrent = true
            });
            await db.SaveChangesAsync();
        }

        _runtime.Setup(runtime => runtime.QuerySessionsAsync(It.Is<SessionQueryRequest>(request => request.WorkOrderCode == "WO-01"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionQueryResult
            {
                Total = 1,
                Items = [Session("PLT-01", "P-WO", 5, "WO-01")]
            });

        var result = await Service(factory).LookupAsync("wo-01");

        Assert.True(result.NeedsDisambiguation);
        var order = Assert.Single(result.Candidates, candidate => candidate.Kind == UniversalLookupKind.WorkOrder);
        Assert.Equal("WO-01", order.Title);
        Assert.Equal("/query?wo=7&days=3650", order.TargetUrl);
        Assert.Contains("生产中", order.Subtitle);
        Assert.Contains("计划 100 件", order.Subtitle);
        var product = Assert.Single(result.Candidates, candidate => candidate.Kind == UniversalLookupKind.ProductSerial);
        Assert.Equal("P-WO", product.Title);
        Assert.Equal("/trace?sn=P-WO", product.TargetUrl);
        Assert.Contains("工单 WO-01", product.Subtitle);
    }

    [Fact]
    public async Task Component_serial_and_batch_only_match_exact_bindings()
    {
        var factory = await CreateDbAsync();
        _trace.Setup(trace => trace.TraceForwardAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string keyword, CancellationToken token) =>
            {
                if (keyword == "CMP-001")
                {
                    return new ProductForwardTraceResult(keyword, 2,
                    [
                        new ProductForwardTraceItem("P-001", 1, 1, new DateTime(2026, 12, 23, 8, 30, 0),
                            [Binding("P-001", "CMP-001", "BATCH-A")]),
                        new ProductForwardTraceItem("P-002", 1, 1, new DateTime(2026, 12, 23, 8, 31, 0),
                            [Binding("P-002", "CMP-0010", "BATCH-B")])
                    ]);
                }

                return new ProductForwardTraceResult(keyword, 3,
                [
                    new ProductForwardTraceItem("P-001", 1, 1, new DateTime(2026, 12, 23, 8, 30, 0),
                        [Binding("P-001", "CMP-001", "BATCH-A")]),
                    new ProductForwardTraceItem("P-002", 1, 1, new DateTime(2026, 12, 23, 8, 31, 0),
                        [Binding("P-002", "CMP-002", "BATCH-A")]),
                    new ProductForwardTraceItem("P-003", 1, 1, new DateTime(2026, 12, 23, 8, 32, 0),
                        [Binding("P-003", "CMP-003", "BATCH-AB")])
                ]);
            });

        var serialResult = await Service(factory).LookupAsync("CMP-001");
        var serialCandidate = Assert.Single(serialResult.Candidates);
        Assert.Equal(UniversalLookupKind.ComponentSerial, serialCandidate.Kind);
        Assert.Equal("P-001", serialCandidate.Title);
        Assert.Equal("/trace?sn=P-001", serialCandidate.TargetUrl);
        Assert.Contains("零部件 SN CMP-001", serialCandidate.Subtitle);

        var batchResult = await Service(factory).LookupAsync("BATCH-A");
        Assert.Equal(["P-001", "P-002"], batchResult.Candidates.Select(candidate => candidate.Title).OrderBy(x => x).ToArray());
        Assert.All(batchResult.Candidates, candidate => Assert.Equal(UniversalLookupKind.ComponentBatch, candidate.Kind));
        Assert.Contains("1 条绑定", batchResult.Candidates[0].Subtitle);
    }

    [Fact]
    public async Task Mes_receipt_and_quality_incident_numbers_resolve_from_exact_database_matches()
    {
        var factory = await CreateDbAsync();
        var now = new DateTime(2026, 12, 23, 9, 0, 0);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.MesOutbox.Add(new MesOutboxItem
            {
                Id = 11,
                EventId = "EV-001",
                MonthKey = "202612",
                PalletSessionId = 1,
                SerialNo = "P-MES",
                PalletCode = "PLT-9",
                MessageType = "session",
                Status = MesOutboxStatus.Booked,
                CustomerReceiptNo = "RCPT-001",
                CreatedAt = now
            });
            db.QualityIncidents.Add(new QualityIncident
            {
                Id = 5,
                RequestId = Guid.NewGuid(),
                IncidentNumber = "QI-2026-001",
                Title = "压装压力超限",
                Status = QualityIncidentStatus.Open,
                StationCode = "ST030",
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var service = Service(factory);
        var mes = await service.LookupAsync("rcpt-001");
        var mesCandidate = Assert.Single(mes.Candidates);
        Assert.Equal(UniversalLookupKind.MesReceipt, mesCandidate.Kind);
        Assert.Equal("P-MES", mesCandidate.Title);
        Assert.Equal("/trace?sn=P-MES", mesCandidate.TargetUrl);
        Assert.Contains("已入账", mesCandidate.Subtitle);
        Assert.Contains("托盘 PLT-9", mesCandidate.Subtitle);

        var incident = await service.LookupAsync("QI-2026-001");
        var incidentCandidate = Assert.Single(incident.Candidates);
        Assert.Equal(UniversalLookupKind.QualityIncident, incidentCandidate.Kind);
        Assert.Equal("QI-2026-001", incidentCandidate.Title);
        Assert.Equal("/quality/incidents/5", incidentCandidate.TargetUrl);
        Assert.Contains("压装压力超限", incidentCandidate.Subtitle);
        Assert.Contains("待处理", incidentCandidate.Subtitle);
        Assert.Contains("工站 ST030", incidentCandidate.Subtitle);
    }

    [Fact]
    public async Task Failed_source_is_isolated_and_reported_without_losing_other_matches()
    {
        var factory = await CreateDbAsync();
        _trace.Setup(trace => trace.GetDossierAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("runtime down"));
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.MesOutbox.Add(new MesOutboxItem
            {
                Id = 12,
                MonthKey = "202612",
                PalletSessionId = 1,
                SerialNo = "P-FALLBACK",
                PalletCode = "PLT-1",
                Status = MesOutboxStatus.Sent,
                CustomerReceiptNo = "RCPT-FAIL",
                CreatedAt = new DateTime(2026, 12, 23, 9, 0, 0)
            });
            await db.SaveChangesAsync();
        }

        var result = await Service(factory).LookupAsync("RCPT-FAIL");

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal("P-FALLBACK", candidate.Title);
        Assert.Contains(result.Notes, note => note.Contains("产品 SN") && note.Contains("暂时无法读取"));
    }

    [Fact]
    public async Task Unknown_value_returns_no_candidates()
    {
        var factory = await CreateDbAsync();
        var result = await Service(factory).LookupAsync("NO-SUCH-CODE");

        Assert.False(result.HasMatches);
        Assert.Empty(result.Candidates);
        Assert.Empty(result.DetectedKinds);
        Assert.Empty(result.Notes);
    }

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }
}
