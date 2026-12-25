using DataTrace.Application.Quality;

namespace DataTrace.Web.Services;

/// <summary>
/// 周期性扫描未关闭的质量异常单，对超过截止时间（DueAt）的单据自动升级并记录活动与审计日志。
/// </summary>
public sealed class QualityIncidentEscalationHostedService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<QualityIncidentEscalationHostedService> _logger;

    public QualityIncidentEscalationHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<QualityIncidentEscalationHostedService> logger)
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
                _logger.LogWarning(ex, "质量异常超期自动升级检查失败。");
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
        var service = scope.ServiceProvider.GetRequiredService<IQualityIncidentService>();
        var escalated = await service.EscalateOverdueAsync(DateTime.Now, cancellationToken).ConfigureAwait(false);
        if (escalated > 0)
        {
            _logger.LogInformation("质量异常超期自动升级完成：本次升级 {Count} 张异常单。", escalated);
        }

        return escalated;
    }
}
