using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 存储生命周期后台任务：低负载窗口执行 SQLite 维护、定期完整性检查，并按配置自动归档超过热窗口的月库与清理过期归档月份。
/// 所有动作都受 StorageLifecycle 配置开关与安全屏障保护，默认不自动移动数据。
/// </summary>
public sealed class StorageLifecycleHostedService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TieringInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RetentionInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan IntegrityInterval = TimeSpan.FromHours(24);

    private readonly IStorageGovernanceService _governance;
    private readonly StorageLifecycleOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<StorageLifecycleHostedService> _logger;
    private readonly RuntimeQueryService? _queries;
    private DateTime _lastMaintenance;
    private DateTime _lastTiering;
    private DateTime _lastRetention;
    private DateTime _lastIntegrityCheck;

    public StorageLifecycleHostedService(
        IStorageGovernanceService governance,
        StorageLifecycleOptions options,
        ILogger<StorageLifecycleHostedService> logger,
        TimeProvider? clock = null,
        RuntimeQueryService? queries = null)
    {
        _governance = governance;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _queries = queries;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), _clock, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(_clock.GetLocalNow().DateTime, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "存储生命周期后台任务执行失败");
            }

            try
            {
                await Task.Delay(PollInterval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>执行一次到期检查；由后台循环或测试直接调用。</summary>
    public async Task RunOnceAsync(DateTime now, CancellationToken cancellationToken = default)
    {
        if (_options.MaintenanceEnabled
            && _options.IsWithinMaintenanceWindow(now)
            && now - _lastMaintenance >= TimeSpan.FromHours(Math.Max(1, _options.MaintenanceIntervalHours)))
        {
            var result = await _governance.RunMaintenanceAsync(false, "scheduled", cancellationToken).ConfigureAwait(false);
            _lastMaintenance = now;
            _logger.LogInformation("低负载窗口自动维护完成：{Count} 个数据库，回收 {Bytes} 字节",
                result.Databases.Count, result.ReclaimedBytes);
        }

        if (_options.AutoTieringEnabled && now - _lastTiering >= TieringInterval)
        {
            var report = await _governance.RunTieringAsync(false, cancellationToken).ConfigureAwait(false);
            _lastTiering = now;
            if (report.Moves.Count > 0)
            {
                _logger.LogInformation("自动存储分级归档 {Count} 个月库，共 {Bytes} 字节",
                    report.Moves.Count, report.MovedBytes);
            }
        }

        if (_options.AutoPurgeArchivedEnabled && now - _lastRetention >= RetentionInterval)
        {
            var report = await _governance.RunRetentionAsync(false, cancellationToken).ConfigureAwait(false);
            _lastRetention = now;
            if (report.Deleted.Count > 0)
            {
                _logger.LogInformation("按保存期限清理 {Count} 项过期存储：{Items}",
                    report.Deleted.Count, string.Join("、", report.Deleted));
            }
        }

        if (now - _lastIntegrityCheck >= IntegrityInterval)
        {
            _lastIntegrityCheck = now;
            try
            {
                var integrity = await _governance.CheckIntegrityAsync(cancellationToken).ConfigureAwait(false);
                if (integrity.IsHealthy)
                {
                    _logger.LogInformation("定期存储完整性检查通过：{Databases} 个数据库，{Curves} 条曲线，{Archives} 条归档引用",
                        integrity.DatabaseCount, integrity.CurveCount, integrity.ArchiveCount);
                }
                else
                {
                    _logger.LogWarning("定期存储完整性检查发现 {Count} 项问题（严重 {Critical}，高 {High}）",
                        integrity.Findings.Count, integrity.CriticalCount, integrity.HighCount);
                }

                if (_queries is not null)
                {
                    var monthlyHealth = await _queries.GetMonthlyHealthReportAsync(cancellationToken).ConfigureAwait(false);
                    var unhealthyMonths = monthlyHealth.Months.Where(m => !m.AllQueriesUseIndex || m.Warnings.Count > 0).ToList();
                    if (unhealthyMonths.Count == 0)
                    {
                        _logger.LogInformation("每月库容量与索引健康检查通过：{Months} 个月库，共 {Records} 条记录，{Bytes} 字节",
                            monthlyHealth.TotalMonths, monthlyHealth.TotalCollectRecords, monthlyHealth.TotalSizeBytes);
                    }
                    else
                    {
                        _logger.LogWarning("每月库容量与索引健康检查发现 {Count} 个异常月库：{Months}",
                            unhealthyMonths.Count, string.Join("、", unhealthyMonths.Select(m => m.MonthKey)));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "定期存储完整性检查执行失败");
            }
        }
    }
}
