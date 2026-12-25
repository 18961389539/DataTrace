using DataTrace.Application.Assets;

namespace DataTrace.Web.Services;

/// <summary>
/// 周期性扫描设备维保计划与点检/校准任务，更新临期（DueSoon）与超期（Overdue）状态并生成待办提醒。
/// </summary>
public sealed class AssetMaintenanceReminderHostedService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AssetMaintenanceReminderHostedService> _logger;

    public AssetMaintenanceReminderHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<AssetMaintenanceReminderHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "设备维保到期提醒扫描失败。");
            }

            try
            {
                await Task.Delay(CheckInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IAssetManagementService>();
        var updated = await service.RefreshDueRemindersAsync(DateTime.UtcNow, cancellationToken).ConfigureAwait(false);
        if (updated > 0)
        {
            _logger.LogInformation("设备维保到期提醒扫描完成：更新/生成 {Count} 条任务。", updated);
        }

        return updated;
    }
}
