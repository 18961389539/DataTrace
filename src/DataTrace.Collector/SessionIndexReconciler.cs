using DataTrace.Application.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 在制索引意图对账循环：启动先跑一轮（回收上一次硬退出留下的未决意图），之后周期兜底。
/// 正常路径上索引更新失败会立刻由 PostCommitStateUpdateException → spool 补传重试；
/// 本循环只管那些"连异常都没来得及抛"的窗口（断电、杀进程），以及补传也失效时的最后兜底。
/// </summary>
public sealed class SessionIndexReconciler : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SessionIndexReconciler> _logger;
    private readonly TimeProvider _clock;

    public SessionIndexReconciler(
        IServiceScopeFactory scopeFactory,
        ILogger<SessionIndexReconciler> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var firstRun = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var relay = scope.ServiceProvider.GetRequiredService<ISessionIndexRelay>();
                var applied = await relay.RelayPendingAsync(200, stoppingToken).ConfigureAwait(false);
                if (applied > 0)
                {
                    _logger.LogWarning("在制索引对账追回 {Count} 条未决意图", applied);
                }

                if (firstRun)
                {
                    var rebuildTask = relay.RebuildFromRuntimeAsync(stoppingToken);
                    var rebuilt = rebuildTask is null ? 0 : await rebuildTask.ConfigureAwait(false);
                    firstRun = false;
                    if (rebuilt > 0)
                    {
                        _logger.LogWarning("启动恢复核对并重建在制索引 {Count} 项（含未完成意图与过期索引清理）", rebuilt);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "在制索引对账循环异常");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), _clock, stoppingToken).ConfigureAwait(false);
        }
    }
}
