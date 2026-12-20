using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Reporting;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Infrastructure.Evaluation;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Infrastructure.Reporting;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Application.Backup;
using DataTrace.Infrastructure.Backup;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Events;
using DataTrace.Domain.Validation;
using DataTrace.Infrastructure.Storage;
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
        services.AddSingleton<IDomainEventPublisher>(_ => new InMemoryDomainEventPublisher());
        services.AddSingleton(new DataRootPaths(dataRoot));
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

        var configPath = Path.Combine(dataRoot, "config.db");
        var runtimePath = Path.Combine(dataRoot, "runtime");
        PersistenceBoundary.Validate();
        PersistenceBoundary.ValidateLayout(configPath, runtimePath);

        var queryTimeoutSeconds = configuration?.GetValue<int?>("DataTrace:Persistence:QueryTimeoutSeconds") ?? 30;
        var queryOptions = new RuntimeQueryOptions
        {
            DefaultTimeout = queryTimeoutSeconds > 0 ? TimeSpan.FromSeconds(queryTimeoutSeconds) : TimeSpan.Zero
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
        var spoolPath = Path.Combine(dataRoot, "spool");
        var storageCapacity = (configuration?.GetSection(StorageCapacityOptions.SectionName).Get<StorageCapacityOptions>()
            ?? new StorageCapacityOptions()).Normalize();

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
        services.AddScoped<RuntimeQueryService>();
        services.AddSingleton<IRuntimeMonthRecovery, RuntimeMonthRecovery>();
        services.AddSingleton(storageCapacity);
        services.AddSingleton<IStorageConsistencyTracker, StorageConsistencyTracker>();
        services.AddSingleton<IStorageMaintenanceService>(sp => new StorageMaintenanceService(
            sp.GetRequiredService<DataRootPaths>(),
            sp.GetRequiredService<RuntimeDbFactory>(),
            storageCapacity,
            sp.GetRequiredService<IDataMaintenanceBarrier>()));
        services.AddSingleton<ICurveFileStore>(_ => new CurveFileStore(curvePath, storageCapacity));
        services.AddSingleton<ICollectArchiveStore>(_ => new CollectArchiveFileStore(archivePath, storageCapacity));
        var spoolStore = new FileSpoolStore(spoolPath, storageCapacity.MaxSpoolTotalBytes, storageCapacity.MaxSpoolFileBytes);
        services.AddSingleton<ISpoolStore>(spoolStore);
        services.AddSingleton(sp => new SpoolQueueMaintenanceService(
            spoolPath,
            sp.GetRequiredService<ISpoolStore>(),
            configuration?.GetSection("Spool:Maintenance").Get<SpoolMaintenancePolicy>(),
            alert => sp.GetService<ILogger<SpoolQueueMaintenanceService>>()?.LogWarning(
                "补传队列告警 {Kind}: {Message}", alert.Kind, alert.Message)));
        // 积压 Gauge：补传队列的件数与最老一条的滞留秒数。回调只在监控端拉取时执行，
        // 只做目录枚举（无内容解析），秒级轮询也不构成负担。
        PersistenceMetrics.RegisterSpoolBacklogGauges(spoolStore.DescribeSnapshot);
        // 队列容量登记表（改进项 5）：六类队列共用，诊断页与报警读同一份快照。
        var capacityRegistry = new DataTrace.Domain.Operations.QueueCapacityRegistry();
        capacityRegistry.Register(spoolStore.Capacity);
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
        services.AddSingleton<IMesOutboxRelay, MesOutboxRelay>();
        // 在制索引意图对账：启动对账 + 周期兜底（见 SessionIndexReconciler）。
        // 必须是 Scoped：它依赖 Scoped 的 IActiveSessionStore（持 ConfigDbContext），
        // 注册成 Singleton 会在 Development 的 ValidateScopes 下直接让 builder.Build() 失败。
        services.AddScoped<ISessionIndexRelay, SessionIndexRelay>();
        // 待确认回写留证：采集幂等的月库存取。
        services.AddSingleton<IPendingWriteBackStore, PendingWriteBackStore>();
        // 基线缓存必须是单例：后台服务写、采集流水线读，两边看到的必须是同一份。
        services.AddSingleton<ICurveBaselineCache, CurveBaselineCache>();

        services.AddScoped<IConfigRepository, ConfigRepository>();
        services.AddScoped<IIdentitySessionValidator, IdentitySessionValidator>();
        services.AddScoped<IIdentityAccountDirectory, IdentityAccountDirectory>();
        services.AddScoped<IStepUpVerifier, StepUpVerifier>();
        services.AddScoped<IMcpTokenStore, McpTokenStore>();
        services.AddScoped<IConfigurationChanges, ConfigurationChangeService>();
        services.AddScoped<IConfigurationVersionService>(sp => new ConfigurationVersionService(
            sp.GetRequiredService<IConfigRepository>(),
            sp.GetService<ICollectQuery>(),
            sp.GetService<IConfigurationAuthorizer>(),
            sp.GetService<IDomainEventPublisher>()));
        services.AddScoped<ISettingsSave, SettingsSaveService>();
        services.AddScoped<IUserAdministration, UserAdministration>();
        services.AddScoped<IConfigurationAuthorizer, ConfigurationAuthorizer>();
        services.AddScoped<IAuditLogger, AuditLogger>();
        services.AddScoped<IAlarmActorDirectory, AlarmActorDirectory>();
        services.AddScoped<IAlarmIncidents, AlarmIncidentStore>();
        services.AddScoped<IQualityIncidentService, QualityIncidentStore>();
        // 应用服务模块增强：配置仿真/双人审核、报警风暴与屏蔽、采集回放、恢复操作台、MES 适配器。
        services.AddSingleton<ConfigurationSafetyAnalyzer>();
        services.AddSingleton<IConfigurationSimulationService, ConfigurationSimulationService>();
        services.AddScoped<IConfigurationDualReviewService>(sp => new ConfigurationDualReviewService(
            sp.GetRequiredService<IConfigurationVersionService>(),
            sp.GetService<ConfigurationDualReviewPolicy>(),
            sp.GetService<IDomainEventPublisher>()));
        services.AddSingleton<AlarmStormCoordinator>();
        services.AddSingleton<AlarmSuppressionRegistry>();
        services.AddSingleton<ICollectionReplayService, CollectionReplayService>();
        services.AddScoped<RecoveryConsoleService>();
        services.AddSingleton<DataRepairService>();
        services.AddSingleton<IDatabaseDialectAdapter, SqliteDialectAdapter>();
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
        services.AddScoped<RuntimeStore>();
        services.AddScoped<IRuntimeStore>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<ICollectWriter>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<ICollectQuery>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IRuntimeAnalytics>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IRuntimeRetention>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IPalletSessionRecoveryStore>(sp => sp.GetRequiredService<RuntimeStore>());
        services.AddScoped<IReportService, ReportService>();
        services.AddScoped<ISpcService, SpcService>();
        services.AddScoped<ICurveTemplateService, CurveTemplateService>();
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
