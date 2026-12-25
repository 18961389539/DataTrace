using DataTrace.Application.DataQuality;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Diagnostics;

/// <summary>
/// 每日数据质量报告自动生成后台任务：
/// 启动时与之后定期检查前一业务日是否已生成 Scheduled 数据质量报告，缺失时自动补齐。
/// </summary>
public sealed class DataQualityDailyJob : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DataQualityDailyJob>? _logger;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _clock;

    public DataQualityDailyJob(
        IServiceScopeFactory scopeFactory,
        ILogger<DataQualityDailyJob>? logger = null,
        TimeSpan? interval = null,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger;
        _interval = interval is { TotalMilliseconds: > 0 } ? interval.Value : TimeSpan.FromMinutes(30);
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<IDataQualityService>();
                var generated = await service.EnsureDailyReportsAsync(stoppingToken).ConfigureAwait(false);
                if (generated > 0)
                {
                    _logger?.LogInformation("已自动生成 {Count} 份每日数据质量报告。", generated);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "自动生成每日数据质量报告失败");
            }

            try
            {
                await Task.Delay(_interval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
