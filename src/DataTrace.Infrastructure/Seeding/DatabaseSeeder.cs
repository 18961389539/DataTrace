using System.Security.Cryptography;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Application.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Seeding;

// 按职责拆成 partial 多文件：账号与主流程本文件，补表补列见 .Schema.cs，
// 脏数据清理见 .Maintenance.cs，演示产线见 .DemoLine.cs。
public sealed partial class DatabaseSeeder
{
    private readonly ConfigDbContext _db;
    private readonly IConfigRepository _configuration;

    private readonly UserManager<ApplicationUser> _users;

    private readonly RoleManager<IdentityRole> _roles;

    private readonly ILogger<DatabaseSeeder> _logger;

    public DatabaseSeeder(
        ConfigDbContext db,
        IConfigRepository configuration,
        UserManager<ApplicationUser> users,
        RoleManager<IdentityRole> roles,
        ILogger<DatabaseSeeder> logger)
    {
        _db = db;
        _configuration = configuration;
        _users = users;
        _roles = roles;
        _logger = logger;
    }

    /// <summary>
    /// 初始化配置库（迁移、旧库接管、角色与账号、演示产线）。
    /// </summary>
    /// <param name="users">
    /// 种子账号策略。默认种入口令写在源码里的演示账号，仅供开发/演示/测试；
    /// 生产必须显式传 <see cref="SeedUserOptions.Production"/>。
    /// </param>
    /// <param name="simulatorAutoRunSeed">新建库时写入的"启动即开仿真"初值。</param>
    /// <param name="seedDemoLine">
    /// 是否写入演示产线（模拟 PLC、演示工站与演示型号）。测试用固定产线时应显式关闭，
    /// 避免演示产线的后续扩张反过来破坏测试夹具与质量判定断言。
    /// </param>
    public async Task SeedAsync(
        SeedUserOptions? users = null,
        bool simulatorAutoRunSeed = true,
        CancellationToken cancellationToken = default,
        bool isProduction = false,
        bool seedDemoLine = true)
    {
        users ??= new SeedUserOptions();
        // 生产环境兜底：即使调用方误传 DemoUsers=true，也绝不把源码里的公开口令账号种进现场。
        if (isProduction && users.DemoUsers)
        {
            _logger.LogWarning("生产环境禁止初始化演示账号，已忽略 DemoUsers=true 配置");
            users = new SeedUserOptions { DemoUsers = false, AdminPassword = users.AdminPassword };
        }
        var needsLegacyBootstrap = MigrationBootstrap.NeedsLegacyBootstrap(_db);
        if (needsLegacyBootstrap)
        {
            await _db.Database.EnsureCreatedAsync(cancellationToken).ConfigureAwait(false);
            await EnsureAuditLogSchemaAsync(cancellationToken).ConfigureAwait(false);
            await EnsureAlarmSchemaAsync(cancellationToken).ConfigureAwait(false);
            await EnsureQualityIncidentSchemaAsync(cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "SimulatorAutoRun",
                "ALTER TABLE SystemSettings ADD COLUMN SimulatorAutoRun INTEGER NOT NULL DEFAULT 1", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "SimulatorIntervalMs",
                "ALTER TABLE SystemSettings ADD COLUMN SimulatorIntervalMs INTEGER NOT NULL DEFAULT 2500", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "SimulatorNgPercent",
                "ALTER TABLE SystemSettings ADD COLUMN SimulatorNgPercent INTEGER NOT NULL DEFAULT 8", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "SimulatorPalletPool",
                "ALTER TABLE SystemSettings ADD COLUMN SimulatorPalletPool INTEGER NOT NULL DEFAULT 20", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "AuditRetentionYears",
                "ALTER TABLE SystemSettings ADD COLUMN AuditRetentionYears INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "AlarmWebhookUrl",
                "ALTER TABLE SystemSettings ADD COLUMN AlarmWebhookUrl TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "ShiftStartHour",
                "ALTER TABLE SystemSettings ADD COLUMN ShiftStartHour INTEGER NOT NULL DEFAULT 8", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "ShiftLengthHours",
                "ALTER TABLE SystemSettings ADD COLUMN ShiftLengthHours INTEGER NOT NULL DEFAULT 12", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "BusinessTimeZoneId",
                "ALTER TABLE SystemSettings ADD COLUMN BusinessTimeZoneId TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);

            // 点位三级限值：老配置库缺这些列，采集侧读限值会直接报 no such column。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "WarningLowerLimit",
                "ALTER TABLE Tags ADD COLUMN WarningLowerLimit REAL NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "WarningUpperLimit",
                "ALTER TABLE Tags ADD COLUMN WarningUpperLimit REAL NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "TargetValue",
                "ALTER TABLE Tags ADD COLUMN TargetValue REAL NULL", cancellationToken).ConfigureAwait(false);

            // 当前生效的产品型号指针（手工切换）。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "SystemSettings", "ActiveRecipeId",
                "ALTER TABLE SystemSettings ADD COLUMN ActiveRecipeId INTEGER NULL", cancellationToken).ConfigureAwait(false);

            await SqliteSchema.AddColumnIfMissingAsync(_db, "Recipes", "PreviousCodes",
                "ALTER TABLE Recipes ADD COLUMN PreviousCodes TEXT NULL", cancellationToken).ConfigureAwait(false);

            // 在制索引要记住首站型号和最后停在哪一站。老库没有这些列时，采集侧一读就报 no such column。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "ActiveSessions", "RecipeCode",
                "ALTER TABLE ActiveSessions ADD COLUMN RecipeCode TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "ActiveSessions", "LastStationId",
                "ALTER TABLE ActiveSessions ADD COLUMN LastStationId INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "ActiveSessions", "LastStationCode",
                "ALTER TABLE ActiveSessions ADD COLUMN LastStationCode TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "ActiveSessions", "LastActivityAt",
                "ALTER TABLE ActiveSessions ADD COLUMN LastActivityAt TEXT NULL", cancellationToken).ConfigureAwait(false);

