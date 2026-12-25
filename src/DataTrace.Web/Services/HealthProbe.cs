using System.Data;
using System.Diagnostics;
using DataTrace.Application.Backup;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Constants;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Web.Services;

/// <summary>单个健康项的结论。<paramref name="Detail"/> 只放给人看的一句话，不回显安装路径。</summary>
public sealed record HealthCheck(string Name, bool Healthy, string Detail);

/// <summary>
/// 探活报告。<c>Status</c> 为 <c>healthy</c> / <c>unhealthy</c>，供守护进程与监控系统直接判读。
/// </summary>
public sealed record HealthReport(
    string Status,
    string Version,
    string Commit,
    string Environment,
    double UptimeSeconds,
    IReadOnlyList<HealthCheck> Checks);

/// <summary>进程存活报告（<c>/livez</c>）：不访问数据库、磁盘或采集状态，只要进程能响应即为 alive。</summary>
public sealed record LivenessReport(
    string Status,
    bool Alive,
    string Version,
    string Commit,
    string Environment,
    double UptimeSeconds);

/// <summary>
/// 采集就绪报告（<c>/readyz</c>）：只回答"现在是否可以接受采集"，
/// 仅包含配置库、数据目录、磁盘空间、采集器心跳与启动恢复屏障，不把工站故障或数据新鲜度当作未就绪。
/// </summary>
public sealed record ReadinessReport(
    string Status,
    bool Ready,
    string Version,
    string Commit,
    string Environment,
    double UptimeSeconds,
    string? Reason,
    IReadOnlyList<HealthCheck> Checks);

/// <summary>
/// <c>/healthz</c> 的判据：只回答"现在能不能干活"，不查业务数据。
/// </summary>
/// <remarks>
/// 独立检查，任何一项失败即视为不健康：
/// <list type="bullet">
/// <item><c>config-db</c>：配置库连得上、读得动。</item>
/// <item><c>data-root</c> / <c>runtime-dir</c>：数据盘可写 —— 装到 Program Files 下、或数据盘掉线时，
/// 采集会在落库那一步才炸，探活要能提前发现。</item>
/// <item><c>disk-free</c>：数据盘还剩多少。可写只说明"此刻写得进去"，不说明"还能写多久"，
/// 而按月分库 + 曲线文件 + 归档是持续吃盘的。</item>
/// <item><c>collector</c>：采集器主循环的心跳还新鲜。心跳停了意味着 PLC 扫描不再推进，
/// 界面看起来一切正常但数据早就停更了。</item>
/// <item><c>collection-readiness</c>：启动时的会话/持久化对账已完成。该项独立于心跳：循环可以仍然活着，
/// 但只要未完成安全对账，扫描就必须保持阻塞。</item>
/// <item><c>collection-stations</c>：没有工站处于明确的 <see cref="StationRuntimeState.Fault"/> 状态。
/// 不对 Idle、Busy 或 Disabled 猜测超时。</item>
/// </list>
/// 失败明细使用固定短语，不向未认证的调用方回显异常、路径或启动对账细节；完整异常写到本机日志。
/// </remarks>
/// <summary>
/// 探活能力的端口。
/// </summary>
/// <remarks>
/// 抽出来是为了让诊断页可测：它需要能在测试里塞一份假报告，而 <see cref="HealthProbe"/> 本身
/// 要连着配置库、数据目录与采集器心跳才构得出来。
/// </remarks>
public interface IHealthProbe
{
    Task<HealthReport> CheckAsync(CancellationToken cancellationToken = default);
}

public sealed class HealthProbe : IHealthProbe
{
    /// <summary>采集器心跳超过这个时长即判定停摆。主循环按配置的扫描间隔跑，正常是毫秒级。</summary>
    private static readonly TimeSpan CollectorStaleAfter = TimeSpan.FromSeconds(60);

    private static readonly Stopwatch Uptime = Stopwatch.StartNew();

    /// <summary>决定"是否可以接受采集"的核心检查项；工站故障、数据新鲜度等只影响整体健康，不阻止就绪。</summary>
    private static readonly HashSet<string> ReadinessCheckNames = new(StringComparer.Ordinal)
    {
        "config-db",
        "data-root",
        "runtime-dir",
        "disk-free",
        "collector",
        "collection-readiness"
    };

    private readonly IDbContextFactory<ConfigDbContext> _configFactory;
    private readonly DataRootPaths _paths;
    private readonly IRuntimeStatusHub _status;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<HealthProbe> _logger;
    private readonly ICollectorDiagnostics? _collectorDiagnostics;
    private readonly IRuntimeMonthRecovery? _monthRecovery;
    private readonly ICollectorHealthAggregator? _healthAggregator;
    private readonly IMesOutboxQueue? _mesOutbox;
    private readonly ICertificateExpiryMonitor? _certificateMonitor;
    private readonly IDatabaseBackupService? _backupService;

