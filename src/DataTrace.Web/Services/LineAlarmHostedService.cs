using System.Net.Http.Json;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Operations;
using DataTrace.Infrastructure.Backup;
using DataTrace.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Web.Services;

/// <summary>
/// 不依赖当前打开的是哪一页：周期性判断采集心跳、工站故障、补传积压、MES 积压和连续不合格，
/// 写到看板上让所有页面响铃，直到有人接手；配置了呼叫地址时，把尚未接手的异常 POST 出去。
/// </summary>
public sealed class LineAlarmHostedService : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRuntimeStatusHub _status;
    private readonly ILineAlarmBoard _board;
    private readonly IHttpClientFactory _http;
    private readonly DataRootPaths _paths;
    private readonly ILogger<LineAlarmHostedService> _logger;
    private readonly ICollectorDiagnostics? _collectorDiagnostics;
    private readonly QueueCapacityRegistry? _capacityRegistry;
    private readonly IMemoryHoldSource? _memoryHoldSource;
    private readonly IEmergencyCacheStore? _emergencyCache;
    private readonly IDatabaseBackupService? _backupService;
    private readonly ICertificateExpiryMonitor? _certificateMonitor;
    private readonly INetworkAndClockDiagnosticsStore? _networkClockStore;
    private readonly Dictionary<string, DateTime> _lastSent = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private string? _rejectedUrl;

    public LineAlarmHostedService(
        IServiceScopeFactory scopeFactory,
        IRuntimeStatusHub status,
        ILineAlarmBoard board,
        IHttpClientFactory http,
        DataRootPaths paths,
        ILogger<LineAlarmHostedService> logger,
        ICollectorDiagnostics? collectorDiagnostics = null,
        QueueCapacityRegistry? capacityRegistry = null,
        IMemoryHoldSource? memoryHoldSource = null,
        IEmergencyCacheStore? emergencyCache = null,
        IDatabaseBackupService? backupService = null,
        TimeProvider? timeProvider = null,
        ICertificateExpiryMonitor? certificateMonitor = null,
        INetworkAndClockDiagnosticsStore? networkClockStore = null)
    {
        _scopeFactory = scopeFactory;
        _status = status;
        _board = board;
        _http = http;
        _paths = paths;
        _logger = logger;
        _collectorDiagnostics = collectorDiagnostics;
        _capacityRegistry = capacityRegistry;
        _memoryHoldSource = memoryHoldSource;
        _emergencyCache = emergencyCache;
        _backupService = backupService;
        _certificateMonitor = certificateMonitor;
        _networkClockStore = networkClockStore;
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await NgStreakStartup.EnsureAsync(_scopeFactory, _status, _logger, stoppingToken).ConfigureAwait(false);
                await TickAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "异常呼叫检查失败");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SystemDefaults.AlarmPollSeconds), _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var snapshot = await config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var settings = snapshot.Settings;
        var mes = settings.MesEnabled
            ? await config.GetMesOutboxStatusAsync(cancellationToken).ConfigureAwait(false)
            : null;
        // 把 MES 观测到的深度写回容量守卫（改进项 5）：库表队列自己不采样，靠这里按节拍喂。
        if (mes is not null
            && _capacityRegistry is not null
            && _capacityRegistry.TryGet(QueueCapacityKeys.MesOutbox, out var mesCapacity))
        {
            mesCapacity.ReportDepth(mes.PendingCount);
            if (mes.DeadLetterCount > 0)
            {
                mesCapacity.SetBacklogReason(
                    $"MES Outbox 存在 {mes.DeadLetterCount} 条死信待人工处理（当前积压 {mes.PendingCount} 条）");
            }
            else if (mes.PendingCount > 0 && mes.OldestPendingAt is { } mesOldest)
            {
                mesCapacity.OnEnqueued(mesOldest, $"最老待推送（共 {mes.PendingCount} 条）");
                if (mes.PendingCount >= SystemDefaults.MesOutboxQueueCapacity)
                {
                    mesCapacity.SetBacklogReason(
                        $"MES Outbox 待推送已达 {mes.PendingCount} 条（上限 {SystemDefaults.MesOutboxQueueCapacity}），MES 不可达或持续失败");
                }
            }
            else if (mes.PendingCount == 0)
            {
                mesCapacity.ResetOldestIfIdle();
            }
        }
        var now = _clock.GetUtcNow().UtcDateTime;
        var faults = _status.Stations
            .Where(station => station.State == StationRuntimeState.Fault)
            .Select(station => new StationFaultNotice(station.StationId, station.StationCode, FaultDetail(station)))
            .ToList();
        var spoolStore = scope.ServiceProvider.GetRequiredService<ISpoolStore>();
        var spool = await spoolStore.DescribeAsync(cancellationToken).ConfigureAwait(false);
        var sessions = scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
        var listed = await sessions.ListAsync(cancellationToken).ConfigureAwait(false);
        var openSessions = OpenSessionRules.Due(listed, now);
        _status.ReplaceOpenSessions(openSessions);
        _status.ReplaceInProcessRecipes(InProcessRecipes.From(listed));
        var memoryHolds = _memoryHoldSource?.SnapshotHeldPersistence()
            .Select(held => new StationMemoryHoldNotice(
                held.StationId,
                held.StationCode,
                held.SerialNo,
                held.HeldSince,
                held.Attempts,
                held.FailureStage))
            .ToList() ?? [];
        var dualStorage = new List<StationDualStorageNotice>();
        if (_emergencyCache is { IsConfigured: true })
        {
            try
            {
                var emergencyEntries = await _emergencyCache.ListEntriesAsync(cancellationToken).ConfigureAwait(false);
                foreach (var group in emergencyEntries.GroupBy(entry => entry.StationId ?? 0))
                {
                    var first = group.OrderBy(entry => entry.SavedAtUtc).First();
                    dualStorage.Add(new StationDualStorageNotice(
                        group.Key,
                        first.Request.Record.StationCode,
                        group.Count(),
                        first.SerialNo,
                        first.Tier,
                        "月库与本地 spool 同时失败，原始快照已落应急缓存，等待补传入库与人工核对"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        foreach (var hold in memoryHolds)
        {
            if (dualStorage.All(item => item.StationId != hold.StationId))
            {
                dualStorage.Add(new StationDualStorageNotice(
                    hold.StationId,
                    hold.StationCode,
                    1,
                    hold.SerialNo,
                    null,
                    "月库与本地 spool 同时失败，且应急缓存不可用，原始请求仅在内存保护"));
            }
        }

        var active = LineAlarmRules.Evaluate(
            settings.CollectEnabled,
            _status.LastCollectorAt,
            settings.MesEnabled,
            mes?.PendingCount ?? 0,
            mes?.OldestPendingAt,
            _status.NgStreaks,
            now,
            faults,
            spool.Count,
            spool.OldestAt,
            _status.WarningStreaks,
            TagWatchRules.ForEnabledRules(
                _status.DriftNotices,
                snapshot.Stations.SelectMany(station => station.Tags)
                    .ToDictionary(tag => (tag.StationId, tag.Id), tag => tag.SpcRuleMask)),
            openSessions,
            DiskSpace.FreeMegabytesOf(_paths.Root),
            _collectorDiagnostics?.ActiveCollections,
            _collectorDiagnostics?.CollectionMaxAgeSeconds ?? 0,
            _capacityRegistry?.Snapshot(),
            memoryHolds,
            dualStorage);
        var custom = StationCustomAlarmRules.Evaluate(snapshot.Stations, _status.Stations);
        var backupAlarms = _backupService is not null
            ? EvaluateBackupAlarms(_backupService.GetStatus())
            : [];
        var certAlarms = EvaluateCertificateAlarms(_certificateMonitor?.Current);
        var clockDriftAlarms = ClockDriftAlarmRules.Evaluate(_networkClockStore?.GetSnapshot());
        if (custom.Count > 0 || backupAlarms.Count > 0 || certAlarms.Count > 0 || clockDriftAlarms.Count > 0)
        {
            active = new LineAlarmSnapshot(active.Alarms.Concat(custom).Concat(backupAlarms).Concat(certAlarms).Concat(clockDriftAlarms).ToList());
        }

        var incidents = scope.ServiceProvider.GetRequiredService<IAlarmIncidents>();
        var attention = await incidents.ApplyAsync(active.Alarms, now, cancellationToken).ConfigureAwait(false);
        var calling = attention
            .Where(item => item.NeedsOwner)
            .Select(item => new LineAlarm(
                item.Key,
                item.Kind,
                item.StillActive ? item.Message : item.Message + "（已恢复，仍待接手）",
                item.StationId))
            .ToList();
        _board.Replace(new LineAlarmSnapshot(calling));

        var activeKeys = calling.Select(a => a.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _lastSent.Keys.Where(key => !activeKeys.Contains(key)).ToList())
        {
            _lastSent.Remove(key);
        }

        var url = settings.AlarmWebhookUrl?.Trim();
        if (string.IsNullOrEmpty(url))
        {
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            if (!string.Equals(_rejectedUrl, url, StringComparison.Ordinal))
            {
                _rejectedUrl = url;
                _logger.LogWarning("异常呼叫地址不是 http(s)，已跳过发送");
            }

            return;
        }

        _rejectedUrl = null;

        var repeat = TimeSpan.FromMinutes(SystemDefaults.AlarmRepeatMinutes);
        var due = LineAlarmRules.Due(calling, _lastSent, now, repeat);
        if (due.Count == 0)
        {
            return;
        }

        var sent = await PostAsync(uri, due, now, cancellationToken).ConfigureAwait(false);
        var mark = sent ? now : now - repeat + TimeSpan.FromMinutes(1);
        foreach (var alarm in due)
        {
            _lastSent[alarm.Key] = mark;
        }
    }

    public static IReadOnlyList<LineAlarm> EvaluateBackupAlarms(BackupStatusSnapshot status)
    {
        if (!status.Enabled)
        {
            return [];
        }

        var list = new List<LineAlarm>();
        if (status.LastSucceeded == false)
        {
            list.Add(new LineAlarm(
                "backup:failed",
                LineAlarmKind.BackupFailed,
                $"最近一次数据备份失败：{status.LastError ?? "未知错误"}",
                Severity: AlarmSeverity.Critical));
        }
        else if (status.LastSuccessAt is not null && status.MaxRpoSeconds > 0 && status.CurrentRpoSeconds > status.MaxRpoSeconds)
        {
            list.Add(new LineAlarm(
                "backup:stale",
                LineAlarmKind.BackupFailed,
                $"数据备份已超过 RPO 阈值（当前 {status.CurrentRpoSeconds:F0}s > {status.MaxRpoSeconds:F0}s）",
                Severity: AlarmSeverity.High));
        }

        if (status.LastRestoreDrillSuccess == false)
        {
            list.Add(new LineAlarm(
                "backup:restore-drill-failed",
                LineAlarmKind.BackupFailed,
                "最近一次恢复演练失败，请核查备份可恢复性",
                Severity: AlarmSeverity.Critical));
        }

        return list;
    }

    public static IReadOnlyList<LineAlarm> EvaluateCertificateAlarms(CertificateExpirySnapshot? cert)
    {
        if (cert is null)
        {
            return [];
        }

        return cert.Level switch
        {
            CertificateExpiryLevel.Warning =>
            [
                new LineAlarm(
                    "security:certificate-expiring",
                    LineAlarmKind.CertificateExpiring,
                    cert.Message,
                    Severity: AlarmSeverity.High)
            ],
            CertificateExpiryLevel.Expired or CertificateExpiryLevel.Missing =>
            [
                new LineAlarm(
                    "security:certificate-expiring",
                    LineAlarmKind.CertificateExpiring,
                    cert.Message,
                    Severity: AlarmSeverity.Critical)
            ],
            _ => []
        };
    }

    private static string FaultDetail(StationRuntimeStatus station)
    {
        if (!string.IsNullOrWhiteSpace(station.LastError))
        {
            return station.LastError.Trim();
        }

        return station.LastResultCode is short code ? ResultCodes.Describe(code) : "原因未记下";
    }

    private async Task<bool> PostAsync(Uri url, IReadOnlyList<LineAlarm> alarms, DateTime now, CancellationToken cancellationToken)
    {
        try
        {
            var client = _http.CreateClient("alarm");
            using var response = await client.PostAsJsonAsync(url, new
            {
                sentAt = now.ToString("yyyy-MM-dd HH:mm:ss"),
                alarms = alarms.Select(a => new { key = a.Key, kind = a.Kind.ToString(), message = a.Message })
            }, JsonOptions, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("异常呼叫发送失败，HTTP {StatusCode}", (int)response.StatusCode);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "异常呼叫发送失败");
            return false;
        }
    }
}
