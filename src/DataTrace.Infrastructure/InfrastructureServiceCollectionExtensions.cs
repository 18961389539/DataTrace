using DataTrace.Application.Alarms;
using DataTrace.Application.Assets;
using DataTrace.Application.DataQuality;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Acquisition;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Reporting;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Application.Storage;
using DataTrace.Application.Traceability;
using DataTrace.Application.Webhooks;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using DataTrace.Infrastructure.Evaluation;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Reporting;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Application.Backup;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Diagnostics;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Events;
using DataTrace.Domain.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Quartz;

namespace DataTrace.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    /// <summary>
    /// Identity 的账号策略：密码规则、用户名字符集、登录失败锁定。
    /// </summary>
    /// <remarks>
    /// 单独抽出来是给测试用的：用户管理页的用例要一套真 Identity，
    /// 策略若在测试里另写一份，就会在产品收紧规则之后继续"绿着"。
    /// 调用前必须先注册 <see cref="ConfigDbContext"/>。
    /// </remarks>
    public static IdentityBuilder AddDataTraceIdentity(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        var security = (configuration?.GetSection(IdentitySecurityOptions.SectionName).Get<IdentitySecurityOptions>()
            ?? new IdentitySecurityOptions()).Normalize();
        services.AddSingleton(security);
        services.AddSingleton(security.Password);
        services.AddSingleton(security.Lockout);
        // 安全戳校验间隔设为零：Cookie 认证每次请求都对照当前安全戳与账号状态，
        // 角色变更、禁用或重置密码（均会更新安全戳）后旧会话立即失效。
        services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);

        return services.AddIdentity<ApplicationUser, IdentityRole>(options =>
            {
                // 密码策略与锁定策略统一来自 IdentitySecurityOptions（配置节 Identity）。
                options.Password.RequiredLength = security.Password.RequiredLength;
                options.Password.RequireUppercase = security.Password.RequireUppercase;
                options.Password.RequireLowercase = security.Password.RequireLowercase;
                options.Password.RequireDigit = security.Password.RequireDigit;
                options.Password.RequireNonAlphanumeric = security.Password.RequireNonAlphanumeric;
                options.Password.RequiredUniqueChars = security.Password.RequiredUniqueChars;
                options.User.RequireUniqueEmail = false;
                // 用户名字符集与页面前置校验同源（UserNameRules）：两边各写一套时，
                // 页面放行了中文或 #，提交到 Identity 才以 InvalidUserName 失败。
                options.User.AllowedUserNameCharacters = UserNameRules.AllowedCharacters;
                // 注意：Program 的登录端点必须传 lockoutOnFailure: true 才会计数，否则这里配了也不生效。
                options.Lockout.AllowedForNewUsers = security.Lockout.AllowedForNewUsers;
                options.Lockout.MaxFailedAccessAttempts = security.Lockout.MaxFailedAccessAttempts;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(security.Lockout.Minutes);
            })
            .AddEntityFrameworkStores<ConfigDbContext>()
            .AddClaimsPrincipalFactory<ApplicationUserClaimsPrincipalFactory>()
            .AddDefaultTokenProviders();
    }

    public static IServiceCollection AddDataTraceInfrastructure(
        this IServiceCollection services,
        string dataRoot,
        IConfiguration? configuration = null)
    {
        Directory.CreateDirectory(dataRoot);
        var storageCapacity = (configuration?.GetSection(StorageCapacityOptions.SectionName).Get<StorageCapacityOptions>()
            ?? new StorageCapacityOptions()).Normalize();
        var spoolPath = DataRootPaths.ResolveSpool(dataRoot, storageCapacity.SpoolPath);
        var emergencyDirectory = DataRootPaths.ResolveOptional(dataRoot, storageCapacity.EmergencyCachePath);
        var emergencyNetworkDirectory = DataRootPaths.ResolveOptional(dataRoot, storageCapacity.EmergencyNetworkPath);
        try
        {
            Directory.CreateDirectory(spoolPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 缓存目录不可写时不能让整个应用启动失败：由 UnavailableSpoolStore + 应急缓存/内存保护接管。
        }

        services.AddSingleton<IDomainEventPublisher>(_ => new InMemoryDomainEventPublisher());
        var dataRootPaths = new DataRootPaths(dataRoot, spoolPath, emergencyDirectory, emergencyNetworkDirectory);
        services.AddSingleton(dataRootPaths);
        services.AddSingleton<IAcquisitionCaptureStore>(sp => new FileAcquisitionCaptureStore(
            Path.Combine(sp.GetRequiredService<DataRootPaths>().Root, "acquisition-captures")));
        services.AddSingleton<IPlcRecordingStore>(sp => new FilePlcRecordingStore(
            Path.Combine(sp.GetRequiredService<DataRootPaths>().Root, "replays", "recordings")));
        services.AddSingleton<IPlcReplayReportStore>(sp => new FilePlcReplayReportStore(
            Path.Combine(sp.GetRequiredService<DataRootPaths>().Root, "replays", "reports")));
        services.AddSingleton<IDataMaintenanceBarrier, DataMaintenanceBarrier>();
        services.AddSingleton<IDatabaseBackupService, DatabaseBackupService>();
        services.AddSingleton<IRestoreDrillService>(sp => new RestoreDrillService(
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetRequiredService<IOptionsMonitor<BackupOptions>>(),
            sp.GetRequiredService<ILogger<RestoreDrillService>>()));
        services.AddQuartz();
        services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
        services.AddHostedService<DatabaseBackupScheduleService>();
        services.AddHostedService<AutoRestoreDrillHostedService>();
        services.AddSingleton(sp => new RemoteBackupReplicator(
            [new LocalDirectoryRemoteTransport()],
            Path.Combine(dataRoot, "backups", "remote-replication.jsonl")));
        services.AddSingleton(sp => new RetentionPreviewService(sp.GetRequiredService<DataRootPaths>().Root));
        var storageLifecycle = (configuration?.GetSection(StorageLifecycleOptions.SectionName).Get<StorageLifecycleOptions>()
            ?? new StorageLifecycleOptions());
        if (string.IsNullOrWhiteSpace(storageLifecycle.CustomerId))
        {
            storageLifecycle.CustomerId = configuration?.GetValue<string>("Customer:CustomerId") ?? "";
        }

        if (string.IsNullOrWhiteSpace(storageLifecycle.LineName))
        {
            storageLifecycle.LineName = configuration?.GetValue<string>("Customer:LineName")
                                        ?? configuration?.GetValue<string>("LineName") ?? "";
        }

        storageLifecycle = storageLifecycle.Normalize();
        services.AddSingleton(storageLifecycle);
        services.AddSingleton<IStorageGovernanceService>(sp => new StorageGovernanceService(
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetRequiredService<RuntimeDbFactory>(),
            sp.GetService<IDbContextFactory<ConfigDbContext>>(),
            sp.GetRequiredService<IDataMaintenanceBarrier>(),
            storageLifecycle,
            sp.GetService<TimeProvider>(),
            configuration?.GetValue<string>("DataTrace:Database:Provider"),
            configuration?.GetValue<string>("DataTrace:Database:ConnectionString")));
        services.AddHostedService<StorageLifecycleHostedService>();

        var configPath = Path.Combine(dataRoot, "config.db");
        var runtimePath = Path.Combine(dataRoot, "runtime");
        PersistenceBoundary.Validate();
        PersistenceBoundary.ValidateLayout(configPath, runtimePath);

        var queryTimeoutSeconds = configuration?.GetValue<int?>("DataTrace:Persistence:QueryTimeoutSeconds") ?? 30;
        var maxConcurrentMonthReads = configuration?.GetValue<int?>("DataTrace:Persistence:MaxConcurrentMonthReads") ?? 4;
        var queryOptions = new RuntimeQueryOptions
        {
            DefaultTimeout = queryTimeoutSeconds > 0 ? TimeSpan.FromSeconds(queryTimeoutSeconds) : TimeSpan.Zero,
            MaxConcurrentMonthReads = maxConcurrentMonthReads > 0 ? Math.Min(maxConcurrentMonthReads, 32) : 4
        };
        services.AddSingleton(queryOptions);

        var reportCacheOptions = (configuration?.GetSection(ReportCacheOptions.SectionName).Get<ReportCacheOptions>()
            ?? new ReportCacheOptions()).Normalize();
        services.AddSingleton(reportCacheOptions);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IReportResultCache>(sp => new ReportResultCache(
            sp.GetRequiredService<ReportCacheOptions>()));
        var reportExportOptions = (configuration?.GetSection(ReportExportOptions.SectionName).Get<ReportExportOptions>()
            ?? new ReportExportOptions()).Normalize();
        services.AddSingleton(reportExportOptions);
        services.AddSingleton<IReportExportQueue>(sp => new ReportExportQueue(
            sp.GetRequiredService<ReportExportOptions>(),
            sp.GetRequiredService<TimeProvider>()));

        var curvePath = Path.Combine(dataRoot, "curves");
        var archivePath = Path.Combine(dataRoot, "archive");

        // optionsLifetime 必须是 Singleton：下面的工厂也是单例，它注入的就是这份 options，
        // 让单例去解析一个 scoped 服务会在运行时直接报"不能从根容器解析 scoped 服务"。
        services.AddDbContext<ConfigDbContext>(
            options => options.UseSqlite($"Data Source={configPath}"),
            optionsLifetime: ServiceLifetime.Singleton);

        // 只读查询走工厂：每次查询一个自己的 context，读与读、读与写互不干扰。
        // scoped 的那个在 Blazor Server 里是整个电路共用的（EF 的 DbContext 不支持并发），
        // 读也挤在它上面时，页面上任何并行取数都会撞车，配置读被迫串行（见 ConfigRepository.ReadAsync）。
        services.AddDbContextFactory<ConfigDbContext>(options => options.UseSqlite($"Data Source={configPath}"));

        services.AddDataTraceIdentity(configuration);

        services.AddSingleton(sp => new RuntimeDbFactory(
            runtimePath,
            sp.GetService<Microsoft.Extensions.Logging.ILogger<RuntimeDbFactory>>()));
        // 单例：跨月读取闸门需要在所有请求/后台任务之间共享，限制同时打开的月库数量。
        services.AddSingleton<RuntimeQueryService>();
        services.AddSingleton<IRuntimeMonthRecovery, RuntimeMonthRecovery>();
        services.AddSingleton(storageCapacity);
        services.AddSingleton<IStorageConsistencyTracker, StorageConsistencyTracker>();
        services.AddSingleton<IStorageMaintenanceService>(sp => new StorageMaintenanceService(
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetRequiredService<RuntimeDbFactory>(),
            storageCapacity,
            sp.GetRequiredService<IDataMaintenanceBarrier>(),
            sp.GetService<IDbContextFactory<ConfigDbContext>>()));
        services.AddSingleton(sp => new CurveFileStore(curvePath, storageCapacity));
        services.AddSingleton<ICurveFileStore>(sp => sp.GetRequiredService<CurveFileStore>());
        services.AddSingleton(sp => new CollectArchiveFileStore(archivePath, storageCapacity));
        services.AddSingleton<ICollectArchiveStore>(sp => sp.GetRequiredService<CollectArchiveFileStore>());
        services.AddSingleton<IStorageUsageMonitor, StorageUsageMonitor>();
        services.AddHostedService<StorageUsageReconcileHostedService>();
        FileSpoolStore? fileSpoolStore = null;
        Exception? spoolInitError = null;
        try
        {
            fileSpoolStore = new FileSpoolStore(
                spoolPath,
                storageCapacity.MaxSpoolTotalBytes,
                storageCapacity.MaxSpoolFileBytes,
                storageCapacity.MinFreeDiskBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            spoolInitError = ex;
        }

        var spoolStore = fileSpoolStore is not null
            ? (ISpoolStore)fileSpoolStore
            : new UnavailableSpoolStore(spoolPath, spoolInitError?.Message ?? "目录不可用", storageCapacity.MaxSpoolTotalBytes);
        var spoolCapacity = fileSpoolStore?.Capacity
                            ?? ((UnavailableSpoolStore)spoolStore).Capacity;
        services.AddSingleton(spoolStore);
        // 应急缓存：月库与本地 spool 同时失效后的预分配持久化层（独立物理盘 + 备用网络存储）。
        services.AddSingleton<IEmergencyCacheStore>(sp =>
            FileEmergencyCacheStore.FromOptions(
                sp.GetRequiredService<StorageCapacityOptions>(),
                sp.GetRequiredService<DataRootPaths>()));
        services.AddSingleton(sp => new SpoolQueueMaintenanceService(
            spoolPath,
            sp.GetRequiredService<ISpoolStore>(),
            configuration?.GetSection("Spool:Maintenance").Get<SpoolMaintenancePolicy>(),
            alert => sp.GetService<ILogger<SpoolQueueMaintenanceService>>()?.LogWarning(
                "补传队列告警 {Kind}: {Message}", alert.Kind, alert.Message)));
        // 积压 Gauge：补传队列的件数与最老一条的滞留秒数。回调只在监控端拉取时执行，
        // 只做目录枚举（无内容解析），秒级轮询也不构成负担。
        PersistenceMetrics.RegisterSpoolBacklogGauges(() =>
            fileSpoolStore is not null
                ? fileSpoolStore.DescribeSnapshot()
                : spoolStore.DescribeAsync().GetAwaiter().GetResult());
        // 队列容量登记表（改进项 5）：六类队列共用，诊断页与报警读同一份快照。
        var capacityRegistry = new DataTrace.Domain.Operations.QueueCapacityRegistry();
        capacityRegistry.Register(spoolCapacity);
        services.AddSingleton(capacityRegistry);
        services.AddSingleton<IMesOutboxQueue>(sp =>
        {
            var queue = new MesOutboxQueue(
                sp.GetRequiredService<IDbContextFactory<ConfigDbContext>>(),
                sp.GetRequiredService<IDataMaintenanceBarrier>(),
                sp.GetService<IDomainEventPublisher>());
            // MES Outbox 容量守卫登记进总表，诊断页与报警同源。
            capacityRegistry.Register(queue.Capacity);
            return queue;
        });
        services.AddSingleton<IMesOutboxRelay>(sp => new MesOutboxRelay(
            sp.GetRequiredService<RuntimeDbFactory>(),
            sp.GetRequiredService<IMesOutboxQueue>(),
            sp.GetService<IDataMaintenanceBarrier>(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddScoped<IMesReconciliationService, MesReconciliationService>();
        // 故障诊断助手：证据收集 → 规则判定 → 建议。规则引擎与建议服务是纯逻辑，
        // 放单例；收集器要读月库与配置库，跟随作用域。
        services.AddSingleton<DiagnosticRuleEngine>();
        services.AddSingleton<IFaultSuggestionService, RuleBasedFaultSuggestionService>();
        services.AddSingleton(new FaultDiagnosisOptions());
        services.AddScoped<IFaultTopologyReader, FaultTopologyReader>();
        services.AddScoped<IFaultAlarmReader, FaultAlarmReader>();
        services.AddScoped<IFaultEvidenceCollector, FaultEvidenceCollector>();
        services.AddScoped<IFaultAnalysisService, FaultAnalysisService>();
        // 独立装配基础设施（如后台任务、诊断范围）时也要能解析故障证据采集器；
        // 正式采集器注册真实实现时会覆盖这份无操作默认实现。
        services.TryAddSingleton<ICollectorDiagnostics, NullCollectorDiagnostics>();
        services.TryAddSingleton<ICollectFailureEvidenceSource, NullCollectFailureEvidenceSource>();
        // 在制索引意图对账：启动对账 + 周期兜底（见 SessionIndexReconciler）。
        // 必须是 Scoped：它依赖 Scoped 的 IActiveSessionStore（持 ConfigDbContext），
        // 注册成 Singleton 会在 Development 的 ValidateScopes 下直接让 builder.Build() 失败。
        services.AddScoped<ISessionIndexRelay, SessionIndexRelay>();
        // 待确认回写留证：采集幂等的月库存取。
        services.AddSingleton<IPendingWriteBackStore, PendingWriteBackStore>();
        // 统一事件接收表：五阶段处理状态持久化与跨月事件身份幂等存储。
        services.AddSingleton<ICollectionEventReceiptStore, CollectionEventReceiptStore>();
        // 双持久化失效时无法证明的设备事件留痕（独立于月库与 spool，并镜像到应急缓存目录）。
        services.AddSingleton<IUnprovenDeviceEventStore>(sp => new FileUnprovenDeviceEventStore(
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetRequiredService<StorageCapacityOptions>()));
        // 五类积压统一汇总：诊断、报警与启动对账共用。
        services.AddSingleton<ICollectionBacklogService>(sp => new CollectionBacklogService(
            sp.GetRequiredService<ISpoolStore>(),
            sp.GetRequiredService<IPendingWriteBackStore>(),
            sp.GetService<IMemoryHoldSource>(),
            sp.GetService<IUnprovenDeviceEventStore>(),
            sp.GetService<SpoolQueueMaintenanceService>(),
            sp.GetService<IEmergencyCacheStore>()));
        services.AddSingleton<IDataGapReportService>(sp => new DataGapReportService(
            sp.GetRequiredService<ICollectionBacklogService>(),
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetService<IUnprovenDeviceEventStore>()));
        // 基线缓存必须是单例：后台服务写、采集流水线读，两边看到的必须是同一份。
        services.AddSingleton<ICurveBaselineCache, CurveBaselineCache>();

        var reviewSection = configuration?.GetSection("ConfigurationDualReview");
        if (reviewSection is null || !reviewSection.GetChildren().Any())
        {
            reviewSection = configuration?.GetSection("DataTrace:ConfigurationDualReview");
        }
        var dualReviewPolicy = reviewSection is not null && reviewSection.GetChildren().Any()
            ? reviewSection.Get<ConfigurationDualReviewPolicy>() ?? ConfigurationDualReviewPolicy.Production
            : ConfigurationDualReviewPolicy.Production;
        services.AddSingleton(dualReviewPolicy);
        services.AddSingleton<IConfigurationRuntimeReloadState, ConfigurationRuntimeReloadState>();
        services.AddScoped<IConfigRepository, ConfigRepository>();
        services.AddSingleton<DataTrace.Application.Runtime.ILineRecordStore, LineRecordStore>();
        services.AddScoped<ICurrentWorkOrderReader, CurrentWorkOrderReader>();
        services.AddScoped<IWorkOrderProgressService, WorkOrderProgressService>();
        services.AddScoped<IWorkOrderAssociationService, WorkOrderAssociationService>();
        services.AddScoped<IIdentitySessionValidator, IdentitySessionValidator>();
        services.AddScoped<IIdentityAccountDirectory, IdentityAccountDirectory>();
        services.AddScoped<IStepUpVerifier, StepUpVerifier>();
        services.AddScoped<IMcpTokenStore, McpTokenStore>();
        services.AddScoped<WebhookStore>();
        services.AddScoped<IWebhookSubscriptionStore>(sp => sp.GetRequiredService<WebhookStore>());
        services.AddScoped<IWebhookEventPublisher>(sp => sp.GetRequiredService<WebhookStore>());
        services.AddScoped<IWebhookOutboxStore>(sp => sp.GetRequiredService<WebhookStore>());
        services.AddScoped<IConfigurationChanges>(sp => new ConfigurationChangeService(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetRequiredService<IAuditLogger>(),
            sp.GetService<IConfigurationAuthorizer>(),
            sp.GetService<IDataMaintenanceBarrier>(),
            sp.GetService<IRuntimeStatusHub>(),
            sp.GetService<ICurveBaselineCache>(),
            sp.GetRequiredService<ConfigurationDualReviewPolicy>(),
            sp.GetRequiredService<IConfigurationRuntimeReloadState>(),
            sp.GetRequiredService<IConfigurationVersionService>(),
            sp.GetRequiredService<IConfigurationDualReviewService>(),
            sp.GetService<IAssetManagementService>()));
        services.AddScoped<IConfigurationPostPublishVerifier>(sp => new ConfigurationPostPublishVerifier(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetService<ICollectQuery>(),
            sp.GetService<IConfigurationRuntimeReloadState>()));
        services.AddScoped<IConfigurationVersionService>(sp => new ConfigurationVersionService(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetService<ICollectQuery>(),
            sp.GetService<IConfigurationAuthorizer>(),
            sp.GetService<IDomainEventPublisher>(),
            sp.GetRequiredService<ConfigurationDualReviewPolicy>(),
            sp.GetRequiredService<IRecipeRecalculationService>(),
            sp.GetService<IConfigurationPostPublishVerifier>(),
            sp.GetService<IConfigurationRuntimeReloadState>()));
        services.AddScoped<ISettingsSave, SettingsSaveService>();
        services.AddScoped<IUserAdministration, UserAdministration>();
        services.AddScoped<IConfigurationAuthorizer, ConfigurationAuthorizer>();
        services.AddScoped<IAuditLogger, AuditLogger>();
        services.AddScoped<IAssetRepository, AssetRepository>();
        services.AddScoped<IAssetManagementService, AssetManagementService>();
        services.AddScoped<IAlarmActorDirectory, AlarmActorDirectory>();
        services.AddScoped<IAlarmIncidents, AlarmIncidentStore>();
        services.AddScoped<IQualityIncidentService, QualityIncidentStore>();
        // 智能不良原因分析：只读取数 + 纯统计比较；阈值集中在一份配置里，页面与分析器同源。
        services.AddSingleton(new DefectCauseAnalysisOptions());
        services.AddScoped<IDefectAnalysisDataSource, DefectAnalysisDataSource>();
        services.AddScoped<IDefectCauseAnalysisService>(sp => new DefectCauseAnalysisService(
            sp.GetRequiredService<IDefectAnalysisDataSource>(),
            sp.GetRequiredService<DefectCauseAnalysisOptions>()));
        // 质量趋势预测与提前预警：只读趋势点 + 纯算法引擎（EWMA/CUSUM/线性回归/滑动标准差/变点检测）。
        services.AddSingleton(new TrendPredictionOptions());
        services.AddScoped<ITrendPredictionService>(sp => new TrendPredictionService(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetRequiredService<IRuntimeAnalytics>(),
            sp.GetRequiredService<TrendPredictionOptions>()));
        // 智能交接班：自动草稿由后台任务在班次结束后生成，页面可补充、确认接收并导出 PDF。
        services.AddScoped<IShiftHandoverContentGenerator, ShiftHandoverContentGenerator>();
        services.AddScoped<IShiftHandoverService>(sp => new ShiftHandoverService(
            sp.GetRequiredService<IDbContextFactory<ConfigDbContext>>(),
            sp.GetRequiredService<IShiftHandoverContentGenerator>(),
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetRequiredService<IAuditLogger>(),
            sp.GetService<TimeProvider>()));
        services.AddHostedService<ShiftHandoverAutoDraftService>();
        // 数据质量中心：11 类异常检测、按产线/工站评分、每日自动报告与隔离/修复/忽略双侧审计。
        services.AddSingleton(new DataQualityDetectionOptions());
        services.AddScoped<IDataQualityService>(sp => new DataQualityService(
            sp.GetRequiredService<IDbContextFactory<ConfigDbContext>>(),
            sp.GetRequiredService<RuntimeDbFactory>(),
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetService<IDataGapReportService>(),
            sp.GetService<IMesReconciliationService>(),
            sp.GetRequiredService<DataQualityDetectionOptions>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<DataQualityService>>()));
        services.AddHostedService<DataQualityDailyJob>();
        // 设备故障知识库：案例沉淀、已关闭质量异常单预填、相似故障匹配与配置对比。
        services.AddScoped<IFaultKnowledgeService>(sp => new FaultKnowledgeService(
            sp.GetRequiredService<IDbContextFactory<ConfigDbContext>>(),
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetRequiredService<IAuditLogger>(),
            sp.GetService<TimeProvider>()));
        services.AddScoped<ITraceRouteService, ConfigTraceRouteService>();
        services.AddScoped<IProductTraceabilityService, ProductTraceabilityService>();
        services.AddScoped<IUniversalLookupService, UniversalLookupService>();
        // 应用服务模块增强：配置仿真/双人审核、报警风暴与屏蔽、采集回放、恢复操作台、MES 适配器。
        services.AddSingleton<ConfigurationSafetyAnalyzer>();
        services.AddSingleton<IConfigurationSimulationService, ConfigurationSimulationService>();
        services.AddScoped<IRecipeRecalculationService>(sp => new RecipeRecalculationService(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetService<IRuntimeStore>()));
        services.AddScoped<IConfigurationBacktestService>(sp => new ConfigurationBacktestService(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetService<IRuntimeAnalytics>()));
        services.AddScoped<IConfigurationDualReviewService>(sp => new ConfigurationDualReviewService(
            sp.GetRequiredService<IConfigurationVersionService>(),
            sp.GetRequiredService<ConfigurationDualReviewPolicy>(),
            sp.GetService<IDomainEventPublisher>()));
        services.AddSingleton<AlarmStormCoordinator>();
        services.AddSingleton<AlarmSuppressionRegistry>();
        services.AddSingleton<ICollectionReplayService, CollectionReplayService>();
        services.AddScoped<RecoveryConsoleService>();
        services.AddSingleton<DataRepairService>();
        services.AddSingleton<IDatabaseDialectAdapter, SqliteDialectAdapter>();
        services.AddSingleton<IMesInterfaceMetricsTracker, MesInterfaceMetricsTracker>();
        services.AddSingleton<IMesClient, NullMesClient>();
        services.AddSingleton<IMesPayloadSerializer, JsonMesPayloadSerializer>();
        services.AddSingleton<IMesResponseInterpreter, DefaultMesResponseInterpreter>();
        services.AddSingleton<IMesRetryPolicy, DefaultMesRetryPolicy>();
        services.AddScoped<AuditRetentionArchiveService>();
        services.AddScoped<IAuditRetention>(sp => sp.GetRequiredService<AuditRetentionArchiveService>());
        services.AddScoped<IActiveSessionStore, ActiveSessionStore>();
        // 流水号生成现在无状态（自增交给数据库），注册为单例：
        // 它的实例级锁不再承担互斥职责，作用域生命周期只会有误导性。
        services.AddSingleton<ISerialNumberGenerator, SerialNumberGenerator>();
        services.AddSingleton<IBusinessTimeZoneProvider, ConfigBusinessTimeZoneProvider>();
        services.AddScoped<IDatabaseInventoryService, DatabaseInventoryService>();
        services.AddScoped<RuntimeStore>();
        services.AddScoped<IRuntimeStore>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<ICollectWriter>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<ICollectQuery>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IRuntimeAnalytics>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IRuntimeRetention>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IPalletSessionRecoveryStore>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IReportService, ReportService>();
        services.AddScoped<DataTrace.Application.Reporting.Oee.IOeeService, OeeService>();
        services.AddScoped<ISpcService, SpcService>();
        services.AddScoped<CurveTemplateService>();
        services.AddScoped<ICurveTemplateService>(sp => sp.GetRequiredService<CurveTemplateService>());
        services.AddScoped<CurveAnalysisService>();
        services.AddScoped<ICurveAnalysisService>(sp => sp.GetRequiredService<CurveAnalysisService>());
        services.AddScoped<ICurveBaselineVersionService>(sp => sp.GetRequiredService<CurveTemplateService>());
        services.AddScoped<DatabaseSeeder>();

        services.AddSingleton(sp =>
        {
            var hub = new RuntimeStatusHub();
            // 实时事件队列容量守卫跟着 Hub 一起登记，诊断页能看到挤出数与最老任务信息。
            capacityRegistry.Register(hub.RealtimeCapacity);
            return hub;
        });
        services.AddSingleton<IRuntimeStatusHub>(sp => sp.GetRequiredService<RuntimeStatusHub>());
        services.AddSingleton<ICollectEventBus>(sp => sp.GetRequiredService<RuntimeStatusHub>());
        // 健康登记处：心跳与业务就绪分开，各子系统上报后汇总为统一健康状态。
        services.AddSingleton<ICollectorHealthAggregator, CollectorHealthAggregator>();

        // 停机阶段 7（关闭数据库）参与方：释放 SQLite 连接池句柄。
        services.AddSingleton<Application.Runtime.IShutdownParticipant, Persistence.DatabaseShutdownParticipant>();

        return services;
    }
}
