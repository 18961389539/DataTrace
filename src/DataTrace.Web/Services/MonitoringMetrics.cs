using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Infrastructure.Backup;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Http;

namespace DataTrace.Web.Services;

public sealed record PlcMonitoringState(int PlcConnectionId, string Name, bool Connected, string State, int FailureStreak);

public sealed record MesOutboxCounts(int Pending, int Sending, int RetryWaiting, int DeadLetter, int ManuallyResolved)
{
    public int Total => Pending + Sending + RetryWaiting + DeadLetter;
}

/// <summary>集中监控快照：覆盖采集状态、PLC、工站成功率、延迟、报警、补传、MES、磁盘、数据库、备份与恢复演练。</summary>
public sealed record MonitoringSnapshot(
    DateTimeOffset GeneratedAtUtc,
    string Version,
    string Commit,
    string Environment,
    bool CollectionReady,
    string CollectionStatus,
    DateTime? LastCollectorAt,
    double? CollectorHeartbeatAgeSeconds,
    double? StationSuccessRate,
    int StationTotal,
    int StationFaultCount,
    double? CollectionLatencyP95Ms,
    double? CollectorLoopAverageMs,
    int PlcOnlineCount,
    int PlcTotalCount,
    IReadOnlyList<PlcMonitoringState> Plcs,
    int AlarmAttentionCount,
    int BackfillCount,
    DateTime? SpoolOldestAt,
    MesOutboxCounts MesOutbox,
    long DiskFreeMb,
    long ConfigDbSizeBytes,
    long RuntimeDbSizeBytes,
    long DatabaseTotalBytes,
    DateTimeOffset? LastBackupAt,
    double? LastBackupAgeSeconds,
    bool? LastRestoreDrillSuccess,
    DateTimeOffset? LastRestoreDrillAt,
    string? LastRestoreDrillMessage,
    CertificateExpirySnapshot? Certificate,
    DateTimeOffset? LastSuccessfulRestoreDrillAt = null,
    double? LastRestoreDrillRtoSeconds = null,
    double? LastRestoreDrillRpoSeconds = null);

