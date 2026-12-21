using System.Diagnostics;
using System.Runtime.InteropServices;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Contracts;
using DataTrace.Infrastructure.Backup;
using DataTrace.Web.Options;
using Microsoft.Extensions.Options;

namespace DataTrace.Web.Services;

/// <summary>管理员诊断：进程与运行环境。</summary>
public sealed record ProcessDiagnostics(
    int Pid,
    string MachineName,
    string OsDescription,
    string FrameworkDescription,
    DateTime StartedAt,
    double WorkingSetMb,
    double PrivateMemoryMb,
    int ThreadCount,
    double GcTotalMemoryMb);

/// <summary>管理员诊断：存储路径与容量（仅管理员可见）。</summary>
public sealed record StorageDiagnostics(
    string DataRoot,
    string ConfigDbPath,
    bool ConfigDbExists,
    long? ConfigDbSizeBytes,
    long? DiskFreeMb,
    string BackupDirectory,
    bool BackupEnabled);

/// <summary>管理员诊断：工站运行状态摘要。</summary>
public sealed record StationDiagnostics(
    int StationId,
    string StationCode,
    string StationName,
    int Sequence,
    string State,
    DateTime? LastCompleteTime,
    int? LastDurationMs,
    string? LastError,
    int LastWriteBackAttempts,
    bool LastWriteBackOk);

/// <summary>管理员诊断：PLC 连接状态摘要。</summary>
public sealed record PlcDiagnostics(
    int PlcConnectionId,
    string Name,
    bool Connected,
    string State,
    int FailureStreak,
    DateTime? LastOkAt,
    DateTime? CooldownUntil,
    string? LastError,
    IReadOnlyList<string> AffectedStations);

/// <summary>管理员诊断：实时运行状态与采集就绪细节。</summary>
public sealed record RuntimeDiagnostics(
    string StatusText,
    bool Ready,
    bool Recovering,
    string? Reason,
    DateTime CheckedAt,
    string? Phase,
    string? CurrentStep,
    DateTime LastCollectorAt,
    string? ActiveRecipeCode,
    string? ActiveRecipeName,
    int RecentFeedCount,
    IReadOnlyList<StationDiagnostics> Stations,
    IReadOnlyList<PlcDiagnostics> Plcs);

/// <summary>管理员诊断：采集器循环、延迟、活动任务与 PLC 通信视图。</summary>
public sealed record CollectorDiagnosticsView(
    CollectorLoopView Loop,
    RuntimeMetricSnapshot Metrics,
    IReadOnlyList<PlcTrafficView> PlcTraffic,
    IReadOnlyList<StationLatencyView> RecentStationLatencies,
    IReadOnlyList<ActiveCollectionView> ActiveCollections,
    IReadOnlyList<ActiveCollectionView> OverdueCollections,
    int CollectionMaxAgeSeconds,
    IReadOnlyList<StationIsolationView>? StationIsolations = null);

/// <summary>管理员诊断：积压、人工确认与隔离月库。</summary>
public sealed record BacklogDiagnostics(
    int SpoolCount,
    DateTime? SpoolOldestAt,
    MesOutboxSnapshot? MesOutbox,
    int ManualReviewPending,
    int QuarantinedMonths,
    IReadOnlyList<MonthQuarantineInfo> Quarantined);

