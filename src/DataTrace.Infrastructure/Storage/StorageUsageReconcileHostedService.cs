using DataTrace.Application.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Storage;

/// <summary>
/// 后台定期核对容量账本与实际磁盘文件：检测人工删除/复制、异常退出后的计数漂移，
/// 并修正账本。默认每 6 小时一次，可通过 <see cref="Interval"/> 调整。
/// </summary>
public sealed class StorageUsageReconcileHostedService : BackgroundService
{
    private readonly IStorageUsageMonitor _monitor;
    private readonly ILogger<StorageUsageReconcileHostedService>? _logger;
    private readonly TimeProvider _clock;

    public StorageUsageReconcileHostedService(
        IStorageUsageMonitor monitor,
        ILogger<StorageUsageReconcileHostedService>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _monitor = monitor;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _clock);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }

                await ReconcileAllAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "存储容量账本后台核对失败，将在下个周期重试");
            }
        }
    }

    public async Task ReconcileAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var kind in new[] { StorageFileKind.Curve, StorageFileKind.Archive })
        {
            try
            {
                var snapshot = await _monitor.ReconcileAsync(kind, cancellationToken).ConfigureAwait(false);
                if (snapshot.DriftBytes != 0)
                {
                    _logger?.LogWarning(
                        "存储 {Kind} 容量账本与实际磁盘存在漂移 {DriftBytes} 字节，已按实际文件 {CommittedBytes} 字节修正（{FileCount} 个文件）",
                        kind, snapshot.DriftBytes, snapshot.CommittedBytes, snapshot.FileCount);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "存储 {Kind} 容量账本核对失败", kind);
            }
        }
    }
}
