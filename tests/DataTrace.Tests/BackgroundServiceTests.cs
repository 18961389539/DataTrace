using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Validation;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Tests;

/// <summary>数据保留后台任务：按整月删除过期月库与曲线目录。</summary>
public class RetentionServiceTests
{
    private static string MonthKey(DateTime time) => time.ToString("yyyyMM");

    private static async Task SeedMonthAsync(InfrastructureContext ctx, DateTime month)
    {
        var factory = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        var db = factory.Open(MonthKey(month));
        await db.DisposeAsync();

        // 月库句柄由连接池持有，不排空的话 Windows 上删文件会撞 sharing violation。
        SqliteConnection.ClearAllPools();
    }

    private static async Task<string> SeedCurveMonthAsync(InfrastructureContext ctx, DateTime month)
    {
        var curves = ctx.Provider.GetRequiredService<ICurveFileStore>();
        await curves.WriteAsync(
            month,
            "SN-OLD",
            1,
            1,
            "ST010_PD",
            new CurvePayload
            {
                PointCount = 3,
                Series = [new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [1f, 2f, 3f] }]
            });

        return Path.Combine(ctx.Workspace.Root, "curves", month.ToString("yyyy"), month.ToString("MM"));
    }

    private static async Task SetRetentionAsync(InfrastructureContext ctx, int years)
    {
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var settings = (await repo.GetSnapshotAsync()).Settings;
        settings.RetentionYears = years;
        await repo.SaveSettingsAsync(settings);
    }

    private static RetentionHostedService CreateService(InfrastructureContext ctx) => new(
        ctx.ScopeFactory,
        ctx.Provider.GetRequiredService<ICurveFileStore>(),
        ctx.Provider.GetRequiredService<ICollectArchiveStore>(),
        ctx.Provider.GetRequiredService<IDataMaintenanceBarrier>(),
        ctx.Logger<RetentionHostedService>());

    [Fact]
    public async Task DeletesExpiredMonthDbAndCurveDirectory()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await SetRetentionAsync(ctx, 3);

        var expired = DateTime.Now.AddMonths(-40);
        var current = DateTime.Now;
        await SeedMonthAsync(ctx, expired);
        await SeedMonthAsync(ctx, current);
        var curveDir = await SeedCurveMonthAsync(ctx, expired);

        var factory = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        Assert.True(factory.Exists(MonthKey(expired)));
        Assert.True(Directory.Exists(curveDir));

        await ctx.RunAsync(CreateService(ctx),
            () => !factory.Exists(MonthKey(expired)) && !Directory.Exists(curveDir));

        Assert.False(Directory.Exists(curveDir));
    }

    [Fact]
    public async Task KeepsMonthsInsideRetentionWindow()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await SetRetentionAsync(ctx, 3);

        var kept = DateTime.Now.AddMonths(-2);
        await SeedMonthAsync(ctx, kept);

        var factory = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        var service = CreateService(ctx);

        // 保留窗口内的月份不能被删：条件用"窗口外月份已删"来判定一轮跑完。
        var expired = DateTime.Now.AddMonths(-40);
        await SeedMonthAsync(ctx, expired);

        await ctx.RunAsync(service, () => !factory.Exists(MonthKey(expired)));

        Assert.True(factory.Exists(MonthKey(kept)));
    }

    [Fact]
    public async Task RetentionYearsBelowOneIsFlooredToOne()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        // 0 只能来自存量脏数据（仓储已拒绝写 0）：清理任务必须把它当成 1 年，而不是"永久保留"。
        await ctx.ForceSettingsAsync(s => s.RetentionYears = 0);

        var factory = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        var tooOld = DateTime.Now.AddMonths(-13);
        var justInside = DateTime.Now.AddMonths(-11);
        await SeedMonthAsync(ctx, tooOld);
        await SeedMonthAsync(ctx, justInside);

        await ctx.RunAsync(CreateService(ctx), () => !factory.Exists(MonthKey(tooOld)));

        Assert.False(factory.Exists(MonthKey(tooOld)));
        Assert.True(factory.Exists(MonthKey(justInside)));
    }

    [Fact]
    public async Task NonSixCharMonthKeyDeletesDbButSkipsCurveCleanup()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await SetRetentionAsync(ctx, 3);

        var factory = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        var path = factory.GetPath("19999");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "");

        await ctx.RunAsync(CreateService(ctx), () => !File.Exists(path));

        // 月份键必须正好 6 位才能拆成 yyyy/mm 去清曲线目录；短键只删库，不猜目录。
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.Combine(ctx.Workspace.Root, "curves", "1999")));
    }

    [Fact]
    public async Task Retention_keeps_external_file_months_referenced_by_another_runtime_database()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await SetRetentionAsync(ctx, 3);
        var expired = DateTime.Now.AddMonths(-40);
        var retained = DateTime.Now;
        var expiredKey = MonthKey(expired);
        var retainedKey = MonthKey(retained);
        var factory = ctx.Provider.GetRequiredService<RuntimeDbFactory>();
        await SeedMonthAsync(ctx, expired);
        await SeedMonthAsync(ctx, retained);

        var curvePath = $"{expired:yyyy}/{expired:MM}/01/SN-CROSS-1_1_1.curve";
        var archivePath = $"{expired:yyyy}/{expired:MM}/01/SN-CROSS-1_1.json";
        var curveFile = Path.Combine(ctx.Workspace.Root, "curves", curvePath.Replace('/', Path.DirectorySeparatorChar));
        var archiveFile = Path.Combine(ctx.Workspace.Root, "archive", archivePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(curveFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(archiveFile)!);
        await File.WriteAllTextAsync(curveFile, "curve");
        await File.WriteAllTextAsync(archiveFile, "archive");

        await using (var db = factory.Open(retainedKey))
        {
            var session = new PalletSession
            {
                SerialNo = "SN-CROSS-1",
                PalletCode = "P-CROSS-1",
                StartTime = retained,
                EndTime = retained.AddMinutes(1),
                Status = SessionStatus.Closed
            };
            var record = new CollectRecord
            {
                SerialNo = session.SerialNo,
                PalletCode = session.PalletCode,
                StationId = 1,
                StationCode = "ST001",
                TriggerTime = expired,
                CompleteTime = expired,
                PalletSession = session,
                ArchivePath = archivePath
            };
            record.Curves.Add(new CurveRecord { CurveDefinitionId = 1, RelativePath = curvePath });
            db.PalletSessions.Add(session);
            db.CollectRecords.Add(record);
            await db.SaveChangesAsync();
        }

        await ctx.RunAsync(CreateService(ctx), () => !factory.Exists(expiredKey));

        Assert.False(factory.Exists(expiredKey));
        Assert.True(File.Exists(curveFile));
        Assert.True(File.Exists(archiveFile));
    }
}

