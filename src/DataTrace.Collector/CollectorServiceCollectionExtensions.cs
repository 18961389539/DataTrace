using DataTrace.Application.Acquisition;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Domain.Validation;
using DataTrace.Plc;
using DataTrace.Plc.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DataTrace.Collector;

public static class CollectorServiceCollectionExtensions
{
    public static IHttpClientBuilder AddDataTraceMesHttpClient(this IServiceCollection services)
    {
        services.AddSingleton<MesSimulationController>();
        services.AddSingleton<IMesSimulationController>(sp => sp.GetRequiredService<MesSimulationController>());
        services.AddTransient<SimulatedMesHttpMessageHandler>();
        var client = services.AddHttpClient("mes", http => http.Timeout = Timeout.InfiniteTimeSpan);
        client.AddHttpMessageHandler<SimulatedMesHttpMessageHandler>();
        client.AddStandardResilienceHandler(options =>
        {
            options.Retry.ShouldHandle = _ => ValueTask.FromResult(false);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(SettingsLimits.MaxMesTimeoutSeconds);
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(SettingsLimits.MaxMesTimeoutSeconds);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(SettingsLimits.MaxMesTimeoutSeconds * 2);
        });
        return client;
    }

    public static IServiceCollection AddDataTraceCollector(this IServiceCollection services, IConfiguration? configuration = null)
    {
        services.AddDataTraceMesHttpClient();
        var replayOptions = (configuration?.GetSection(SpoolReplayOptions.SectionName).Get<SpoolReplayOptions>()
            ?? new SpoolReplayOptions()).Normalize();
        services.AddSingleton(replayOptions);
        var mesOptions = (configuration?.GetSection(MesOutboxProcessorOptions.SectionName).Get<MesOutboxProcessorOptions>()
            ?? new MesOutboxProcessorOptions()).Normalize();
        services.AddSingleton(mesOptions);
        services.TryAddSingleton<PlcWriteGuardRegistry>();
        services.AddSingleton<ICollectFailureEvidenceStore, CollectFailureEvidenceStore>();
        // 失败留证的窄投影：诊断服务要把它和月库、报警放在一起看，
        // 但不能反向依赖采集器程序集，因此这里只暴露应用层定义的端口。
        services.AddSingleton<ICollectFailureEvidenceSource, CollectFailureEvidenceSource>();
        services.AddSingleton<PlcRecordingCoordinator>();
        services.AddSingleton<IPlcRecordingController>(sp => sp.GetRequiredService<PlcRecordingCoordinator>());
        services.AddScoped<ICollectionSessionReplayService, CollectionReplayService>();
        services.AddSingleton<StationCollectPipeline>();
        services.AddSingleton<IMemoryHoldSource>(sp => sp.GetRequiredService<StationCollectPipeline>());
        services.AddScoped<IConfirmationRecoveryService, ConfirmationRecoveryService>();
        services.AddScoped<CurveBaselineFactory>();
        services.AddSingleton<CollectionHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<CollectionHostedService>());
        services.AddSingleton<LineSimulatorHostedService>();
        services.AddSingleton<ILineSimulator>(sp => sp.GetRequiredService<LineSimulatorHostedService>());
        services.AddHostedService(sp => sp.GetRequiredService<LineSimulatorHostedService>());
        services.AddScoped<IHistoricalSimulationService, HistoricalSimulationService>();
        // 运行时观测：采集循环写、诊断页读。单例，两边拿到的是同一份。
        services.AddSingleton<CollectorDiagnostics>();
        services.AddSingleton<ICollectorDiagnostics>(sp => sp.GetRequiredService<CollectorDiagnostics>());
        // 工站试读：只读读一次该工站的数据，复用采集队列与同一套读取/解码件。
        services.AddSingleton<IPlcQueueAccess>(sp => sp.GetRequiredService<CollectionHostedService>());
        services.AddSingleton<IStationTrialReader, StationTrialReader>();
        // 采集策略扩展：记录存档（无持久化介质时回退内存）、执行核心、手动入口与后台调度。
        services.TryAddSingleton<IAcquisitionCaptureStore, InMemoryAcquisitionCaptureStore>();
        services.AddSingleton<AcquisitionStrategyProcessor>();
        services.AddSingleton<IAcquisitionStrategyOperations, AcquisitionStrategyOperations>();
        services.AddHostedService<AcquisitionStrategyHostedService>();
        // 试读并发闸门：连接页读取测试、工站试读、点位单点试读共用同一实例，同一台 PLC 同时只允许一个试读在途。
        services.AddSingleton<TrialRequestGate>();
        // 受控只读性能验证：低优先级只读、硬预算限制，与试读共用串行闸门。
        services.AddSingleton(PlcReadPerformanceTestPolicy.Default);
        services.AddSingleton<IPlcReadPerformanceVerifier, PlcReadPerformanceVerifier>();
        // 点位编辑弹窗的单点只读试读：解码与判定复用 TrialTagDecoder，与正式采集同口径。
        services.AddSingleton<ITagTrialReader, TagTrialReader>();
        // 连接页读取测试：有队列就复用，没有才临时连一次。与工站试读共用队列出口与并发闸门。
        services.AddSingleton<IPlcConnectionProbe, PlcConnectionProbe>();
        // 补传重放：后台循环与手动补传必须共用同一个执行器，否则同一条缓存会被并发写两遍。
        services.AddSingleton<SpoolReplayRunner>();
        services.AddHostedService<SpoolReplayService>();
        // MES 出站：自注册 + 工厂挂载，让停机流水线（IShutdownParticipant）拿到同一实例。
        services.AddSingleton<MesOutboxProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<MesOutboxProcessor>());
        // 在制索引意图对账：启动先跑一轮，回收硬退出窗口留下的未决索引更新。
        services.AddHostedService<SessionIndexReconciler>();
        services.AddHostedService<RetentionHostedService>();
        services.AddHostedService(sp => new CurveBaselineRefresher(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<DataTrace.Application.Evaluation.ICurveBaselineCache>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CurveBaselineRefresher>>(),
            requireApproval: true));
        // 智能点位诊断：缓存单例（页面读），分析服务按作用域拿配置/月库，后台定期刷新。
        services.AddSingleton<DataTrace.Application.Diagnostics.ITagQualityDiagnosisCache, DataTrace.Application.Diagnostics.TagQualityDiagnosisCache>();
        services.AddScoped<DataTrace.Application.Diagnostics.ITagQualityDiagnosisService, DataTrace.Application.Diagnostics.TagQualityDiagnosisService>();
        services.AddHostedService<TagQualityDiagnosisHostedService>();
        // 采集调度与故障注入：容器与采集服务注入同一实例，诊断页/策略配置看到的隔离状态必须与采集器一致。
        services.TryAddSingleton<CollectionScheduler>();
        services.TryAddSingleton<StationIsolationGovernor>();
        services.AddSingleton(new CollectorFaultInjector());
        services.AddSingleton<INonProductionWorkGate>(sp => sp.GetRequiredService<CollectionHostedService>());
        // 现场网络与时钟诊断：独立低频探测 + 低优先级时钟读取，不影响正常采集。
        services.TryAddSingleton<INtpStatusProvider, NtpStatusProvider>();
        services.AddSingleton<NetworkAndClockDiagnosticService>();
        services.AddSingleton<INetworkAndClockDiagnosticsStore>(sp => sp.GetRequiredService<NetworkAndClockDiagnosticService>());
        services.AddHostedService(sp => sp.GetRequiredService<NetworkAndClockDiagnosticService>());
        return services;
    }

    /// <summary>
    /// 停机流水线（改进项 3「完善停机流程」）：8 阶段显式序列 + 所有等待共享统一总超时。
    /// 必须在<b>所有</b> AddHostedService 之后调用 —— 宿主按注册逆序停机，流水线要第一个跑。
    /// </summary>
    /// <param name="totalTimeout">全部停机等待的总预算（默认 30 秒，与宿主 ShutdownTimeout 对齐）。</param>
    public static IServiceCollection AddDataTraceShutdownSequence(
        this IServiceCollection services,
        TimeSpan? totalTimeout = null)
    {
        services.AddSingleton(new ShutdownBudget(totalTimeout ?? TimeSpan.FromSeconds(30)));
        services.AddSingleton<HostedServiceDrainParticipant>();
        services.AddSingleton<IShutdownParticipant>(sp => sp.GetRequiredService<CollectionHostedService>());
        services.AddSingleton<IShutdownParticipant>(sp => sp.GetRequiredService<MesOutboxProcessor>());
        services.AddSingleton<IShutdownParticipant>(sp => sp.GetRequiredService<HostedServiceDrainParticipant>());
        services.AddSingleton<ShutdownPipeline>();
        services.AddSingleton<ShutdownPipelineHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<ShutdownPipelineHostedService>());
        return services;
    }
}
