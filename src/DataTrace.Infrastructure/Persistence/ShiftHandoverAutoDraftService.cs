using DataTrace.Application.Quality;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 班次结束后的自动草稿任务：启动时与之后每 5 分钟检查一次，确保刚结束的上一班次已有交接班报告草稿。
/// 已存在报告时不做任何改动，因此不会覆盖人工补充、确认接收或产生重复草稿。
/// </summary>
public sealed class ShiftHandoverAutoDraftService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ShiftHandoverAutoDraftService>? _logger;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _clock;

    public ShiftHandoverAutoDraftService(
        IServiceScopeFactory scopeFactory,
        ILogger<ShiftHandoverAutoDraftService>? logger = null,
        TimeSpan? interval = null,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger;
        _interval = interval is { TotalMilliseconds: > 0 } ? interval.Value : TimeSpan.FromMinutes(5);
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<IShiftHandoverService>();
                await service.EnsureCompletedShiftDraftAsync(_clock.GetUtcNow().UtcDateTime, "系统", stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "自动生成上一班次交接班报告草稿失败");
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