public static class MonitoringMetricsBuilder
{
    public static async Task<MonitoringSnapshot> BuildAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var diagnostics = await DiagnosticsEndpoint.BuildAsync(services, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var paths = services.GetService<DataRootPaths>();
        var alarms = services.GetService<IAlarmIncidents>();
        var certificate = services.GetService<ICertificateExpiryMonitor>()?.Current;

        var alarmCount = 0;
        if (alarms is not null)
        {
            try
            {
                alarmCount = (await alarms.ListAttentionAsync(cancellationToken).ConfigureAwait(false)).Count;
            }
            catch
            {
                // 监控接口不能因单个子系统失败而整体不可用。
            }
        }

        var plcs = diagnostics.Runtime.Plcs
            .Select(p => new PlcMonitoringState(p.PlcConnectionId, p.Name, p.Connected, p.State, p.FailureStreak))
            .ToList();
        var faults = diagnostics.Runtime.Stations.Count(s => string.Equals(s.State, "Fault", StringComparison.OrdinalIgnoreCase));
        double? stationSuccessRate = null;
        if (diagnostics.Collector is not null)
        {
            stationSuccessRate = Math.Clamp(1d - diagnostics.Collector.Metrics.CollectFailureRate, 0d, 1d);
        }
        else if (diagnostics.Runtime.Stations.Count > 0)
        {
            stationSuccessRate = 1d - (double)faults / diagnostics.Runtime.Stations.Count;
        }

        var latencies = diagnostics.Collector?.Metrics.StationLatencies;
        double? latencyP95 = latencies is { Count: > 0 } ? latencies.Average(l => l.P95Ms) : null;

        var mes = diagnostics.Backlogs.MesOutbox;
        var mesCounts = mes is null
            ? new MesOutboxCounts(0, 0, 0, 0, 0)
            : new MesOutboxCounts(mes.PendingCount, mes.SendingCount, mes.RetryWaitingCount, mes.DeadLetterCount, mes.ManuallyResolvedCount);

        var configBytes = diagnostics.Storage.ConfigDbSizeBytes ?? 0;
        var runtimeBytes = SumRuntimeDatabaseBytes(paths);
        var lastBackup = FindLatestBackup(diagnostics.Storage.BackupDirectory);
        var drill = ReadLatestRestoreDrill(paths?.Root);
        var lastSuccessDrillAt = ReadLastSuccessfulRestoreDrillAt(paths?.Root) ?? (drill?.Success == true ? drill.FinishedAt : null);
        double? heartbeatAge = diagnostics.Runtime.LastCollectorAt <= DateTime.MinValue.AddDays(1)
            ? null
            : Math.Max(0, (DateTime.Now - diagnostics.Runtime.LastCollectorAt).TotalSeconds);

        return new MonitoringSnapshot(
            now,
            diagnostics.Version,
            diagnostics.Commit,
            diagnostics.Environment,
            diagnostics.Runtime.Ready,
            diagnostics.Runtime.StatusText,
            diagnostics.Runtime.LastCollectorAt > DateTime.MinValue.AddDays(1) ? diagnostics.Runtime.LastCollectorAt : null,
            heartbeatAge,
            stationSuccessRate,
            diagnostics.Runtime.Stations.Count,
            faults,
            latencyP95,
            diagnostics.Collector?.Loop.AverageWorkMs,
            plcs.Count(p => p.Connected),
            plcs.Count,
            plcs,
            alarmCount,
            diagnostics.Backlogs.SpoolCount,
            diagnostics.Backlogs.SpoolOldestAt,
            mesCounts,
            diagnostics.Storage.DiskFreeMb ?? 0,
            configBytes,
            runtimeBytes,
            configBytes + runtimeBytes,
            lastBackup,
            lastBackup is null ? null : Math.Max(0, (now - lastBackup.Value).TotalSeconds),
            drill?.Success,
            drill?.FinishedAt,
            drill?.FailureReason,
            certificate,
            lastSuccessDrillAt,
            drill?.RtoSeconds,
            drill?.RpoSeconds);
    }

    private static long SumRuntimeDatabaseBytes(DataRootPaths? paths)
    {
        if (paths is null || !Directory.Exists(paths.RuntimeDirectory))
        {
            return 0;
        }
        try
        {
            return Directory.EnumerateFiles(paths.RuntimeDirectory, "data_*.db")
                .Select(path => new FileInfo(path))
                .Where(info => info.Exists)
                .Sum(info => info.Length);
        }
        catch
        {
            return 0;
        }
    }