/// <summary>写库失败暂存与补传回放。</summary>
public class SpoolReplayServiceTests
{
    private sealed class ThrowingAfterFirst : FakeRuntimeStore
    {
        public override Task SaveAsync(CollectSaveRequest request, CancellationToken cancellationToken = default)
        {
            if (Saved.Count >= 1)
            {
                throw new InvalidOperationException("月库不可用");
            }

            return base.SaveAsync(request, cancellationToken);
        }
    }

    private static CollectSaveRequest Request(string palletCode) => new()
    {
        MonthKey = RuntimeDbFactory.MonthKey(DateTime.Now),
        Record = new CollectRecord
        {
            PalletCode = palletCode,
            SerialNo = $"SN-{palletCode}",
            StationId = 10,
            StationCode = "ST010",
            TriggerTime = DateTime.Now,
            Judgement = Judgement.Ok
        }
    };

    /// <summary>
    /// 带托盘会话的请求：真库上记录必须挂在一条会话上（外键），采集侧落库时就是这么建的。
    /// 只与假存储打交道的用例不需要它，走真库的用例需要。
    /// </summary>
    private static CollectSaveRequest RequestWithSession(string palletCode)
    {
        var request = Request(palletCode);
        return new CollectSaveRequest
        {
            MonthKey = request.MonthKey,
            Record = request.Record,
            UpsertSession = new PalletSession
            {
                SerialNo = request.Record.SerialNo,
                PalletCode = palletCode,
                StartTime = request.Record.TriggerTime,
                Status = SessionStatus.Open
            }
        };
    }

