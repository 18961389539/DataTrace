using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Infrastructure.Storage;
using DataTrace.Collector;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: DataTrace.CrashProbe <scenario> <isolated-data-root>");
    return 2;
}

var scenario = args[0];
var root = Path.GetFullPath(args[1]);
Directory.CreateDirectory(root);
var servicesBuilder = new ServiceCollection()
    .AddLogging()
    .AddSingleton<IHostApplicationLifetime, ProbeHostApplicationLifetime>()
    .AddDataTraceInfrastructure(root);

using var services = servicesBuilder.BuildServiceProvider(new ServiceProviderOptions
    {
        ValidateScopes = true,
        ValidateOnBuild = true
    });

await using (var seedScope = services.CreateAsyncScope())
    await seedScope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();

var triggerTime = new DateTime(2026, 10, 12, 12, 34, 56, DateTimeKind.Utc);
var month = "202610";
var request = BuildRequest(month, triggerTime);

switch (scenario)
{
    case "crash-before-commit":
        await LeaveUncommittedTransactionAsync(services.GetRequiredService<RuntimeDbFactory>(), request, "before-runtime-commit");
        break;
    case "crash-after-curve-write":
        await services.GetRequiredService<ICurveFileStore>().WriteAsync(
            triggerTime,
            request.Record.SerialNo,
            17,
            0,
            "CV1",
            new CurvePayload
            {
                PointCount = 3,
                Series = [new CurveSeriesPayload { Name = "S1", Role = SeriesRole.Y, Values = [1f, 2f, 3f] }]
            });
        await SignalAndWaitAsync("after-curve-file-written-before-runtime-commit");
        break;
    case "crash-before-index-update":
        await CommitThenFailIndexAsync(services, request);
        await SignalAndWaitAsync("after-runtime-commit-before-index-update");
        break;
    case "crash-after-commit":
        await SaveRuntimeAsync(services, request);
        await SignalAndWaitAsync("after-runtime-commit-with-pending");
        break;
    case "crash-before-device-ack":
        await SaveRuntimeAsync(services, request);
        await SignalAndWaitAsync("after-runtime-commit-before-device-ack");
        break;
    case "crash-dual-storage-failure":
        await services.GetRequiredService<IUnprovenDeviceEventStore>().RecordAsync(new UnprovenDeviceEvent(
            Guid.NewGuid().ToString("N"),
            request.Record.StationId,
            request.Record.StationCode,
            request.Record.SerialNo,
            request.Record.PalletCode,
            request.MonthKey,
            null,
            PlcRetainsUnconfirmedEvent: false,
            "月库与本地故障缓存同时失败，原始采集请求仅留在内存保护队列；掉电后无法恢复未落盘原值。",
            triggerTime,
            DateTime.Now));
        await SignalAndWaitAsync("after-dual-storage-failure-power-loss");
        break;
    case "crash-after-spool":
        await services.GetRequiredService<ISpoolStore>().SaveAsync(request);
        await SignalAndWaitAsync("after-spool-file-durable");
        break;
    case "crash-postcommit-before-spool-delete":
        await services.GetRequiredService<ISpoolStore>().SaveAsync(request);
        await SaveRuntimeAsync(services, request);
        await SignalAndWaitAsync("after-runtime-commit-before-spool-delete");
        break;
    case "verify-empty":
        await ReportStateAsync(services, request, expected: 0, replay: false);
        break;
    case "verify-curve-orphan":
        await ReportCurveOrphanAsync(services, request);
        break;
    case "verify-committed":
        await ReportStateAsync(services, request, expected: 1, replay: false);
        break;
    case "verify-pending-ack":
        await ReportStateAsync(services, request, expected: 1, replay: false);
        break;
    case "verify-index-recovered":
        await ReportIndexRecoveredAsync(services, request);
        break;
    case "verify-unproven-blocked":
        await ReportUnprovenBlockedAsync(services);
        break;
    case "recover-spool":
        await ReportStateAsync(services, request, expected: 1, replay: true);
        break;
    default:
        Console.Error.WriteLine($"unknown scenario: {scenario}");
        return 2;
}

return 0;