    private static DateTimeOffset? FindLatestBackup(string? backupDirectory)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
        {
            return null;
        }
        try
        {
            DateTimeOffset? latest = null;
            foreach (var dir in Directory.EnumerateDirectories(backupDirectory))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(".incomplete-", StringComparison.OrdinalIgnoreCase)) continue;
                DateTimeOffset candidate;
                var manifest = Path.Combine(dir, "manifest.json");
                if (File.Exists(manifest))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        candidate = doc.RootElement.TryGetProperty("finishedAt", out var finished) && finished.ValueKind == JsonValueKind.String
                                    && DateTimeOffset.TryParse(finished.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                            ? parsed
                            : new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero);
                    }
                    catch
                    {
                        candidate = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero);
                    }
                }
                else
                {
                    candidate = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero);
                }
                if (latest is null || candidate > latest) latest = candidate;
            }
            return latest;
        }
        catch
        {
            return null;
        }
    }

    private sealed record DrillSummary(
        bool Success,
        DateTimeOffset FinishedAt,
        string? FailureReason,
        double? RtoSeconds,
        double? RpoSeconds);

    private static DrillSummary? ReadLatestRestoreDrill(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return null;
        var path = Path.Combine(dataRoot, "restore-drills", "latest-report.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            var finished = root.TryGetProperty("finishedAt", out var f) && f.ValueKind == JsonValueKind.String
                           && DateTimeOffset.TryParse(f.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
            var reason = root.TryGetProperty("failureReason", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString()
                : null;
            double? rto = root.TryGetProperty("rtoSeconds", out var rtoEl) && rtoEl.ValueKind == JsonValueKind.Number
                ? rtoEl.GetDouble()
                : null;
            double? rpo = root.TryGetProperty("rpoSeconds", out var rpoEl) && rpoEl.ValueKind == JsonValueKind.Number
                ? rpoEl.GetDouble()
                : null;
            return new DrillSummary(success, finished, reason, rto, rpo);
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? ReadLastSuccessfulRestoreDrillAt(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return null;
        var path = Path.Combine(dataRoot, "restore-drills", "last-success-report.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("finishedAt", out var f) && f.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(f.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                return parsed;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}

public static class MonitoringMetricsFormatter
{
    public static string ToPrometheus(MonitoringSnapshot snapshot)
    {
        var sb = new StringBuilder();
        void Line(string text) => sb.Append(text).Append('\n');
        void Gauge(string name, string help, double? value, params (string Key, string Value)[] labels)
        {
            Line($"# HELP {name} {help}");
            Line($"# TYPE {name} gauge");
            if (value is null) return;
            var labelText = labels.Length == 0
                ? ""
                : "{" + string.Join(",", labels.Select(l => $"{l.Key}=\"{Escape(l.Value)}\"")) + "}";
            var number = double.IsFinite(value.Value) ? value.Value : 0;
            Line($"{name}{labelText} {number.ToString("0.###", CultureInfo.InvariantCulture)}");
        }

        Gauge("datatrace_collection_ready", "采集就绪状态（1=就绪，0=未就绪）", snapshot.CollectionReady ? 1 : 0);
        Gauge("datatrace_collector_heartbeat_age_seconds", "采集器主循环心跳距今秒数", snapshot.CollectorHeartbeatAgeSeconds);
        Gauge("datatrace_station_success_rate", "工站采集成功率（0-1）", snapshot.StationSuccessRate);
        Gauge("datatrace_station_total", "工站总数", snapshot.StationTotal);
        Gauge("datatrace_station_fault_count", "处于 Fault 的工站数", snapshot.StationFaultCount);
        Gauge("datatrace_collection_latency_p95_ms", "采集延迟 P95（毫秒）", snapshot.CollectionLatencyP95Ms);
        Gauge("datatrace_collector_loop_average_ms", "采集循环平均耗时（毫秒）", snapshot.CollectorLoopAverageMs);
        Gauge("datatrace_plc_online_count", "在线 PLC 数量", snapshot.PlcOnlineCount);
        Gauge("datatrace_plc_total_count", "PLC 总数", snapshot.PlcTotalCount);
        foreach (var plc in snapshot.Plcs)
        {
            Gauge("datatrace_plc_online", "PLC 在线状态（1=在线，0=离线）", plc.Connected ? 1 : 0,
                ("plc", plc.Name), ("state", plc.State));
            Gauge("datatrace_plc_failure_streak", "PLC 连续失败次数", plc.FailureStreak, ("plc", plc.Name));
        }
        Gauge("datatrace_alarm_attention_count", "需要关注的报警数量", snapshot.AlarmAttentionCount);
        Gauge("datatrace_backfill_queue_count", "补传队列积压数量", snapshot.BackfillCount);
        Gauge("datatrace_mes_outbox_total", "MES Outbox 未完成消息总数", snapshot.MesOutbox.Total);
        Gauge("datatrace_mes_outbox_count", "MES Outbox 分状态数量", snapshot.MesOutbox.Pending, ("state", "pending"));
        Gauge("datatrace_mes_outbox_count", "MES Outbox 分状态数量", snapshot.MesOutbox.Sending, ("state", "sending"));
        Gauge("datatrace_mes_outbox_count", "MES Outbox 分状态数量", snapshot.MesOutbox.RetryWaiting, ("state", "retry_waiting"));
        Gauge("datatrace_mes_outbox_count", "MES Outbox 分状态数量", snapshot.MesOutbox.DeadLetter, ("state", "dead_letter"));
        Gauge("datatrace_disk_free_mb", "数据盘可用空间（MB）", snapshot.DiskFreeMb);
        Gauge("datatrace_database_size_bytes", "数据库大小（字节）", snapshot.ConfigDbSizeBytes, ("database", "config"));
        Gauge("datatrace_database_size_bytes", "数据库大小（字节）", snapshot.RuntimeDbSizeBytes, ("database", "runtime"));
        Gauge("datatrace_database_size_bytes", "数据库大小（字节）", snapshot.DatabaseTotalBytes, ("database", "total"));
        Gauge("datatrace_last_backup_timestamp_seconds", "最近备份完成时间（Unix 秒）",
            snapshot.LastBackupAt?.ToUnixTimeSeconds());
        Gauge("datatrace_last_backup_age_seconds", "距最近备份的秒数", snapshot.LastBackupAgeSeconds);
        if (snapshot.LastRestoreDrillSuccess is not null)
        {
            Gauge("datatrace_last_restore_drill_success", "最近恢复演练是否成功（1=成功，0=失败）",
                snapshot.LastRestoreDrillSuccess.Value ? 1 : 0);
            Gauge("datatrace_last_restore_drill_timestamp_seconds", "最近恢复演练完成时间（Unix 秒）",
                snapshot.LastRestoreDrillAt?.ToUnixTimeSeconds());
            Gauge("datatrace_last_restore_drill_rto_seconds", "最近恢复演练 RTO（秒）",
                snapshot.LastRestoreDrillRtoSeconds);
            Gauge("datatrace_last_restore_drill_rpo_seconds", "最近恢复演练 RPO（秒）",
                snapshot.LastRestoreDrillRpoSeconds);
        }
        if (snapshot.LastSuccessfulRestoreDrillAt is not null)
        {
            Gauge("datatrace_last_successful_restore_drill_timestamp_seconds", "最近一次成功恢复演练时间（Unix 秒）",
                snapshot.LastSuccessfulRestoreDrillAt.Value.ToUnixTimeSeconds());
        }
        if (snapshot.Certificate is not null)
        {
            Gauge("datatrace_https_certificate_days_until_expiry", "HTTPS 证书剩余天数",
                snapshot.Certificate.DaysRemaining);
            Gauge("datatrace_https_certificate_level", "HTTPS 证书状态（0=正常,1=即将过期,2=已过期,3=缺失）",
                snapshot.Certificate.Level switch
                {
                    CertificateExpiryLevel.Ok => 0,
                    CertificateExpiryLevel.Warning => 1,
                    CertificateExpiryLevel.Expired => 2,
                    CertificateExpiryLevel.Missing => 3,
                    _ => 0
                });
        }
        Gauge("datatrace_info", "DataTrace 版本信息", 1, ("version", snapshot.Version), ("commit", snapshot.Commit), ("environment", snapshot.Environment));
        return sb.ToString();
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");
}

public static class MonitoringEndpointSecurity
{
    public static bool IsAuthorized(HttpContext http, string? configuredToken)
    {
        if (string.IsNullOrWhiteSpace(configuredToken))
        {
            return http.User.Identity?.IsAuthenticated == true && http.User.IsInRole("Administrator");
        }
        var supplied = http.Request.Headers["X-Metrics-Token"].ToString();
        if (string.IsNullOrWhiteSpace(supplied))
        {
            var authorization = http.Request.Headers.Authorization.ToString();
            if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                supplied = authorization["Bearer ".Length..].Trim();
            }
        }
        if (string.IsNullOrWhiteSpace(supplied)) return false;
        var expectedBytes = Encoding.UTF8.GetBytes(configuredToken);
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied.Trim());
        return expectedBytes.Length == suppliedBytes.Length && CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
    }
}
