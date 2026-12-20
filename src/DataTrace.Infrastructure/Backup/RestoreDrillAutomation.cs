using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DataTrace.Infrastructure.Backup;

public sealed class RestoreDrillScheduleOptions
{
    public bool Enabled { get; init; }
    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(24);
    public DateTimeOffset? LastRunAtUtc { get; init; }
    public DateTimeOffset? NextRunAtUtc { get; init; }
}

/// <summary>恢复演练趋势：聚合 RPO/RTO、备份大小、恢复时间与数据丢失范围。</summary>
public sealed record RestoreDrillTrend(
    int DrillCount,
    int SuccessCount,
    double SuccessRate,
    double AverageRtoSeconds,
    double MaxRtoSeconds,
    double AverageRpoSeconds,
    double MaxRpoSeconds,
    long LatestBackupSizeBytes,
    DateTimeOffset? LatestDrillAtUtc,
    string? LatestFailureReason)
{
    public double DataLossWindowSeconds => MaxRpoSeconds;
}

public static class RestoreDrillTrendCalculator
{
    public static RestoreDrillTrend FromReports(IEnumerable<RestoreDrillReport>? reports)
    {
        var list = (reports ?? []).OrderBy(r => r.StartedAt).ToList();
        if (list.Count == 0)
        {
            return new RestoreDrillTrend(0, 0, 0, 0, 0, 0, 0, 0, null, null);
        }

        var count = list.Count;
        var success = list.Count(r => r.Success);
        var latest = list[^1];
        return new RestoreDrillTrend(
            count,
            success,
            Math.Round((double)success / count, 4),
            Math.Round(list.Average(r => r.RtoSeconds), 3),
            Math.Round(list.Max(r => r.RtoSeconds), 3),
            Math.Round(list.Average(r => r.RpoSeconds), 3),
            Math.Round(list.Max(r => r.RpoSeconds), 3),
            latest.BackupSizeBytes,
            latest.StartedAt,
            latest.Success ? null : latest.FailureReason);
    }
}

/// <summary>自动恢复演练调度：按配置间隔判断是否到期并触发演练，输出趋势摘要。</summary>
public sealed class RestoreDrillAutomation
{
    private readonly IRestoreDrillService _drill;
    private readonly RestoreDrillScheduleOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;
    private DateTimeOffset? _lastRunAt;
    private readonly List<RestoreDrillReport> _history = [];
    private readonly object _gate = new();

    public RestoreDrillAutomation(
        IRestoreDrillService drill,
        RestoreDrillScheduleOptions? options = null,
        TimeProvider? clock = null,
        ILogger? logger = null)
    {
        _drill = drill;
        _options = options ?? new RestoreDrillScheduleOptions();
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _lastRunAt = _options.LastRunAtUtc;
    }

    public bool IsDue(DateTimeOffset now)
    {
        if (!_options.Enabled)
        {
            return false;
        }

        if (_lastRunAt is null)
        {
            return true;
        }

        return now - _lastRunAt.Value >= _options.Interval;
    }

    public async Task<RestoreDrillReport?> RunIfDueAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        if (!IsDue(now))
        {
            return null;
        }

        try
        {
            var report = await _drill.RunAsync(new RestoreDrillRequest(), cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _history.Add(report);
                if (_history.Count > 100)
                {
                    _history.RemoveRange(0, _history.Count - 100);
                }
            }

            _lastRunAt = _clock.GetUtcNow();
            if (report.Success)
            {
                _logger?.LogInformation(
                    "自动恢复演练完成：RTO={Rto}s RPO={Rpo}s 备份大小={Size} 文件={Files}",
                    report.RtoSeconds, report.RpoSeconds, report.BackupSizeBytes, report.BackupFileCount);
            }
            else
            {
                _logger?.LogWarning("自动恢复演练失败：{Reason}", report.FailureReason);
            }

            return report;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastRunAt = _clock.GetUtcNow();
            _logger?.LogError(ex, "自动恢复演练执行异常");
            throw;
        }
    }

    public RestoreDrillTrend GetTrend()
    {
        lock (_gate)
        {
            return RestoreDrillTrendCalculator.FromReports(_history);
        }
    }
}

/// <summary>后台按间隔自动执行恢复演练；默认关闭，通过 Backup:RestoreDrillEnabled 开启。</summary>
public sealed class AutoRestoreDrillHostedService : BackgroundService
{
    private readonly IRestoreDrillService _drill;
    private readonly IOptionsMonitor<BackupOptions> _backupOptions;
    private readonly ILogger<AutoRestoreDrillHostedService> _logger;
    private readonly TimeProvider _clock;
    private DateTimeOffset? _lastRunAt;

    public AutoRestoreDrillHostedService(
        IRestoreDrillService drill,
        IOptionsMonitor<BackupOptions> backupOptions,
        ILogger<AutoRestoreDrillHostedService> logger,
        TimeProvider? clock = null)
    {
        _drill = drill;
        _backupOptions = backupOptions;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = _backupOptions.CurrentValue;
            try
            {
                if (options.RestoreDrillEnabled)
                {
                    var interval = TimeSpan.FromHours(options.RestoreDrillIntervalHours <= 0 ? 24 : options.RestoreDrillIntervalHours);
                    var automation = new RestoreDrillAutomation(
                        _drill,
                        new RestoreDrillScheduleOptions { Enabled = true, Interval = interval, LastRunAtUtc = _lastRunAt },
                        _clock,
                        _logger);
                    var report = await automation.RunIfDueAsync(stoppingToken).ConfigureAwait(false);
                    if (report is not null)
                    {
                        _lastRunAt = _clock.GetUtcNow();
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "自动恢复演练循环失败");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