static CollectSaveRequest BuildRequest(string monthKey, DateTime triggerTime)
{
    var serial = "CRASHPROBE-20261012-0001";
    var pallet = "CRASHPROBE-PALLET";
    return new CollectSaveRequest
    {
        MonthKey = monthKey,
        UpsertSession = new PalletSession { SerialNo = serial, PalletCode = pallet, StartTime = triggerTime },
        Record = new CollectRecord
        {
            SerialNo = serial,
            PalletCode = pallet,
            StationId = 17,
            StationCode = "ST017",
            TriggerTime = triggerTime,
            CompleteTime = triggerTime.AddSeconds(1),
            DurationMs = 1000,
            ResultCode = 0,
            Judgement = Judgement.Ok,
            RecipeCode = "CRASHPROBE"
        }
    };
}

static async Task LeaveUncommittedTransactionAsync(RuntimeDbFactory factory, CollectSaveRequest request, string phase)
{
    await using var db = factory.Open(request.MonthKey);
    await using var transaction = await db.Database.BeginTransactionAsync();
    var session = new PalletSession
    {
        SerialNo = request.Record.SerialNo,
        PalletCode = request.Record.PalletCode,
        StartTime = request.Record.TriggerTime
    };
    db.PalletSessions.Add(session);
    await db.SaveChangesAsync();
    db.CollectRecords.Add(new CollectRecord
    {
        PalletSessionId = session.Id,
        SerialNo = request.Record.SerialNo,
        PalletCode = request.Record.PalletCode,
        StationId = request.Record.StationId,
        StationCode = request.Record.StationCode,
        TriggerTime = request.Record.TriggerTime,
        CompleteTime = request.Record.CompleteTime,
        ResultCode = request.Record.ResultCode,
        Judgement = request.Record.Judgement
    });
    await db.SaveChangesAsync();
    await SignalAndWaitAsync(phase);
}

static async Task SaveRuntimeAsync(ServiceProvider provider, CollectSaveRequest request)
{
    await using var scope = provider.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ICollectWriter>().SaveAsync(request);
}

static async Task CommitThenFailIndexAsync(ServiceProvider provider, CollectSaveRequest request)
{
    var factory = provider.GetRequiredService<RuntimeDbFactory>();
    var curves = provider.GetRequiredService<ICurveFileStore>();
    var failingSessions = new FailingActiveSessionStore();
    var store = new RuntimeStore(factory, curves, failingSessions);
    try
    {
        await store.SaveAsync(request);
    }
    catch (PostCommitStateUpdateException)
    {
        // 月库已提交、在制索引更新失败：正是硬退出前的窗口，重启后应由恢复屏障/补传修复。
    }
}

static async Task ReportCurveOrphanAsync(ServiceProvider provider, CollectSaveRequest request)
{
    await using var scope = provider.CreateAsyncScope();
    var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
    var result = await query.QueryAsync(new CollectQueryRequest
    {
        From = request.Record.TriggerTime.AddSeconds(-1),
        To = request.Record.TriggerTime.AddSeconds(2),
        SerialNo = request.Record.SerialNo,
        Take = 10
    });
    var paths = provider.GetRequiredService<DataTrace.Infrastructure.Backup.DataRootPaths>();
    var curveFiles = Directory.Exists(paths.CurvesDirectory)
        ? Directory.EnumerateFiles(paths.CurvesDirectory, "*", SearchOption.AllDirectories).Count()
        : 0;
    if (result.Total != 0 || curveFiles == 0)
        throw new InvalidOperationException($"Curve orphan state mismatch: records={result.Total}, curveFiles={curveFiles}");
    Console.WriteLine($"VERIFIED|records={result.Total}|curveFiles={curveFiles}");
}