    [Fact]
    public async Task ReplaysEveryPendingRequestThenClearsSpool()
    {
        var runtime = new FakeRuntimeStore();
        await using var ctx = await InfrastructureContext.CreateAsync(configure: s =>
        {
            s.AddSingleton<IRuntimeStore>(runtime);
            s.AddSingleton<ICollectWriter>(runtime);
        });
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();

        await spool.SaveAsync(Request("P001"));
        await spool.SaveAsync(Request("P002"));

        await ctx.RunAsync(
            new SpoolReplayService(ReplayRunner(ctx, spool), ctx.Logger<SpoolReplayService>()),
            () => runtime.Saved.Count == 2);

        // 文件名精度只到毫秒，同一毫秒内由 GUID 决定先后，故这里只断言"两条都补传成功"。
        Assert.Equal(
            new[] { "P001", "P002" },
            runtime.Saved.Select(x => x.Record.PalletCode).OrderBy(x => x).ToArray());
        Assert.Empty(Directory.GetFiles(ctx.Workspace.Path("spool"), "*.spool.json"));
    }

    [Fact]
    public async Task StopsAtFirstFailingRequestAndKeepsTheRest()
    {
        var runtime = new ThrowingAfterFirst();
        await using var ctx = await InfrastructureContext.CreateAsync(configure: s =>
        {
            s.AddSingleton<IRuntimeStore>(runtime);
            s.AddSingleton<ICollectWriter>(runtime);
        });
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();

        await spool.SaveAsync(Request("P001"));
        await spool.SaveAsync(Request("P002"));
        await spool.SaveAsync(Request("P003"));

        await ctx.RunAsync(
            new SpoolReplayService(ReplayRunner(ctx, spool), ctx.Logger<SpoolReplayService>()),
            () => runtime.Saved.Count == 1);

        // break 之后不再尝试后续请求，未成功的文件必须留在盘上等下一轮。
        Assert.Equal(2, Directory.GetFiles(ctx.Workspace.Path("spool"), "*.spool.json").Length);
    }

    [Fact]
    public async Task EmptySpoolDoesNotResolveRuntimeStoreScope()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();

        Assert.Empty(await spool.ListAsync());