/// <summary>
/// <c>/diagnostics</c> 的管理员诊断报告。只暴露运行与存储诊断信息，不包含口令、令牌、连接串或证书密码。
/// </summary>
public sealed record DiagnosticsReport(
    DateTimeOffset GeneratedAt,
    string Version,
    string Commit,
    string Environment,
    double UptimeSeconds,
    string CustomerId,
    string SiteName,
    ProcessDiagnostics Process,
    HealthReport Health,
    ReadinessReport Readiness,
    CollectorHealthSnapshot? HealthAggregator,
    RuntimeDiagnostics Runtime,
    CollectorDiagnosticsView? Collector,
    StorageDiagnostics Storage,
    BacklogDiagnostics Backlogs,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 组装管理员诊断信息。单独放在服务层，方便 <c>/diagnostics</c> JSON 接口与测试复用；
/// 可选依赖缺失时只记录警告，不让整份诊断失败。
/// </summary>
public static class DiagnosticsEndpoint
{
    public static async Task<DiagnosticsReport> BuildAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var probe = services.GetRequiredService<HealthProbe>();
        var runtime = services.GetRequiredService<IRuntimeStatusHub>();
        var paths = services.GetRequiredService<DataRootPaths>();
        var environment = services.GetRequiredService<IHostEnvironment>();
        var backupOptions = services.GetService<IOptions<BackupOptions>>()?.Value ?? new BackupOptions();
        var customer = services.GetService<IOptions<CustomerOptions>>()?.Value ?? new CustomerOptions();
        var collectorDiagnostics = services.GetService<ICollectorDiagnostics>();
        var spool = services.GetService<ISpoolStore>();
        var config = services.GetService<IConfigRepository>();
        var monthRecovery = services.GetService<IRuntimeMonthRecovery>();
        var confirmation = services.GetService<IConfirmationRecoveryService>();
        var healthAggregator = services.GetService<ICollectorHealthAggregator>();

        HealthReport health;
        try
        {
            health = await probe.CheckAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warnings.Add($"健康检查未能完成：{ex.GetType().Name}");
            health = new HealthReport(
                "unhealthy",
                BuildInfo.Version,
                BuildInfo.Commit,
                environment.EnvironmentName,
                0,
                []);
        }

        var readiness = HealthProbe.ToReadinessReport(health);
        var process = BuildProcessDiagnostics();

        var dbInfo = new FileInfo(paths.ConfigDbPath);
        var backupDirectory = backupOptions.ResolveBackupDirectory(paths.Root);
        var storage = new StorageDiagnostics(
            paths.Root,
            paths.ConfigDbPath,
            dbInfo.Exists,
            dbInfo.Exists ? dbInfo.Length : null,
            DiskSpace.FreeMegabytesOf(paths.Root),
            backupDirectory,
            backupOptions.Enabled);

        var collectionReadiness = runtime.CollectionReadiness;
        var runtimeDiagnostics = new RuntimeDiagnostics(
            collectionReadiness.StatusText,
            collectionReadiness.Ready,
            collectionReadiness.IsRecovering,
            collectionReadiness.Reason,
            collectionReadiness.CheckedAt,
            collectionReadiness.Phase.ToString(),
            collectionReadiness.CurrentStep?.ToString(),
            runtime.LastCollectorAt,
            runtime.ActiveRecipeCode,
            runtime.ActiveRecipeName,
            runtime.Recent.Count,
            runtime.Stations.Select(station => new StationDiagnostics(
                station.StationId,
                station.StationCode,
                station.StationName,
                station.Sequence,
                station.State.ToString(),
                station.LastCompleteTime,
                station.LastDurationMs,
                station.LastError,
                station.LastWriteBackAttempts,
                station.LastWriteBackOk)).ToList(),
            runtime.Plcs.Select(plc => new PlcDiagnostics(
                plc.PlcConnectionId,
                plc.Name,
                plc.Connected,
                plc.State.ToString(),
                plc.FailureStreak,
                plc.LastOkAt,
                plc.CooldownUntil,
                plc.LastError,
                plc.AffectedStations.ToList())).ToList());

        CollectorDiagnosticsView? collectorView = null;
        if (collectorDiagnostics is not null)
        {
            collectorView = new CollectorDiagnosticsView(
                collectorDiagnostics.Loop,
                collectorDiagnostics.Metrics,
                collectorDiagnostics.PlcTraffic,
                collectorDiagnostics.RecentStationLatencies,
                collectorDiagnostics.ActiveCollections,
                collectorDiagnostics.OverdueCollections,
                collectorDiagnostics.CollectionMaxAgeSeconds,
                collectorDiagnostics.StationIsolations);
        }

        var spoolBacklog = new SpoolBacklog(0, null);
        if (spool is not null)
        {
            try
            {
                spoolBacklog = await spool.DescribeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                warnings.Add($"读取补传队列失败：{ex.Message}");
            }
        }

        MesOutboxSnapshot? mesOutbox = null;
        if (config is not null)
        {
            try
            {
                mesOutbox = await config.GetMesOutboxStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                warnings.Add($"读取 MES 出站状态失败：{ex.Message}");
            }
        }

        var manualReviewPending = 0;
        if (confirmation is not null)
        {
            try
            {
                manualReviewPending = (await confirmation.ListPendingAsync(cancellationToken).ConfigureAwait(false)).Count;
            }
            catch (Exception ex)
            {
                warnings.Add($"读取人工确认队列失败：{ex.Message}");
            }
        }

        IReadOnlyList<MonthQuarantineInfo> quarantined = [];
        if (monthRecovery is not null)
        {
            try
            {
                quarantined = monthRecovery.ListQuarantined(includeRestored: false);
            }
            catch (Exception ex)
            {
                warnings.Add($"读取隔离月库失败：{ex.Message}");
            }
        }

        var backlogs = new BacklogDiagnostics(
            spoolBacklog.Count,
            spoolBacklog.OldestAt,
            mesOutbox,
            manualReviewPending,
            quarantined.Count,
            quarantined);

        return new DiagnosticsReport(
            DateTimeOffset.Now,
            BuildInfo.Version,
            BuildInfo.Commit,
            environment.EnvironmentName,
            health.UptimeSeconds,
            customer.CustomerId,
            customer.EffectiveSiteName,
            process,
            health,
            readiness,
            healthAggregator?.Current,
            runtimeDiagnostics,
            collectorView,
            storage,
            backlogs,
            warnings);
    }

    private static ProcessDiagnostics BuildProcessDiagnostics()
    {
        using var process = Process.GetCurrentProcess();
        return new ProcessDiagnostics(
            process.Id,
            Environment.MachineName,
            RuntimeInformation.OSDescription,
            RuntimeInformation.FrameworkDescription,
            process.StartTime,
            Math.Round(process.WorkingSet64 / 1024d / 1024d, 1),
            Math.Round(process.PrivateMemorySize64 / 1024d / 1024d, 1),
            process.Threads.Count,
            Math.Round(GC.GetTotalMemory(forceFullCollection: false) / 1024d / 1024d, 1));
    }
}