    public HealthProbe(
        IDbContextFactory<ConfigDbContext> configFactory,
        DataRootPaths paths,
        IRuntimeStatusHub status,
        IHostEnvironment environment,
        ILogger<HealthProbe> logger,
        ICollectorDiagnostics? collectorDiagnostics = null,
        IRuntimeMonthRecovery? monthRecovery = null,
        ICollectorHealthAggregator? healthAggregator = null,
        IMesOutboxQueue? mesOutbox = null,
        ICertificateExpiryMonitor? certificateMonitor = null,
        IDatabaseBackupService? backupService = null)
    {
        _configFactory = configFactory;
        _paths = paths;
        _status = status;
        _environment = environment;
        _logger = logger;
        _collectorDiagnostics = collectorDiagnostics;
        _monthRecovery = monthRecovery;
        _healthAggregator = healthAggregator;
        _mesOutbox = mesOutbox;
        _certificateMonitor = certificateMonitor;
        _backupService = backupService;
    }

    /// <summary>
    /// 进程存活检查：只反映进程仍能处理请求，不触碰数据库、磁盘或采集线程状态，
    /// 避免外部依赖故障导致编排器误杀进程。
    /// </summary>
    public LivenessReport GetLiveness()
        => new(
            "alive",
            true,
            BuildInfo.Version,
            BuildInfo.Commit,
            _environment.EnvironmentName,
            Math.Round(Uptime.Elapsed.TotalSeconds, 1));

    /// <summary>
    /// 采集就绪检查：在整体健康报告基础上只保留接受采集所需的核心项。
    /// </summary>
    public async Task<ReadinessReport> CheckReadinessAsync(CancellationToken cancellationToken = default)
    {
        var report = await CheckAsync(cancellationToken).ConfigureAwait(false);
        return ToReadinessReport(report);
    }

    /// <summary>把完整健康报告投影为采集就绪报告，供 <c>/readyz</c> 与管理员诊断共用同一口径。</summary>
    public static ReadinessReport ToReadinessReport(HealthReport report)
    {
        var checks = report.Checks.Where(check => ReadinessCheckNames.Contains(check.Name)).ToList();
        var ready = checks.Count > 0 && checks.TrueForAll(check => check.Healthy);
        var reason = ready
            ? null
            : checks.FirstOrDefault(check => !check.Healthy)?.Detail ?? "启动核对未完成，采集已阻止";
        return new ReadinessReport(
            ready ? "ready" : "not-ready",
            ready,
            report.Version,
            report.Commit,
            report.Environment,
            report.UptimeSeconds,
            reason,
            checks);
    }

    public async Task<HealthReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        var checks = new List<HealthCheck>
        {
            await CheckConfigDatabaseAsync(cancellationToken).ConfigureAwait(false),
            CheckDirectoryWritable("data-root", _paths.Root),
            CheckDirectoryWritable("runtime-dir", _paths.RuntimeDirectory),
            CheckDiskFree(_paths.Root),
            CheckCollector(),
            CheckCollectionReadiness(),
            CheckCollectionStations(),
            CheckCollectionTaskAge(),
            CheckQuarantinedMonths(),
            CheckBackfillQueue(),
            CheckMesDelivery(),
            CheckDataFreshness()
        };

        if (_backupService is not null)
        {
            checks.Add(CheckBackup());
        }

        var cert = _certificateMonitor?.Current;
        if (cert is { Level: CertificateExpiryLevel.Warning or CertificateExpiryLevel.Expired or CertificateExpiryLevel.Missing })
        {
            checks.Add(new HealthCheck(
                "https-certificate",
                cert.Level is CertificateExpiryLevel.Warning,
                cert.Message));
        }

        ReportSubsystemHealth(checks);