            // 点位取值来源（0 = PLC 寄存器）与文件源点位读的那一个文件路径。
            // 老配置库没有这两列，采集侧读配置会直接报 no such column。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "Source",
                "ALTER TABLE Tags ADD COLUMN Source INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "Purpose",
                """ALTER TABLE "Tags" ADD COLUMN "Purpose" INTEGER NOT NULL DEFAULT 0""", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFilePath",
                "ALTER TABLE Stations ADD COLUMN DataFilePath TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileFormat",
                "ALTER TABLE Stations ADD COLUMN DataFileFormat INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileEventField",
                "ALTER TABLE Stations ADD COLUMN DataFileEventField TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileStabilityWindowMs",
                "ALTER TABLE Stations ADD COLUMN DataFileStabilityWindowMs INTEGER NOT NULL DEFAULT 200", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileMaxAgeMs",
                "ALTER TABLE Stations ADD COLUMN DataFileMaxAgeMs INTEGER NOT NULL DEFAULT 300000", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "AcquisitionStrategyJson",
                "ALTER TABLE Stations ADD COLUMN AcquisitionStrategyJson TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
            SqliteSchema.DropColumnIfPresent(_db, "Stations", "ScriptPath");

            // 判异规则开关（NULL = 全套规则）与按点位冻结的控制限。
            // 老配置库缺这些列时，报表读点位会直接报 no such column。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "SpcRuleMask",
                "ALTER TABLE Tags ADD COLUMN SpcRuleMask INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ControlCenterLine",
                "ALTER TABLE Tags ADD COLUMN ControlCenterLine REAL NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ControlUpperLimit",
                "ALTER TABLE Tags ADD COLUMN ControlUpperLimit REAL NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ControlLowerLimit",
                "ALTER TABLE Tags ADD COLUMN ControlLowerLimit REAL NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ControlSampleCount",
                "ALTER TABLE Tags ADD COLUMN ControlSampleCount INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ControlCapturedAt",
                "ALTER TABLE Tags ADD COLUMN ControlCapturedAt TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ControlCapturedBy",
                "ALTER TABLE Tags ADD COLUMN ControlCapturedBy TEXT NULL", cancellationToken).ConfigureAwait(false);

            // 点位判定模式与离散/状态码映射：老配置库缺这些列时，采集侧读配置会直接报 no such column。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "EvaluationMode",
                "ALTER TABLE Tags ADD COLUMN EvaluationMode INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "MatchValue",
                "ALTER TABLE Tags ADD COLUMN MatchValue TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "MatchSetJson",
                "ALTER TABLE Tags ADD COLUMN MatchSetJson TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "StatusCodeMapJson",
                "ALTER TABLE Tags ADD COLUMN StatusCodeMapJson TEXT NULL", cancellationToken).ConfigureAwait(false);

            // 点位工程配置扩展：表达式/条件/多点标定/无效值/三级精度/配置版本。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "Expression",
                "ALTER TABLE Tags ADD COLUMN Expression TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ConditionExpression",
                "ALTER TABLE Tags ADD COLUMN ConditionExpression TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "CalibrationJson",
                "ALTER TABLE Tags ADD COLUMN CalibrationJson TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "InvalidValues",
                "ALTER TABLE Tags ADD COLUMN InvalidValues TEXT NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "RawPrecision",
                "ALTER TABLE Tags ADD COLUMN RawPrecision INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "StoragePrecision",
                "ALTER TABLE Tags ADD COLUMN StoragePrecision INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "DisplayPrecision",
                "ALTER TABLE Tags ADD COLUMN DisplayPrecision INTEGER NULL", cancellationToken).ConfigureAwait(false);
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", "ConfigVersion",
                "ALTER TABLE Tags ADD COLUMN ConfigVersion INTEGER NOT NULL DEFAULT 1", cancellationToken).ConfigureAwait(false);

            // 旧版兼容列。保留以支持迁移，同时在启动时清除历史值。
            await SqliteSchema.AddColumnIfMissingAsync(_db, "AspNetUsers", "MustChangePassword",
                """ALTER TABLE "AspNetUsers" ADD COLUMN "MustChangePassword" INTEGER NOT NULL DEFAULT 0""", cancellationToken).ConfigureAwait(false);

            // 补齐手工补列清单之外的当前模型结构（新增表、列、索引），
            // 让没有迁移历史的老库也能在接管后直接落到当前 EF 模型。
            var reconciliation = await ConfigSchemaReconciliation.ReconcileAsync(_db, cancellationToken).ConfigureAwait(false);
            if (reconciliation.Tables > 0 || reconciliation.Columns > 0 || reconciliation.Indexes > 0)
            {
                _logger.LogInformation(
                    "历史配置库结构接管完成：补建 {Tables} 张表、{Columns} 列、{Indexes} 个索引。",
                    reconciliation.Tables, reconciliation.Columns, reconciliation.Indexes);
            }

            await RemoveTagCodesAsync(cancellationToken).ConfigureAwait(false);

            await CleanupOrphanRecipeLimitsAsync(cancellationToken).ConfigureAwait(false);
            MigrationBootstrap.MarkBaseline(_db);
            // 人工审核过的配置库迁移链已在上面完成结构补齐；标记全部已应用，
            // 避免在已有表/列的历史库上重放非幂等迁移。
            MigrationBootstrap.MarkReviewedConfigMigrationsApplied(_db);
        }

        await _db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        // 新建库走迁移链时同样补齐文件源归属校验列，避免模型字段比迁移快时查询报 no such column。
        await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileEventField",
            "ALTER TABLE Stations ADD COLUMN DataFileEventField TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileStabilityWindowMs",
            "ALTER TABLE Stations ADD COLUMN DataFileStabilityWindowMs INTEGER NOT NULL DEFAULT 200", cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "DataFileMaxAgeMs",
            "ALTER TABLE Stations ADD COLUMN DataFileMaxAgeMs INTEGER NOT NULL DEFAULT 300000", cancellationToken).ConfigureAwait(false);
        await SqliteSchema.AddColumnIfMissingAsync(_db, "Stations", "AcquisitionStrategyJson",
            "ALTER TABLE Stations ADD COLUMN AcquisitionStrategyJson TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        // 点位工程配置扩展列：新建库由迁移链建出，老库/异常中断场景在这里兜底补齐。
        foreach (var (column, sql) in new[]
                 {
                     ("Expression", "ALTER TABLE Tags ADD COLUMN Expression TEXT NULL"),
                     ("ConditionExpression", "ALTER TABLE Tags ADD COLUMN ConditionExpression TEXT NULL"),
                     ("CalibrationJson", "ALTER TABLE Tags ADD COLUMN CalibrationJson TEXT NULL"),
                     ("InvalidValues", "ALTER TABLE Tags ADD COLUMN InvalidValues TEXT NULL"),
                     ("RawPrecision", "ALTER TABLE Tags ADD COLUMN RawPrecision INTEGER NULL"),
                     ("StoragePrecision", "ALTER TABLE Tags ADD COLUMN StoragePrecision INTEGER NULL"),
                     ("DisplayPrecision", "ALTER TABLE Tags ADD COLUMN DisplayPrecision INTEGER NULL"),
                     ("ConfigVersion", "ALTER TABLE Tags ADD COLUMN ConfigVersion INTEGER NOT NULL DEFAULT 1")
                 })
        {
            await SqliteSchema.AddColumnIfMissingAsync(_db, "Tags", column, sql, cancellationToken).ConfigureAwait(false);
        }
        PersistenceSchemaGuard.EnsureCurrent(_db, "配置库");
        await _db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken).ConfigureAwait(false);
        var clearedForcedChangeFlags = await _db.Database.ExecuteSqlRawAsync(
            """UPDATE "AspNetUsers" SET "MustChangePassword" = 0 WHERE "MustChangePassword" <> 0""",
            cancellationToken).ConfigureAwait(false);
        if (clearedForcedChangeFlags > 0)
        {
            _logger.LogInformation(
                "已清除 {UserCount} 个账号的首次登录强制改密标记。",
                clearedForcedChangeFlags);
        }

        foreach (var role in AppRoles.All)
        {
            if (!await _roles.RoleExistsAsync(role).ConfigureAwait(false))
            {
                await _roles.CreateAsync(new IdentityRole(role)).ConfigureAwait(false);
            }
        }

        if (users.DemoUsers)
        {
            await EnsureUserAsync("admin", "管理员", "Admin@123", AppRoles.Administrator).ConfigureAwait(false);
            await EnsureUserAsync("engineer", "工程师", "Engineer@123", AppRoles.Engineer).ConfigureAwait(false);
            await EnsureUserAsync("operator", "操作员", "Operator@123", AppRoles.Operator).ConfigureAwait(false);
            await EnsureUserAsync("viewer", "访客", "Viewer@123", AppRoles.Viewer).ConfigureAwait(false);
        }
        else
        {
            await EnsureBootstrapAdminAsync(users.AdminPassword).ConfigureAwait(false);
        }

        if (isProduction)
        {
            await NeutralizeProductionDemoAccountsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!await _db.SystemSettings.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            _db.SystemSettings.Add(new SystemSettings
            {
                // Entity default remains true for Dev; Production customer install passes false from Program.
                SimulatorAutoRun = simulatorAutoRunSeed
            });
        }

        if (!await _db.ConfigVersions.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            _db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
        }

        if (seedDemoLine && !await _db.PlcConnections.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            SeedDemoLine();
        }
        else if (seedDemoLine)
        {
            await EnsureDemoStationsAsync(cancellationToken).ConfigureAwait(false);
        }

        await PauseLegacyMultiPositionStationsAsync(cancellationToken).ConfigureAwait(false);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (seedDemoLine)
        {
            // 演示型号必须在点位落库拿到主键之后才能建（限值覆盖行要引用 TagId）。
            await SeedDemoRecipeAsync(cancellationToken).ConfigureAwait(false);
            await EnsureDemoStationAlarmsAsync(cancellationToken).ConfigureAwait(false);
        }
        if (!await _db.ConfigurationRevisions.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            await _configuration.InTransactionAsync(async token =>
            {
                await _configuration.AppendRevisionAsync(
                    new ConfigAudit("system", "InitializeConfiguration", "Configuration", null, null, null,
                        "首次建库或升级时记录当前完整配置基线"), token).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        _logger.LogInformation("配置库初始化完成");
    }

    /// <summary>
    /// 生产首启动的引导管理员：口令取自配置，没配就随机生成一次并打印到日志。
    /// </summary>
    private async Task EnsureBootstrapAdminAsync(string? configuredPassword)
    {
        if (await _users.FindByNameAsync("admin").ConfigureAwait(false) is not null)
        {
            return;
        }

        var generated = string.IsNullOrWhiteSpace(configuredPassword);
        var password = generated ? GenerateBootstrapPassword() : configuredPassword!;

        await EnsureUserAsync("admin", "管理员", password, AppRoles.Administrator)
            .ConfigureAwait(false);

        // 初始管理员口令只在本次创建时显示一次；首次登录必须改密，旧口令随即作废。
        var admin = await _users.FindByNameAsync("admin").ConfigureAwait(false);
        if (admin is not null && !admin.RequirePasswordChange)
        {
            admin.RequirePasswordChange = true;
            await _users.UpdateAsync(admin).ConfigureAwait(false);
        }

        if (generated)
        {
            _logger.LogWarning(
                "已创建引导管理员 admin，初始随机口令仅本次显示：{Password}；请通过安全渠道交付，首次登录必须修改密码。",
                password);
        }
    }

    /// <summary>生产环境清理历史演示账号：仍使用源码公开口令的账号立即禁用，admin 强制改密。</summary>
    private async Task NeutralizeProductionDemoAccountsAsync(CancellationToken cancellationToken)
    {
        var demoAccounts = new (string UserName, string DefaultPassword)[]
        {
            ("engineer", "Engineer@123"),
            ("operator", "Operator@123"),
            ("viewer", "Viewer@123")
        };
        foreach (var (userName, defaultPassword) in demoAccounts)
        {
            var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
            if (user is null || user.IsDisabled || !await _users.CheckPasswordAsync(user, defaultPassword).ConfigureAwait(false))
            {
                continue;
            }

            user.IsDisabled = true;
            user.DisabledAt = DateTimeOffset.Now;
            user.LockoutEnabled = true;
            user.LockoutEnd = DateTimeOffset.MaxValue;
            user.AccessFailedCount = 0;
            await _users.UpdateAsync(user).ConfigureAwait(false);
            await _users.UpdateSecurityStampAsync(user).ConfigureAwait(false);
            _logger.LogWarning("生产环境检测到仍使用公开演示口令的账号 {UserName}，已自动禁用", userName);
        }

        var admin = await _users.FindByNameAsync("admin").ConfigureAwait(false);
        if (admin is not null && !admin.IsDisabled
            && !admin.RequirePasswordChange
            && await _users.CheckPasswordAsync(admin, "Admin@123").ConfigureAwait(false))
        {
            admin.RequirePasswordChange = true;
            await _users.UpdateAsync(admin).ConfigureAwait(false);
            _logger.LogWarning("生产环境检测到 admin 仍使用公开演示口令，已强制其下次登录改密");
        }
    }

    /// <summary>
    /// 生成一个一定满足 Identity 密码策略的随机口令：定长大写/小写/数字各取一位，其余补足后打散。
    /// </summary>
    private static string GenerateBootstrapPassword()
    {
        // 去掉 0/O/1/l/I 这类易混字符：口令要能被人从交付单上准确抄进去。
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string all = upper + lower + digits;

        var chars = new List<char>
        {
            upper[RandomNumberGenerator.GetInt32(upper.Length)],
            lower[RandomNumberGenerator.GetInt32(lower.Length)],
            digits[RandomNumberGenerator.GetInt32(digits.Length)]
        };

        while (chars.Count < 16)
        {
            chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);
        }

        // Fisher-Yates 打散：不然前三位的类别是固定图样，肉眼可预测。
        for (var i = chars.Count - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string([.. chars]);
    }

    private async Task EnsureUserAsync(
        string userName,
        string display,
        string password,
        string role)
    {
        var user = await _users.FindByNameAsync(userName).ConfigureAwait(false);
        if (user is null)
        {
            user = new ApplicationUser
            {
                UserName = userName,
                Email = $"{userName}@datatrace.local",
                DisplayName = display,
                EmailConfirmed = true
            };
            var created = await _users.CreateAsync(user, password).ConfigureAwait(false);
            if (!created.Succeeded)
            {
                throw new InvalidOperationException(string.Join("; ", created.Errors.Select(e => e.Description)));
            }
        }

        if (!await _users.IsInRoleAsync(user, role).ConfigureAwait(false))
        {
            await _users.AddToRoleAsync(user, role).ConfigureAwait(false);
        }
    }
}

