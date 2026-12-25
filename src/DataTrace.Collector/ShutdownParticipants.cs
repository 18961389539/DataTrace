using DataTrace.Application.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 辅助后台服务收尾（停机阶段 4「保存中间状态」的组成部分）：
/// 以统一预算停掉除采集宿主、MES 出站与停机流水线之外的所有后台服务
/// （补传重放、索引对账、保留清理、基线刷新、仿真、报警、备份调度、Quartz 等），
/// 让它们把该写的写完再退出 —— 阶段 7 关数据库时不允许还有后台任务在用库。
/// </summary>
/// <remarks>
/// 服务集合延迟到执行时解析：构造期解析 <see cref="IEnumerable{IHostedService}"/> 会与
/// <see cref="ShutdownPipelineHostedService"/> 的构造形成环。
/// </remarks>
public sealed class HostedServiceDrainParticipant : IShutdownParticipant, IShutdownDiagnosticParticipant
{
    private readonly IServiceProvider _services;
    private readonly ILogger<HostedServiceDrainParticipant>? _logger;
    private readonly List<string> _incompleteServices = new();

    public HostedServiceDrainParticipant(IServiceProvider services, ILogger<HostedServiceDrainParticipant>? logger = null)
    {
        _services = services;
        _logger = logger;
    }

    public string Name => "辅助后台服务";

    public IReadOnlySet<ShutdownPhase> Phases { get; } = new HashSet<ShutdownPhase>
    {
        ShutdownPhase.SaveIntermediateState
    };

    public IReadOnlyList<string> GetIncompleteTasks() => _incompleteServices;

    public async Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
    {
        _incompleteServices.Clear();
        foreach (var service in _services.GetServices<IHostedService>())
        {
            if (service is CollectionHostedService or MesOutboxProcessor or ShutdownPipelineHostedService)
            {
                continue;
            }

            try
            {
                await service.StopAsync(budgetToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                var name = service.GetType().Name;
                _incompleteServices.Add($"后台服务({name}: 停机超时)");
                _logger?.LogWarning("{Service} 收尾达到停机预算，继续停其余服务", name);
            }
            catch (Exception ex)
            {
                var name = service.GetType().Name;
                _incompleteServices.Add($"后台服务({name}: {ex.Message})");
                _logger?.LogError(ex, "{Service} 收尾失败，继续停其余服务", name);
            }
        }
    }
}

/// <summary>
/// 停机流水线宿主封装：停机时执行 8 阶段序列（改进项 3）。
/// 必须最后注册 —— 宿主按注册逆序停机，流水线要第一个跑才能统揽全局。
/// </summary>
public sealed class ShutdownPipelineHostedService : IHostedService
{
    private readonly ShutdownPipeline _pipeline;
    private readonly ILogger<ShutdownPipelineHostedService>? _logger;
    private readonly TimeProvider _clock;

    public ShutdownPipelineHostedService(
        ShutdownPipeline pipeline,
        ILogger<ShutdownPipelineHostedService>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _pipeline = pipeline;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var report = await _pipeline.RunAsync(cancellationToken).ConfigureAwait(false);
        if (report.HasFailure || report.TimedOut || report.IncompleteTasks.Count > 0)
        {
            _logger?.LogWarning(
                "停机流水线完成：超时={TimedOut}，失败步骤={Failed}，未完成任务={Incomplete}",
                report.TimedOut,
                report.Steps.Count(s => !s.Succeeded),
                report.IncompleteTasks.Count > 0 ? string.Join("；", report.IncompleteTasks) : "无");
        }
    }
}