static async Task ReportIndexRecoveredAsync(ServiceProvider provider, CollectSaveRequest request)
{
    var status = new RuntimeStatusHub();
    var barrier = new CollectionRecoveryBarrier(
        provider.GetRequiredService<IServiceScopeFactory>(),
        status,
        provider.GetRequiredService<ILogger<CollectionRecoveryBarrier>>());
    var report = await barrier.RunAsync(new AlwaysOkPlcProbe());
    if (!report.IsReady)
        throw new InvalidOperationException($"Recovery barrier blocked: {report.Summary}");

    await using var scope = provider.CreateAsyncScope();
    var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
    var result = await query.QueryAsync(new CollectQueryRequest
    {
        From = request.Record.TriggerTime.AddSeconds(-1),
        To = request.Record.TriggerTime.AddSeconds(2),
        SerialNo = request.Record.SerialNo,
        Take = 10
    });
    var active = await scope.ServiceProvider.GetRequiredService<IActiveSessionStore>()
        .FindByPalletAsync(request.Record.PalletCode);
    var pending = await scope.ServiceProvider.GetRequiredService<IPendingWriteBackStore>().ListUnconfirmedAsync();
    if (result.Total != 1 || active is null || pending.Count != 1)
        throw new InvalidOperationException($"Index recovery mismatch: records={result.Total}, active={active is not null}, pending={pending.Count}");
    Console.WriteLine($"VERIFIED|records={result.Total}|active={active is not null}|pending={pending.Count}");
}

static async Task ReportUnprovenBlockedAsync(ServiceProvider provider)
{
    var status = new RuntimeStatusHub();
    var barrier = new CollectionRecoveryBarrier(
        provider.GetRequiredService<IServiceScopeFactory>(),
        status,
        provider.GetRequiredService<ILogger<CollectionRecoveryBarrier>>());
    var report = await barrier.RunAsync(new AlwaysOkPlcProbe());
    if (report.IsReady || report.Summary is null || !report.Summary.Contains("无法证明的设备事件"))
        throw new InvalidOperationException($"Unproven event did not block recovery: ready={report.IsReady}, summary={report.Summary}");
    var unproven = await provider.GetRequiredService<IUnprovenDeviceEventStore>().ListAsync();
    if (unproven.Count != 1 || unproven[0].Resolved)
        throw new InvalidOperationException($"Unproven event state mismatch: count={unproven.Count}");
    Console.WriteLine($"VERIFIED|blocked=true|unproven={unproven.Count}|requirement={unproven[0].ReviewRequirement}");
}

static async Task ReportStateAsync(ServiceProvider provider, CollectSaveRequest request, int expected, bool replay)
{
    var replayed = 0;
    if (replay)
    {
        var spool = provider.GetRequiredService<ISpoolStore>();
        var runner = new SpoolReplayRunner(provider.GetRequiredService<IServiceScopeFactory>(), spool,
            provider.GetRequiredService<ILogger<SpoolReplayRunner>>());
        replayed = await runner.ReplayAllAsync();
    }

    await using var scope = provider.CreateAsyncScope();
    var query = scope.ServiceProvider.GetRequiredService<ICollectQuery>();
    var result = await query.QueryAsync(new CollectQueryRequest
    {
        From = request.Record.TriggerTime.AddSeconds(-1),
        To = request.Record.TriggerTime.AddSeconds(2),
        SerialNo = request.Record.SerialNo,
        Take = 10
    });
    var pending = await scope.ServiceProvider.GetRequiredService<IPendingWriteBackStore>().ListUnconfirmedAsync();
    var spoolCount = (await provider.GetRequiredService<ISpoolStore>().ListAsync()).Count;
    if (result.Total != expected || pending.Count != expected || (replay && spoolCount != 0))
        throw new InvalidOperationException($"Recovery state mismatch: records={result.Total}, pending={pending.Count}, spool={spoolCount}, expected={expected}");

    Console.WriteLine($"VERIFIED|records={result.Total}|pending={pending.Count}|spool={spoolCount}|replayed={replayed}");
}

static async Task SignalAndWaitAsync(string phase)
{
    Console.WriteLine($"READY|{phase}");
    Console.Out.Flush();
    _ = await Console.In.ReadLineAsync();
}

sealed class FailingActiveSessionStore : IActiveSessionStore
{
    public Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
        => throw new IOException("active session index unavailable");
    public Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default)
        => throw new IOException("active session index unavailable");
    public Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
        => throw new IOException("active session index unavailable");
    public Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default)
        => throw new IOException("active session index unavailable");
}

sealed class AlwaysOkPlcProbe : IRecoveryPlcProbe
{
    public Task<RecoveryStepResult> ConfirmCurrentStateAsync(AppConfigurationSnapshot snapshot, CancellationToken cancellationToken = default)
        => Task.FromResult(RecoveryStepResult.Success(RecoveryStep.ConfirmPlcState, "PLC 状态正常"));
}

sealed class ProbeHostApplicationLifetime : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => CancellationToken.None;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() { }
}
