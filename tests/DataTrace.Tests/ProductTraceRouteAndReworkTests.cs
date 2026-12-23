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

public sealed class ProductTraceRouteAndReworkTests : IDisposable
{
    private static readonly DateTime T0 = new(2027, 1, 5, 8, 0, 0, DateTimeKind.Local);
    private readonly List<string> _dbFiles = [];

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
        var path = Path.Combine(Path.GetTempPath(), $"dt-route-rework-{Guid.NewGuid():N}.db");
        _dbFiles.Add(path);
        IDbContextFactory<ConfigDbContext> factory = new TestFactory(path);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private static async Task SeedStationsAsync(IDbContextFactory<ConfigDbContext> factory, params (int Id, string Code, string Name, int Sequence)[] stations)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.PlcConnections.AnyAsync())
        {
            db.PlcConnections.Add(new PlcConnection { Id = 1, Name = "PLC1", Host = "127.0.0.1", Port = 6000, Enabled = true });
        }

        foreach (var (id, code, name, sequence) in stations)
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

        await db.SaveChangesAsync();
    }

    private static CollectRecord Record(long id, int stationId, string code, DateTime at, short resultCode, Judgement judgement, long? revisionId = null)
        => new()
        {
            Id = id,
            PalletSessionId = 101,
            SerialNo = "P-001",
            PalletCode = "PLT-01",
            StationId = stationId,
            StationCode = code,
            TriggerTime = at,
            CompleteTime = at.AddSeconds(2),
            DurationMs = 2000,
            ResultCode = resultCode,
            Judgement = judgement,
            RecipeCode = "R-A",
            ConfigurationRevisionId = revisionId
        };

    private static CollectSessionTrace Trace(
        IReadOnlyList<CollectRecord> records,
        PalletSession? session = null)
        => new()
        {
            MonthKey = "202701",
            SessionId = 101,
            Session = session ?? new PalletSession
            {
                Id = 101,
                SerialNo = "P-001",
                PalletCode = "PLT-01",
                StartTime = T0,
                EndTime = T0.AddMinutes(4),
                Status = SessionStatus.Closed,
                Judgement = records.Any(item => item.Judgement == Judgement.Ng) ? Judgement.Ng : Judgement.Ok
            },
            Records = records
        };

    private static string StationsJson(params (int Id, string Code, string Name, int Sequence)[] stations)
        => System.Text.Json.JsonSerializer.Serialize(new
        {
            stations = stations.Select(item => new
            {
                id = item.Id,
                code = item.Code,
                name = item.Name,
                sequence = item.Sequence,
                enabled = true
            }).ToArray()
        });

    [Fact]
    public async Task Dossier_uses_revision_route_and_does_not_flag_new_current_station_as_missing()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory,
            (10, "ST010", "上料", 10),
            (20, "ST020", "装配", 20),
            (25, "ST025", "新增工站", 25),
            (30, "ST030", "测试", 30));
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ConfigurationRevisions.Add(new ConfigurationRevision
            {
                Id = 7,
                ConfigVersion = 1,
                CreatedAt = T0.AddDays(-30),
                Status = ConfigurationVersionState.Published,
                SnapshotJson = StationsJson((10, "ST010", "上料", 10), (20, "ST020", "装配", 20), (30, "ST030", "测试", 30))
            });
            await db.SaveChangesAsync();
        }

        var trace = Trace([
            Record(1001, 10, "ST010", T0, ResultCodes.Success, Judgement.Ok, revisionId: 7),
            Record(1002, 20, "ST020", T0.AddMinutes(1), ResultCodes.Success, Judgement.Ok, revisionId: 7),
            Record(1003, 30, "ST030", T0.AddMinutes(2), ResultCodes.Success, Judgement.Ok, revisionId: 7)
        ]);
        var service = new ProductTraceabilityService(factory, new TestCollectQuery([trace]));

        var dossier = await service.GetDossierAsync("P-001");

        Assert.NotNull(dossier);
        var route = Assert.Single(dossier!.SessionRoutes);
        Assert.True(route.RouteConfirmed);
        Assert.Contains("修订 #7", route.RouteSourceText);
        Assert.Equal(["ST010", "ST020", "ST030"], route.Stations.Select(item => item.Code).ToArray());
        Assert.DoesNotContain(route.Stations, item => item.Code == "ST025");
        Assert.DoesNotContain(dossier.Anomalies, item => item.Kind is TraceAnomalyKind.MissingStation or TraceAnomalyKind.SkippedStation);
        Assert.Equal("已完成", dossier.BasicInfo.StatusText);
    }

    [Fact]
    public async Task Session_route_snapshot_wins_and_open_session_marks_later_stations_pending_not_missing()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory,
            (10, "ST010", "上料", 10),
            (20, "ST020", "装配", 20),
            (25, "ST025", "新增工站", 25),
            (30, "ST030", "测试", 30));
        var session = new PalletSession
        {
            Id = 101,
            SerialNo = "P-001",
            PalletCode = "PLT-01",
            StartTime = T0,
            Status = SessionStatus.Open,
            Judgement = Judgement.None,
            RouteSnapshot = TraceRouteSnapshotJson.Serialize(
            [
                new TraceRouteStation(10, "ST010", "上料", 10),
                new TraceRouteStation(20, "ST020", "装配", 20),
                new TraceRouteStation(30, "ST030", "测试", 30)
            ])
        };
        var trace = Trace([Record(1001, 10, "ST010", T0, ResultCodes.Success, Judgement.Ok)], session);
        var service = new ProductTraceabilityService(factory, new TestCollectQuery([trace]));

        var dossier = await service.GetDossierAsync("P-001");

        var route = Assert.Single(dossier!.SessionRoutes);
        Assert.True(route.RouteConfirmed);
        Assert.Contains("会话开始时固化", route.RouteSourceText);
        Assert.Equal(TraceStationStatus.Visited, route.Stations.Single(item => item.Code == "ST010").Status);
        Assert.Equal(TraceStationStatus.Pending, route.Stations.Single(item => item.Code == "ST020").Status);
        Assert.Equal(TraceStationStatus.Pending, route.Stations.Single(item => item.Code == "ST030").Status);
        Assert.DoesNotContain(route.Stations, item => item.Code == "ST025");
        Assert.DoesNotContain(dossier.Anomalies, item => item.Kind is TraceAnomalyKind.MissingStation or TraceAnomalyKind.SkippedStation);
        Assert.Equal("进行中", dossier.BasicInfo.StatusText);
    }

    [Fact]
    public async Task Unavailable_historical_route_is_unconfirmed_and_never_reports_missing_or_skipped()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory, (10, "ST010", "上料", 10), (20, "ST020", "装配", 20));
        var trace = Trace([
            Record(1001, 10, "ST010", T0, ResultCodes.Success, Judgement.Ok),
            Record(1002, 30, "ST030", T0.AddMinutes(1), ResultCodes.Success, Judgement.Ok)
        ]);
        var service = new ProductTraceabilityService(factory, new TestCollectQuery([trace]));

        var dossier = await service.GetDossierAsync("P-001");

        var route = Assert.Single(dossier!.SessionRoutes);
        Assert.False(route.RouteConfirmed);
        Assert.Contains("无法还原", route.RouteSourceText);
        Assert.Equal(TraceStationStatus.Visited, route.Stations.Single(item => item.Code == "ST010").Status);
        Assert.Equal(TraceStationStatus.Unconfirmed, route.Stations.Single(item => item.Code == "ST020").Status);
        Assert.Equal(TraceStationStatus.Unconfirmed, route.Stations.Single(item => item.Code == "ST030").Status);
        Assert.Contains("无法确认", route.Stations.Single(item => item.Code == "ST020").Description);
        Assert.DoesNotContain(route.Stations, item => item.Status == TraceStationStatus.OutsideRoute);
        Assert.DoesNotContain(route.Stations, item => item.Description.Contains("路线外工站"));
        Assert.DoesNotContain(dossier.Anomalies, item => item.Kind is TraceAnomalyKind.MissingStation or TraceAnomalyKind.SkippedStation);
        Assert.Empty(route.Anomalies);
    }

    [Fact]
    public async Task Registered_rework_in_same_session_is_normal_rework_not_duplicate_anomaly()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory, (10, "ST010", "上料", 10), (20, "ST020", "装配", 20));
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.ProductReworkRecords.Add(new ProductReworkRecord
            {
                ProductSerialNo = "P-001",
                Kind = ProductReworkKind.Rework,
                StationCode = "ST010",
                Reason = "正常返工",
                Operator = "admin",
                OccurredAt = T0.AddMinutes(1),
                RegisteredAt = T0.AddMinutes(1),
                SessionId = 101,
                Result = ProductReworkResult.Ok
            });
            await db.SaveChangesAsync();
        }

        var session = new PalletSession
        {
            Id = 101,
            SerialNo = "P-001",
            PalletCode = "PLT-01",
            StartTime = T0,
            EndTime = T0.AddMinutes(4),
            Status = SessionStatus.Closed,
            Judgement = Judgement.Ok,
            RouteSnapshot = TraceRouteSnapshotJson.Serialize(
            [
                new TraceRouteStation(10, "ST010", "上料", 10),
                new TraceRouteStation(20, "ST020", "装配", 20)
            ])
        };
        var trace = Trace([
            Record(1001, 10, "ST010", T0, ResultCodes.Success, Judgement.Ok),
            Record(1002, 10, "ST010", T0.AddMinutes(1), ResultCodes.Success, Judgement.Ok),
            Record(1003, 20, "ST020", T0.AddMinutes(2), ResultCodes.Success, Judgement.Ok)
        ], session);
        var service = new ProductTraceabilityService(factory, new TestCollectQuery([trace]));

        var dossier = await service.GetDossierAsync("P-001");

        var routeStation = Assert.Single(dossier!.SessionRoutes).Stations.Single(item => item.Code == "ST010");
        Assert.Equal(TraceStationStatus.Rework, routeStation.Status);
        Assert.Equal(2, routeStation.VisitCount);
        Assert.DoesNotContain(dossier.Anomalies, item => item.Kind == TraceAnomalyKind.DuplicateStation);
    }

    [Fact]
    public async Task Add_rework_requires_confirmation_when_final_judgement_changes_and_separates_times_and_links()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory, (10, "ST010", "上料", 10));
        var record = Record(1001, 10, "ST010", T0, ResultCodes.QualityRejected, Judgement.Ng);
        var trace = Trace([record], new PalletSession
        {
            Id = 101,
            SerialNo = "P-001",
            PalletCode = "PLT-01",
            StartTime = T0,
            EndTime = T0.AddMinutes(4),
            Status = SessionStatus.Closed,
            Judgement = Judgement.Ng,
            RouteSnapshot = TraceRouteSnapshotJson.Serialize([new TraceRouteStation(10, "ST010", "上料", 10)])
        });
        var audit = new RecordingAuditLogger();
        var service = new ProductTraceabilityService(factory, new TestCollectQuery([trace], [record]), audit);
        var occurredAt = T0.AddMinutes(20);

        var error = await Assert.ThrowsAsync<ReworkJudgementChangeConfirmationRequiredException>(() =>
            service.AddReworkAsync(new AddProductReworkRequest(
                "P-001", ProductReworkKind.Rework, "ST010", "返工完成", "admin",
                occurredAt, ProductReworkResult.Ok, "202701", 1001)));
        Assert.Equal(Judgement.Ng, error.PreviousFinal);
        Assert.Equal(Judgement.Ok, error.NewFinal);
        Assert.Contains("最终判定", error.Message);

        var beforeSave = DateTime.Now;
        var saved = await service.AddReworkAsync(new AddProductReworkRequest(
            "P-001", ProductReworkKind.Rework, "ST010", "返工完成", "admin",
            occurredAt, ProductReworkResult.Ok, "202701", 1001,
            "补录", ConfirmJudgementChange: true));
        var afterSave = DateTime.Now;

        Assert.Equal(occurredAt, saved.OccurredAt);
        Assert.NotNull(saved.RegisteredAt);
        Assert.InRange(saved.RegisteredAt!.Value, beforeSave.AddSeconds(-1), afterSave.AddSeconds(1));
        Assert.Equal(101, saved.SessionId);
        Assert.Equal("202701", saved.CollectMonthKey);
        Assert.Equal(1001, saved.CollectRecordId);

        var dossier = await service.GetDossierAsync("P-001");
        Assert.Equal(Judgement.Ok, dossier!.BasicInfo.Judgement.Final);
        Assert.Contains(dossier.JudgementHistory, item => item.EventType == "生产判定" && item.NewFinal == Judgement.Ng);
        var change = Assert.Single(dossier.JudgementHistory, item => item.ReworkRecordId == saved.Id);
        Assert.Equal(Judgement.Ng, change.PreviousFinal);
        Assert.Equal(Judgement.Ok, change.NewFinal);
        Assert.Equal(occurredAt, change.OccurredAt);
        Assert.NotNull(change.RegisteredAt);
        Assert.Equal(101, change.SessionId);
        Assert.Equal(1001, change.CollectRecordId);
        Assert.Contains("TraceAddRework", audit.Actions);
        Assert.Contains("TraceJudgementChanged", audit.Actions);
    }

    [Fact]
    public async Task Backfilled_earlier_rework_keeps_occurrence_time_and_does_not_override_later_retest_result()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory, (10, "ST010", "上料", 10));
        var trace = Trace([Record(1001, 10, "ST010", T0, ResultCodes.QualityRejected, Judgement.Ng)]);
        var service = new ProductTraceabilityService(factory, new TestCollectQuery([trace]));

        // 10:00 复测 OK，把最终判定改为 OK（需要确认）。
        await service.AddReworkAsync(new AddProductReworkRequest(
            "P-001", ProductReworkKind.Retest, "ST010", "复测合格", "admin",
            T0.AddHours(2), ProductReworkResult.Ok, ConfirmJudgementChange: true));

        // 15:00 工程师补录 08:10 的返工 NG：发生时间必须保持 08:10，而不是登记时的 15:00。
        var backfillTime = T0.AddMinutes(10);
        var beforeBackfill = DateTime.Now;
        var backfilled = await service.AddReworkAsync(new AddProductReworkRequest(
            "P-001", ProductReworkKind.Rework, "ST010", "补录早上返工", "admin",
            backfillTime, ProductReworkResult.Ng));

        Assert.Equal(backfillTime, backfilled.OccurredAt);
        Assert.NotNull(backfilled.RegisteredAt);
        Assert.InRange(backfilled.RegisteredAt!.Value, beforeBackfill.AddSeconds(-1), DateTime.Now.AddSeconds(1));
        Assert.NotEqual(backfilled.OccurredAt, backfilled.RegisteredAt!.Value);
        var dossier = await service.GetDossierAsync("P-001");
        Assert.Equal(Judgement.Ok, dossier!.BasicInfo.Judgement.Final);
        Assert.Equal(2, dossier.JudgementHistory.Count(item => item.ReworkRecordId is not null));
        Assert.Contains(dossier.JudgementHistory, item => item.OccurredAt == T0.AddHours(2) && item.NewFinal == Judgement.Ok);
        Assert.Contains(dossier.JudgementHistory, item => item.OccurredAt == backfillTime && item.RegisteredAt is not null);
    }

    [Fact]
    public async Task Add_rework_rejects_missing_or_foreign_collect_record_links()
    {
        var factory = await CreateDbAsync();
        await SeedStationsAsync(factory, (10, "ST010", "上料", 10));
        var ownRecord = Record(1001, 10, "ST010", T0, ResultCodes.QualityRejected, Judgement.Ng);
        var foreignRecord = Record(2002, 10, "ST010", T0, ResultCodes.QualityRejected, Judgement.Ng);
        foreignRecord.SerialNo = "P-OTHER";
        var queries = new TestCollectQuery([Trace([ownRecord])], [ownRecord, foreignRecord]);
        var service = new ProductTraceabilityService(factory, queries, new RecordingAuditLogger());

        var missing = await Assert.ThrowsAsync<ArgumentException>(() => service.AddReworkAsync(
            new AddProductReworkRequest("P-001", ProductReworkKind.Rework, "ST010", "补录", "admin",
                T0.AddMinutes(20), ProductReworkResult.Ng, "202701", 9999, ConfirmJudgementChange: true)));
        Assert.Contains("不存在", missing.Message);

        var foreign = await Assert.ThrowsAsync<ArgumentException>(() => service.AddReworkAsync(
            new AddProductReworkRequest("P-001", ProductReworkKind.Rework, "ST010", "补录", "admin",
                T0.AddMinutes(20), ProductReworkResult.Ng, "202701", 2002, ConfirmJudgementChange: true)));
        Assert.Contains("不属于", foreign.Message);

        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(0, await verify.ProductReworkRecords.CountAsync());
    }

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }

    private sealed class TestCollectQuery(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyList<CollectRecord>? records = null) : ICollectQuery
    {
        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult(traces);

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectSessionTrace>>(traces.Where(trace => trace.SessionId == sessionId).ToList());

        public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => Task.FromResult(records?.FirstOrDefault(record => record.Id == recordId) ?? traces.SelectMany(trace => trace.Records).FirstOrDefault(record => record.Id == recordId));

        public Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<bool> ExistsBySerialAsync(string monthKey, string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> ExistsCollectAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<long?> FindCollectRecordIdAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);

        public Task<PalletSession?> GetSessionAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(traces.FirstOrDefault(trace => trace.SessionId == sessionId)?.Session);

        public Task<IReadOnlyList<CollectRecord>> GetSessionRecordsAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectRecord>>(traces.Where(trace => trace.SessionId == sessionId).SelectMany(trace => trace.Records).ToList());
    }

    private sealed class RecordingAuditLogger : IAuditLogger
    {
        public List<string> Actions { get; } = [];

        public Task WriteAsync(
            string userName, string action, string entityType, string? entityKey,
            string? oldValue, string? newValue, CancellationToken cancellationToken = default,
            string outcome = "Success", string source = "Blazor Server UI",
            string? sourceIp = null, string? correlationId = null)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public Task<(IReadOnlyList<AuditLog> Items, int Total)> QueryAsync(
            string? keyword = null, string? action = null, DateTime? fromInclusive = null,
            int skip = 0, int take = 50, IReadOnlyList<string>? keywordMatchedActions = null,
            IReadOnlyList<string>? keywordMatchedEntityTypes = null, DateTime? toInclusive = null,
            string? user = null, string? entityType = null, string? outcome = null,
            string? source = null, string? correlationId = null, long? idAtMost = null,
            bool newestFirst = true, string? serialNumber = null, string? station = null,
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
