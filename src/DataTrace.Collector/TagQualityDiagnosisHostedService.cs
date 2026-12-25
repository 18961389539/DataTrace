using DataTrace.Application.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 定期跑智能点位诊断，结果写进内存缓存供诊断页读取。
/// </summary>
/// <remarks>
/// 与 <see cref="CurveBaselineRefresher"/> 同一思路：历史库查询是重活，
/// 不能压进采集主链路。刷新节拍 10 分钟足够覆盖一次生产节拍的变化，
/// 页面上的"立即刷新"走同一个 <see cref="ITagQualityDiagnosisService"/>，不会出现两套算法。
/// <para>
/// 诊断失败绝不影响采集：只是缓存里还是上一轮（或空）的结果。
/// </para>
/// </remarks>
public sealed class TagQualityDiagnosisHostedService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITagQualityDiagnosisCache _cache;
    private readonly ILogger<TagQualityDiagnosisHostedService> _logger;
    private readonly TimeProvider _clock;

    public TagQualityDiagnosisHostedService(
        IServiceScopeFactory scopeFactory,
        ITagQualityDiagnosisCache cache,
        ILogger<TagQualityDiagnosisHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("智能点位诊断服务已启动");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // 诊断失败不影响采集，记日志后下一轮再试。
                _logger.LogError(ex, "智能点位诊断失败");
            }

            try
            {
                await Task.Delay(Interval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ITagQualityDiagnosisService>();
        var report = await service.AnalyzeAsync(cancellationToken).ConfigureAwait(false);
        _cache.Publish(report);
    }
}