        var healthy = checks.TrueForAll(check => check.Healthy);
        return new HealthReport(
            healthy ? "healthy" : "unhealthy",
            BuildInfo.Version,
            BuildInfo.Commit,
            _environment.EnvironmentName,
            Math.Round(Uptime.Elapsed.TotalSeconds, 1),
            checks);
    }

    /// <summary>
    /// 把探活结论映射为统一健康状态并登记到 <see cref="ICollectorHealthAggregator"/>。
    /// 心跳与业务就绪分开：进程活着但库不可写时整体是 Blocked。
    /// </summary>
    private void ReportSubsystemHealth(IReadOnlyList<HealthCheck> checks)
    {
        if (_healthAggregator is null)
        {
            return;
        }

        void Report(HealthSubsystem subsystem, string checkName, bool blocksWhenUnhealthy, string impact, string action)
        {
            var check = checks.FirstOrDefault(c => c.Name == checkName);
            if (check is null)
            {
                return;
            }

            var state = check.Healthy
                ? CollectorHealthState.Healthy
                : blocksWhenUnhealthy ? CollectorHealthState.Blocked : CollectorHealthState.Degraded;
            _healthAggregator.Report(
                subsystem,
                state,
                check.Detail,
                check.Healthy ? null : impact,
                check.Healthy ? null : action,
                blocksWhenUnhealthy && !check.Healthy);
        }

        // 进程存活：能跑到探活本身说明进程在；采集线程看 collector 心跳。
        _healthAggregator.Report(HealthSubsystem.Process, CollectorHealthState.Healthy, "进程存活");
        Report(HealthSubsystem.CollectThread, "collector", blocksWhenUnhealthy: true,
            "采集循环停止，数据不再更新", "检查采集服务进程与日志");
        Report(HealthSubsystem.Database, "config-db", blocksWhenUnhealthy: true,
            "配置库不可读写，采集与配置均不可用", "检查数据盘与配置库文件");
        Report(HealthSubsystem.StationTask, "collection-stations", blocksWhenUnhealthy: false,
            "存在故障工站", "到工站配置与设备报警排查");
        Report(HealthSubsystem.StationTask, "collection-task-age", blocksWhenUnhealthy: false,
            "采集任务超时", "检查 PLC 响应与工站握手");
        Report(HealthSubsystem.BackfillQueue, "spool-backlog", blocksWhenUnhealthy: false,
            "补传队列积压", "检查数据库写入与补传日志");
        Report(HealthSubsystem.MesDelivery, "mes-outbox", blocksWhenUnhealthy: false,
            "MES 投递异常", "检查 MES 地址、网络与死信队列");
        Report(HealthSubsystem.ConfigLoad, "collection-readiness", blocksWhenUnhealthy: true,
            "启动恢复未完成，采集被阻止", "等待恢复屏障完成或到诊断页查看步骤");
        Report(HealthSubsystem.DataFreshness, "data-freshness", blocksWhenUnhealthy: false,
            "数据已停止更新", "确认采集服务与 PLC 连接");
    }

    private async Task<HealthCheck> CheckConfigDatabaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var connection = db.Database.GetDbConnection();
            if (connection.State != ConnectionState.Open)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT 1;";
            await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return new HealthCheck("config-db", true, "ok");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Health check could not query the configuration database");
            return new HealthCheck("config-db", false, "配置库检查失败");
        }
    }

    private HealthCheck CheckDirectoryWritable(string name, string directory)
    {
        var probe = Path.Combine(directory, $".health-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(probe, "ok");
            return new HealthCheck(name, true, "ok");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Health check could not write to directory {DirectoryName}", name);
            return new HealthCheck(name, false, name == "runtime-dir" ? "运行数据目录不可写" : "数据目录不可写");
        }
        finally
        {
            try
            {
                File.Delete(probe);
            }
            catch
            {
                // 探测文件清理失败不该反过来把健康检查判红。
            }
        }
    }

    /// <summary>
    /// 数据盘剩余空间。写满之后 SQLite 才开始落库失败，而那时现场看到的是"采集莫名停了"，
    /// 与磁盘早就没关系了 —— 所以这一项要在写满之前就叫。
    /// </summary>
    /// <remarks>
    /// 读不到剩余空间（网络盘未就绪、权限不足）判为**不健康**：宁可误报，也不要在
    /// "不知道还剩多少"的时候对外说一切正常。
    /// </remarks>
    private static HealthCheck CheckDiskFree(string directory)
    {
        if (DiskSpace.FreeMegabytesOf(directory) is not { } freeMegabytes)
        {
            return new HealthCheck("disk-free", false, "读不到数据盘剩余空间");
        }

        return freeMegabytes >= SystemDefaults.MinDiskFreeMegabytes
            ? new HealthCheck("disk-free", true, "ok")
            : new HealthCheck(
                "disk-free",
                false,
                $"数据盘剩余 {freeMegabytes} MB，低于 {SystemDefaults.MinDiskFreeMegabytes} MB");
    }

    private HealthCheck CheckCollector()
    {
        var age = DateTime.Now - _status.LastCollectorAt;
        return age <= CollectorStaleAfter
            ? new HealthCheck("collector", true, "ok")
            : new HealthCheck(
                "collector",
                false,
                $"采集器已 {age.TotalSeconds:F0} 秒没有心跳（阈值 {CollectorStaleAfter.TotalSeconds:F0} 秒）");
    }

    private HealthCheck CheckCollectionReadiness()
    {
        var readiness = _status.CollectionReadiness;
        if (readiness.Ready)
        {
            return new HealthCheck("collection-readiness", true, "ok");
        }

        return readiness.IsRecovering
            ? new HealthCheck("collection-readiness", false, $"启动恢复尚未完成（{readiness.StatusText}），采集已阻止")
            : new HealthCheck("collection-readiness", false, "启动核对未完成，采集已阻止");
    }

    private HealthCheck CheckCollectionStations()
    {
        var faultCount = _status.Stations.Count(station => station.State == StationRuntimeState.Fault);
        return faultCount == 0
            ? new HealthCheck("collection-stations", true, "ok")
            : new HealthCheck("collection-stations", false, $"{faultCount} 个工站处于故障状态");
    }

    private HealthCheck CheckCollectionTaskAge()
    {
        var overdue = _collectorDiagnostics?.OverdueCollections ?? [];
        return overdue.Count == 0
            ? new HealthCheck("collection-task-age", true, "ok")
            : new HealthCheck("collection-task-age", false, $"{overdue.Count} 个采集任务超过配置时限");
    }

    private HealthCheck CheckQuarantinedMonths()
    {
        var quarantined = _monthRecovery?.ListQuarantined(includeRestored: false) ?? [];
        return quarantined.Count == 0
            ? new HealthCheck("runtime-months", true, "ok")
            : new HealthCheck("runtime-months", false, $"{quarantined.Count} 个月份库已隔离，等待从备份恢复");
    }

    /// <summary>补传队列积压：写库失败的件还在本地缓存里排队。</summary>
    private HealthCheck CheckBackfillQueue()
    {
        var backlog = _collectorDiagnostics?.Metrics.BackfillBacklog ?? 0;
        return backlog == 0
            ? new HealthCheck("spool-backlog", true, "ok")
            : new HealthCheck("spool-backlog", false, $"补传队列积压 {backlog} 条");
    }

    /// <summary>MES 投递：死信或长时间未完成积压都算异常（降级，不阻止采集）。</summary>
    private HealthCheck CheckMesDelivery()
    {
        if (_mesOutbox is not MesOutboxQueue queue)
        {
            return new HealthCheck("mes-outbox", true, "ok");
        }

        // 通过容量守卫的深度信息判断积压；死信需要读库，这里用最近一次快照的轻量近似。
        var capacity = queue.Capacity.Snapshot();
        var depth = capacity.Depth;
        if (!string.IsNullOrWhiteSpace(capacity.BacklogReason))
        {
            return new HealthCheck("mes-outbox", false, capacity.BacklogReason);
        }

        return depth <= SystemDefaults.MesOutboxQueueCapacity / 2
            ? new HealthCheck("mes-outbox", true, "ok")
            : new HealthCheck("mes-outbox", false, $"MES 出站未完成约 {depth} 条");
    }

    /// <summary>数据新鲜度：最近完成时间距今是否超过心跳阈值。</summary>
    private HealthCheck CheckDataFreshness()
    {
        var recent = _status.Recent;
        var last = recent.Count == 0 ? (DateTime?)null : recent.Max(x => x.CompleteTime);
        if (last is null)
        {
            return new HealthCheck("data-freshness", true, "尚无采集记录");
        }

        var age = DateTime.Now - last.Value;
        return age <= TimeSpan.FromSeconds(SystemDefaults.StaleHeartbeatSeconds * 2)
            ? new HealthCheck("data-freshness", true, "ok")
            : new HealthCheck("data-freshness", false, $"最近完成已过去 {age.TotalSeconds:F0} 秒");
    }

    private HealthCheck CheckBackup()
    {
        var status = _backupService!.GetStatus();
        if (!status.Enabled)
        {
            return new HealthCheck("backup", true, "自动备份已禁用");
        }

        if (status.LastSucceeded == false)
        {
            return new HealthCheck("backup", false, $"最近一次备份失败：{status.LastError ?? "未知错误"}");
        }

        if (status.LastSuccessAt is not null && status.MaxRpoSeconds > 0 && status.CurrentRpoSeconds > status.MaxRpoSeconds)
        {
            return new HealthCheck("backup", false, $"备份已超 RPO 阈值（{status.CurrentRpoSeconds:F0}s > {status.MaxRpoSeconds:F0}s）");
        }

        if (status.LastRestoreDrillSuccess == false)
        {
            return new HealthCheck("backup", false, "最近一次恢复演练失败");
        }

        return new HealthCheck("backup", true, "ok");
    }
}