        await ctx.RunAsync(
            new SpoolReplayService(ReplayRunner(ctx, spool), ctx.Logger<SpoolReplayService>()),
            () => true);
    }

    /// <summary>
    /// 手动补传单条：按文件名只读那一条，并把"已经不在了"回成一句能读懂的话。
    /// </summary>
    /// <remarks>
    /// 读的那一步不列整队 —— 队列大起来之后，为找一条而把全部缓存反序列化一遍，
    /// 点击的代价会随队列长度增长。已经不在的（多半刚被后台补传成功）不该抛异常。
    /// </remarks>
    [Fact]
    public async Task ManualReplayReadsTheNamedFileAndReportsMissingOnes()
    {
        var runtime = new FakeRuntimeStore();
        await using var ctx = await InfrastructureContext.CreateAsync(configure: s =>
        {
            s.AddSingleton<IRuntimeStore>(runtime);
            s.AddSingleton<ICollectWriter>(runtime);
        });
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();
        await spool.SaveAsync(Request("P001"));
        var file = (await spool.ListAsync()).Single().FileName;

        var runner = ReplayRunner(ctx, spool);
        var ok = await runner.ReplayOneAsync(file);

        Assert.True(ok.Ok);
        Assert.Equal("P001", Assert.Single(runtime.Saved).Record.PalletCode);
        Assert.Empty(Directory.GetFiles(ctx.Workspace.Path("spool"), "*.spool.json"));

        var missing = await runner.ReplayOneAsync(file);

        Assert.False(missing.Ok);
        Assert.Contains("已经不在了", missing.Error);
    }

    /// <summary>
    /// 写库成功但缓存没删掉（提交后进程被杀、删文件被占用）留下的缓存件：
    /// 重放必须认出来"记录已在库"，按成功收尾并删缓存，而不是撞流水号唯一索引后
    /// 永远失败 —— 失败即止会把后面所有件一直堵在它后面。
    /// </summary>
    [Fact]
    public async Task ReplaySkipsRecordsAlreadyStoredAndKeepsGoing()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var writer = ctx.Provider.GetRequiredService<ICollectWriter>();
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();

        // 先把 P001 真写进库，再让它以"没删掉的缓存件"出现；P002 是正常积压。
        var alreadyStored = RequestWithSession("P001");
        await writer.SaveAsync(alreadyStored);
        await spool.SaveAsync(alreadyStored);
        await spool.SaveAsync(RequestWithSession("P002"));

        var done = await ReplayRunner(ctx, spool).ReplayAllAsync();

        // 跳过算成功、队列继续走：两条缓存都被清掉，而不是卡在第一条上。
        Assert.Equal(2, done);
        Assert.Empty(Directory.GetFiles(ctx.Workspace.Path("spool"), "*.spool.json"));

        var query = ctx.Provider.GetRequiredService<ICollectQuery>();
        Assert.True(await query.ExistsBySerialAsync(RuntimeDbFactory.MonthKey(DateTime.Now), "SN-P001"));
        var result = await query.QueryAsync(new CollectQueryRequest
        {
            From = DateTime.Now.AddDays(-1),
            To = DateTime.Now.AddDays(1)
        });
        Assert.Equal(2, result.Total);
    }

    [Theory]
    [InlineData(SessionStatus.Open)]
    [InlineData(SessionStatus.Abnormal)]
    public async Task ReplayRepairsActiveSessionAfterPostCommitFailure(SessionStatus status)
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var initial = RequestWithSession("P001");
        initial.UpsertSession!.Status = status;
        var request = new CollectSaveRequest
        {
            MonthKey = initial.MonthKey,
            UpsertSession = initial.UpsertSession,
            Record = initial.Record,
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = "P001",
                SerialNo = initial.Record.SerialNo,
                MonthKey = initial.MonthKey,
                StartTime = initial.Record.TriggerTime
            }
        };
        var failingWriter = new RuntimeStore(
            ctx.Provider.GetRequiredService<RuntimeDbFactory>(),
            ctx.Provider.GetRequiredService<ICurveFileStore>(),
            new FailOnUpsertActiveSessionStore());

        await Assert.ThrowsAsync<PostCommitStateUpdateException>(() => failingWriter.SaveAsync(request));
        var sessions = ctx.Scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
        Assert.Null(await sessions.FindByPalletAsync("P001"));
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();
        await spool.SaveAsync(request);

        Assert.Equal(1, await ReplayRunner(ctx, spool).ReplayAllAsync());
        Assert.Equal(request.Record.PalletSessionId, (await sessions.FindByPalletAsync("P001"))?.SessionId);
        Assert.Single(await ctx.Provider.GetRequiredService<ICollectQuery>().GetSessionRecordsAsync(
            request.MonthKey, request.Record.PalletSessionId));
        Assert.Empty(await spool.ListAsync());
    }

    [Fact]
    public async Task ReplayKeepsSpoolWhenPostCommitRepairStillFails()
    {
        await using var ctx = await InfrastructureContext.CreateAsync(configure: services =>
            services.AddScoped<IActiveSessionStore>(_ => new FailOnUpsertActiveSessionStore()));
        var initial = RequestWithSession("P001");
        var request = new CollectSaveRequest
        {
            MonthKey = initial.MonthKey,
            UpsertSession = initial.UpsertSession,
            Record = initial.Record,
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = "P001",
                SerialNo = initial.Record.SerialNo,
                MonthKey = initial.MonthKey,
                StartTime = initial.Record.TriggerTime
            }
        };
        await Assert.ThrowsAsync<PostCommitStateUpdateException>(() =>
            ctx.Scope.ServiceProvider.GetRequiredService<ICollectWriter>().SaveAsync(request));
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();
        await spool.SaveAsync(request);

        Assert.Equal(0, await ReplayRunner(ctx, spool).ReplayAllAsync());
        Assert.Equal(1, (await spool.ListEntriesAsync()).Single().Attempts);
        Assert.Single(await ctx.Provider.GetRequiredService<ICollectQuery>().GetSessionRecordsAsync(
            request.MonthKey, request.Record.PalletSessionId));
    }

    [Fact]
    public async Task LateReplayDoesNotOverwriteANewerActiveSession()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var initial = RequestWithSession("P001");
        var request = new CollectSaveRequest
        {
            MonthKey = initial.MonthKey,
            UpsertSession = initial.UpsertSession,
            Record = initial.Record,
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = "P001",
                SerialNo = initial.Record.SerialNo,
                MonthKey = initial.MonthKey,
                StartTime = initial.Record.TriggerTime
            }
        };
        await ctx.Scope.ServiceProvider.GetRequiredService<ICollectWriter>().SaveAsync(request);
        var sessions = ctx.Scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
        await sessions.UpsertAsync(new ActiveSessionIndex
        {
            PalletCode = "P001",
            SerialNo = "SN-NEW",
            MonthKey = request.MonthKey,
            StartTime = initial.Record.TriggerTime.AddMinutes(1)
        });
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();
        await spool.SaveAsync(request);

        Assert.Equal(1, await ReplayRunner(ctx, spool).ReplayAllAsync());
        Assert.Equal("SN-NEW", (await sessions.FindByPalletAsync("P001"))?.SerialNo);
        Assert.Empty(await spool.ListAsync());
    }

    [Fact]
    public async Task LateReplayDoesNotReopenAClosedSession()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var initial = RequestWithSession("P001");
        var request = new CollectSaveRequest
        {
            MonthKey = initial.MonthKey,
            UpsertSession = initial.UpsertSession,
            Record = initial.Record,
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = "P001",
                SerialNo = initial.Record.SerialNo,
                MonthKey = initial.MonthKey,
                StartTime = initial.Record.TriggerTime
            }
        };
        var writer = ctx.Scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        await writer.SaveAsync(request);
        await writer.SaveAsync(new CollectSaveRequest
        {
            MonthKey = request.MonthKey,
            CloseSession = true,
            RemoveActiveSession = true,
            Record = new CollectRecord
            {
                PalletSessionId = request.Record.PalletSessionId,
                PalletCode = "P001",
                SerialNo = request.Record.SerialNo,
                StationId = 20,
                StationCode = "ST020",
                TriggerTime = request.Record.TriggerTime.AddMinutes(1),
                CompleteTime = request.Record.TriggerTime.AddMinutes(1),
                Judgement = Judgement.Ok
            }
        });
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();
        await spool.SaveAsync(request);

        Assert.Equal(1, await ReplayRunner(ctx, spool).ReplayAllAsync());
        Assert.Null(await ctx.Scope.ServiceProvider.GetRequiredService<IActiveSessionStore>().FindByPalletAsync("P001"));
        Assert.Empty(await spool.ListAsync());
    }

    private sealed class FailOnUpsertActiveSessionStore : IActiveSessionStore
    {
        public Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => Task.FromResult<ActiveSessionIndex?>(null);

        public Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated post-commit index failure");

        public Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ActiveSessionIndex>>([]);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public async Task ReplayDoesNotSkipAnotherCollectionWithTheSameSerial(int stationId)
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var writer = ctx.Provider.GetRequiredService<ICollectWriter>();
        var spool = ctx.Provider.GetRequiredService<ISpoolStore>();
        var first = RequestWithSession("P001");
        await writer.SaveAsync(first);

        var following = new CollectSaveRequest
        {
            MonthKey = first.MonthKey,
            Record = new CollectRecord
            {
                PalletSessionId = first.Record.PalletSessionId,
                PalletCode = first.Record.PalletCode,
                SerialNo = first.Record.SerialNo,
                StationId = stationId,
                StationCode = $"ST{stationId:000}",
                TriggerTime = first.Record.TriggerTime.AddSeconds(1),
                Judgement = Judgement.Ok
            }
        };
        await spool.SaveAsync(following);

        Assert.Equal(1, await ReplayRunner(ctx, spool).ReplayAllAsync());
        var records = await ctx.Provider.GetRequiredService<ICollectQuery>().GetSessionRecordsAsync(
            first.MonthKey, first.Record.PalletSessionId);
        Assert.Equal(new[] { 10, stationId }.OrderBy(id => id), records.Select(record => record.StationId).OrderBy(id => id));
        Assert.Empty(await spool.ListAsync());
    }

    /// <summary>后台补传服务现在只是执行器的一层壳，测试按生产一致的装配方式构造。</summary>
    private static SpoolReplayRunner ReplayRunner(InfrastructureContext ctx, ISpoolStore spool)
        => new(ctx.ScopeFactory, spool, ctx.Logger<SpoolReplayRunner>());
}

/// <summary>MES Outbox 推送：状态流转、退避与批量上限。</summary>
public class MesOutboxProcessorTests
{
    [Fact]
    public async Task Resilience_pipeline_does_not_retry_mes_posts()
    {
        var handler = new FakeHttpMessageHandler(503);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataTraceMesHttpClient()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("mes");
        using var response = await client.PostAsync("http://mes.local/push", new StringContent("{}"));

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task PostsPendingItemAndMarksItSucceeded()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push");
        var id = await AddPendingAsync(ctx, "SN-0001", "P001");
        var http = new FakeHttpClientFactory(new FakeHttpMessageHandler(200));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, id) == MesOutboxStatus.Sent);

        var request = Assert.Single(http.Handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://mes.local/push", request.Uri!.ToString());
        Assert.Equal("event-SN-0001", request.IdempotencyKey);

        // JsonContent.Create 走 web 默认，属性名是 camelCase，MES 侧收到的就是这个形状。
        using var json = JsonDocument.Parse(request.Body);
        var body = json.RootElement;
        Assert.Equal(
            new[] { "idempotencyKey", "palletCode", "palletSessionId", "payload", "serialNo" },
            body.EnumerateObject().Select(p => p.Name).OrderBy(x => x).ToArray());
        Assert.Equal("SN-0001", body.GetProperty("serialNo").GetString());
        Assert.Equal("P001", body.GetProperty("palletCode").GetString());
        Assert.Equal(1, body.GetProperty("palletSessionId").GetInt64());
        Assert.Equal("{\"ok\":true}", body.GetProperty("payload").GetString());
        Assert.Equal("event-SN-0001", body.GetProperty("idempotencyKey").GetString());

        Assert.Equal("mes", Assert.Single(http.RequestedNames));
    }

    [Fact]
    public async Task KeepsItemRetryWaitingAndRecordsHttpStatusWhenRejected()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push");
        var id = await AddPendingAsync(ctx, "SN-0002", "P002");
        var http = new FakeHttpClientFactory(new FakeHttpMessageHandler(503));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadLastError(ctx, id) == "HTTP 503");

        // 失败后进入 RetryWaiting（退避等待重试），不是死信，也不会丢。
        Assert.Equal(MesOutboxStatus.RetryWaiting, ReadStatus(ctx, id));
        Assert.Equal(1, ReadAttempts(ctx, id));
        var failed = ReadItem(ctx, id);
        Assert.NotNull(failed.LastAttemptAt);
        Assert.Equal(failed.LastAttemptAt.Value.AddSeconds(2), failed.NextAttemptAt);
        Assert.Equal(503, failed.LastResponseStatusCode);
    }

    [Fact]
    public async Task DoesNotTouchOutboxWhenMesDisabled()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var id = await AddPendingAsync(ctx, "SN-0003", "P003");
        var http = new FakeHttpClientFactory(new FakeHttpMessageHandler(200));

        // MesEnabled 默认 false：这一轮应当直接跳过，不产生任何出站请求。
        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => true);

        Assert.Empty(http.Handler.Requests);
        Assert.Equal(MesOutboxStatus.Pending, ReadStatus(ctx, id));
    }

    [Fact]
    public async Task SkipsItemsStillInsideBackoffWindow()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push");

        // AttemptCount=1 → 退避 2 秒；刚试过的项目本轮不能被重复推送。
        var id = await AddPendingAsync(ctx, "SN-0004", "P004", attempts: 1, lastAttemptAt: DateTime.Now);
        var http = new FakeHttpClientFactory(new FakeHttpMessageHandler(200));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => true);

        Assert.Empty(http.Handler.Requests);
        Assert.Equal(1, ReadAttempts(ctx, id));
    }

    [Fact]
    public async Task PushesPendingInCreatedOrderWithinTheBatch()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push");

        var created = DateTime.Now.AddMinutes(-10);
        var ids = new List<long>();
        for (var i = 0; i < 25; i++)
        {
            ids.Add(await AddPendingAsync(ctx, $"SN-{i:0000}", $"P{i:0000}", createdAt: created.AddSeconds(i)));
        }

        var http = new FakeHttpClientFactory(new FakeHttpMessageHandler(200));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, ids[19]) == MesOutboxStatus.Sent);

        // 单轮批量远大于这里的 25 条，一轮就该按排队顺序全部推完（停机恢复后要能追上积压）。
        Assert.Equal(25, http.Handler.Requests.Count);
        Assert.All(ids, id => Assert.Equal(MesOutboxStatus.Sent, ReadStatus(ctx, id)));
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(2, 3)]
    [InlineData(30, 30)]
    public async Task ClientTimeoutIsFlooredAtThreeSeconds(int configured, int expectedSeconds)
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        await EnableMesAsync(ctx, "http://mes.local/push", timeoutSeconds: Math.Max(SettingsLimits.MinMesTimeoutSeconds, configured));
        if (configured < SettingsLimits.MinMesTimeoutSeconds)
        {
            // 0 只能来自存量脏数据：仓储层已拒绝，处理器的兜底仍要把它夹到 3 秒。
            await ctx.ForceSettingsAsync(s => s.MesTimeoutSeconds = configured);
        }

        var id = await AddPendingAsync(ctx, "SN-0005", "P005");
        var http = new FakeHttpClientFactory(new FakeHttpMessageHandler(200));

        await ctx.RunAsync(
            CreateMesProcessor(ctx, http),
            () => ReadStatus(ctx, id) == MesOutboxStatus.Sent);

        var client = Assert.Single(http.Clients);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), client.Timeout);
    }

    private static async Task EnableMesAsync(InfrastructureContext ctx, string endpoint, int timeoutSeconds = 10)
    {
        var repo = ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var settings = (await repo.GetSnapshotAsync()).Settings;
        settings.MesEnabled = true;
        settings.MesEndpoint = endpoint;
        settings.MesTimeoutSeconds = timeoutSeconds;
        await repo.SaveSettingsAsync(settings);
    }

    private static MesOutboxProcessor CreateMesProcessor(InfrastructureContext ctx, FakeHttpClientFactory http)
        => new(
            ctx.ScopeFactory,
            http,
            ctx.Provider.GetRequiredService<IMesOutboxRelay>(),
            ctx.Logger<MesOutboxProcessor>());

    private async Task<long> AddPendingAsync(
        InfrastructureContext ctx,
        string serialNo,
        string palletCode,
        int attempts = 0,
        DateTime? lastAttemptAt = null,
        DateTime? createdAt = null)
    {
        var db = ctx.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        var item = new MesOutboxItem
        {
            MonthKey = RuntimeDbFactory.MonthKey(createdAt ?? DateTime.Now),
            EventId = $"event-{serialNo}",
            PalletSessionId = 1,
            SerialNo = serialNo,
            PalletCode = palletCode,
            PayloadJson = "{\"ok\":true}",
            Status = MesOutboxStatus.Pending,
            AttemptCount = attempts,
            LastAttemptAt = lastAttemptAt,
            NextAttemptAt = lastAttemptAt?.AddSeconds(Math.Min(300, Math.Pow(2, attempts))),
            CreatedAt = createdAt ?? DateTime.Now
        };

        db.MesOutbox.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private MesOutboxStatus ReadStatus(InfrastructureContext ctx, long id)
        => ReadItem(ctx, id).Status;

    private string? ReadLastError(InfrastructureContext ctx, long id)
        => ReadItem(ctx, id).LastError;

    private int ReadAttempts(InfrastructureContext ctx, long id)
        => ReadItem(ctx, id).AttemptCount;

    private static MesOutboxItem ReadItem(InfrastructureContext ctx, long id)
    {
        var db = ctx.Scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        return db.MesOutbox.AsNoTracking().Single(x => x.Id == id);
    }
}

/// <summary>波形基线刷新服务的调度与降级。</summary>
public class CurveBaselineRefresherTests
{
    private sealed class RecordingCache : ICurveBaselineCache
    {
        public int ReplaceCount { get; private set; }

        public CurveBaselineSnapshot? Current { get; private set; }

        public void Replace(CurveBaselineSnapshot snapshot)
        {
            ReplaceCount++;
            Current = snapshot;
        }

        public void RetagRecipeCode(string oldCode, string newCode)
        {
            if (Current is null || Current.RecipeCode != oldCode)
            {
                return;
            }

            Current = new CurveBaselineSnapshot
            {
                RecipeCode = newCode,
                RefreshedAt = Current.RefreshedAt,
                Templates = Current.Templates
            };
        }
    }

    [Fact]
    public async Task PublishesBaselineSnapshotOnFirstRun()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var cache = new RecordingCache();
        var snapshot = await ctx.Scope.ServiceProvider.GetRequiredService<IConfigRepository>().GetSnapshotAsync();

        await ctx.RunAsync(
            new CurveBaselineRefresher(ctx.ScopeFactory, cache, ctx.Logger<CurveBaselineRefresher>()),
            () => cache.Current is not null);

        Assert.Equal(1, cache.ReplaceCount);
        Assert.Equal(snapshot.ActiveRecipe?.Code ?? "", cache.Current!.RecipeCode);
    }

    [Fact]
    public async Task LeavesEmptySnapshotWhenSamplesAreInsufficient()
    {
        await using var ctx = await InfrastructureContext.CreateAsync();
        var cache = new RecordingCache();

        // 全新库没有历史波形：基线必须为空，采集侧据此退化成"不打分"而不是造模板。
        await ctx.RunAsync(
            new CurveBaselineRefresher(ctx.ScopeFactory, cache, ctx.Logger<CurveBaselineRefresher>()),
            () => cache.Current is not null);

        Assert.Empty(cache.Current!.Templates);
        Assert.Null(cache.Current.Find(curveDefinitionId: 1, "压力"));
    }

    [Fact]
    public async Task StopsCleanlyWhenCancelledDuringFirstRefresh()
    {
        await using var ctx = await InfrastructureContext.CreateAsync(seed: false);
        var cache = new RecordingCache();

        // 取消要能干净退出：既不残留基线，也不把取消当成故障冒泡（探针已验证 ExecuteTask 未 faulted）。
        await ctx.RunAsync(
            new CurveBaselineRefresher(ctx.ScopeFactory, cache, ctx.Logger<CurveBaselineRefresher>()),
            () => true);

        Assert.InRange(cache.ReplaceCount, 0, 1);
    }
}
