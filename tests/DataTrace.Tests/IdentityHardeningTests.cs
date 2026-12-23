using System.Security.Claims;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Persistence;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DataTrace.Tests;

public class IdentitySecurityOptionsTests
{
    [Fact]
    public void Password_and_lockout_policy_are_centralized_and_bound_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Identity:Password:RequiredLength"] = "12",
                ["Identity:Password:RequireNonAlphanumeric"] = "true",
                ["Identity:Password:RequiredUniqueChars"] = "4",
                ["Identity:Lockout:MaxFailedAccessAttempts"] = "3",
                ["Identity:Lockout:Minutes"] = "15",
                ["Identity:Lockout:AllowedForNewUsers"] = "false"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ConfigDbContext>(options => options.UseSqlite("Data Source=:memory:"));
        services.AddDataTraceIdentity(configuration);

        using var provider = services.BuildServiceProvider();
        var identity = provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var security = provider.GetRequiredService<IdentitySecurityOptions>();

        Assert.Equal(12, identity.Password.RequiredLength);
        Assert.True(identity.Password.RequireUppercase);
        Assert.True(identity.Password.RequireLowercase);
        Assert.True(identity.Password.RequireDigit);
        Assert.True(identity.Password.RequireNonAlphanumeric);
        Assert.Equal(4, identity.Password.RequiredUniqueChars);
        Assert.Equal(3, identity.Lockout.MaxFailedAccessAttempts);
        Assert.Equal(TimeSpan.FromMinutes(15), identity.Lockout.DefaultLockoutTimeSpan);
        Assert.False(identity.Lockout.AllowedForNewUsers);
        Assert.Equal(12, security.Password.RequiredLength);
        Assert.Equal(TimeSpan.Zero,
            provider.GetRequiredService<IOptions<SecurityStampValidatorOptions>>().Value.ValidationInterval);
    }
}

public class UserAdministrationHardeningTests
{
    private sealed class AllowAllAuthorizer : IConfigurationAuthorizer
    {
        public bool DenyAll { get; set; }

        public Task AuthorizeChangeAsync(string actor, CancellationToken cancellationToken = default)
            => AuthorizeRoleAsync(actor, AppRoles.All, cancellationToken);

        public Task AuthorizeRoleAsync(
            string actor,
            IReadOnlyCollection<string> allowedRoles,
            CancellationToken cancellationToken = default)
        {
            if (DenyAll)
            {
                throw new ConfigurationAuthorizationException("测试拒绝");
            }

            return Task.CompletedTask;
        }

        public Task AuthorizeCurrentRoleAsync(
            IReadOnlyCollection<string> allowedRoles,
            CancellationToken cancellationToken = default)
        {
            if (DenyAll)
            {
                throw new ConfigurationAuthorizationException("测试拒绝");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FixedAuthenticationStateProvider(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(principal));
    }

    private static async Task<(InfrastructureContext Context, AllowAllAuthorizer Authorizer)> CreateAsync()
    {
        var authorizer = new AllowAllAuthorizer();
        var context = await InfrastructureContext.CreateAsync(seed: false, configure: services =>
        {
            services.AddScoped<IConfigurationAuthorizer>(_ => authorizer);
        });
        return (context, authorizer);
    }

    private static async Task SeedUsersAsync(InfrastructureContext context, params (string Name, string Role)[] users)
    {
        using var scope = context.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        await db.Database.MigrateAsync();
        PersistenceSchemaGuard.EnsureCurrent(db, "身份测试配置库");
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in AppRoles.All)
        {
            if (!await roles.RoleExistsAsync(role))
            {
                var created = await roles.CreateAsync(new IdentityRole(role));
                Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
            }
        }

        var usersManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        foreach (var (name, role) in users)
        {
            var user = new ApplicationUser
            {
                UserName = name,
                DisplayName = name,
                Email = $"{name}@datatrace.local",
                EmailConfirmed = true
            };
            var result = await usersManager.CreateAsync(user, "Passw0rd!");
            Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
            await usersManager.AddToRoleAsync(user, role);
        }
    }

    private static async Task<T> WithServiceAsync<T>(
        InfrastructureContext context,
        Func<IServiceProvider, Task<T>> action)
    {
        using var scope = context.Provider.CreateScope();
        return await action(scope.ServiceProvider);
    }

    private static async Task<List<AuditLog>> ReadAuditAsync(InfrastructureContext context)
    {
        using var scope = context.Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        return await db.AuditLogs.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task All_user_operations_write_audit_including_failures_and_denials()
    {
        var (context, authorizer) = await CreateAsync();
        await using var _ = context;
        await SeedUsersAsync(context, ("admin", AppRoles.Administrator), ("operator", AppRoles.Operator));

        var duplicate = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().CreateAsync("operator", "重复", "Passw0rd!", AppRoles.Operator, "admin"));
        Assert.Equal(UserAdminStatus.Error, duplicate.Status);
        var created = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().CreateAsync("alice", "爱丽丝", "Passw0rd!", AppRoles.Operator, "admin"));
        Assert.Equal(UserAdminStatus.Success, created.Status);
        var missingUpdate = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().UpdateAsync("nobody", "不存在", [AppRoles.Operator], "admin"));
        Assert.Equal(UserAdminStatus.Error, missingUpdate.Status);
        var missingUnlock = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().UnlockAsync("nobody", "admin"));
        Assert.Equal(UserAdminStatus.Error, missingUnlock.Status);
        var missingReset = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().ResetPasswordAsync("nobody", "Passw0rd!", "admin"));
        Assert.Equal(UserAdminStatus.Error, missingReset.Status);
        var selfDelete = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().DeleteAsync("admin", "admin"));
        Assert.Equal(UserAdminStatus.Warning, selfDelete.Status);

        authorizer.DenyAll = true;
        await Assert.ThrowsAsync<ConfigurationAuthorizationException>(() => WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().CreateAsync("bob", "鲍勃", "Passw0rd!", AppRoles.Operator, "admin")));
        authorizer.DenyAll = false;

        var logs = await ReadAuditAsync(context);
        Assert.Contains(logs, log => log.Action == "Create" && log.EntityKey == "operator" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "Create" && log.EntityKey == "alice" && log.Outcome == "Success");
        Assert.Contains(logs, log => log.Action == "Update" && log.EntityKey == "nobody" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "Unlock" && log.EntityKey == "nobody" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "ResetPassword" && log.EntityKey == "nobody" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "Delete" && log.EntityKey == "admin" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "Create" && log.EntityKey == "bob" && log.Outcome == "Denied");
    }

    [Fact]
    public async Task Soft_delete_disables_account_rotates_security_stamp_and_protects_last_admin()
    {
        var (context, _) = await CreateAsync();
        await using var __ = context;
        await SeedUsersAsync(
            context,
            ("admin1", AppRoles.Administrator),
            ("admin2", AppRoles.Administrator),
            ("target", AppRoles.Operator));

        var admin2StampBefore = await WithServiceAsync(context, async sp =>
        {
            var user = await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("admin2");
            return user!.SecurityStamp!;
        });
        var disabled = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().DisableAsync("admin2", "admin1"));
        Assert.Equal(UserAdminStatus.Success, disabled.Status);

        var admin2After = await WithServiceAsync(context, async sp =>
        {
            var user = await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("admin2");
            return (user!.IsDisabled, user.DisabledAt, user.LockoutEnd, user.SecurityStamp);
        });
        Assert.True(admin2After.IsDisabled);
        Assert.NotNull(admin2After.DisabledAt);
        Assert.True(admin2After.LockoutEnd >= DateTimeOffset.MaxValue.AddMinutes(-1));
        Assert.NotEqual(admin2StampBefore, admin2After.SecurityStamp);

        var selfDisable = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().DisableAsync("admin1", "admin1"));
        Assert.Equal(UserAdminStatus.Warning, selfDisable.Status);

        // admin2 已禁用，admin1 是最后一个启用中的管理员，不能再被禁用。
        var lastAdmin = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().DisableAsync("admin1", "admin2"));
        Assert.Equal(UserAdminStatus.Error, lastAdmin.Status);
        Assert.Contains("管理员", lastAdmin.Message);

        var enabled = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().EnableAsync("admin2", "admin1"));
        Assert.Equal(UserAdminStatus.Success, enabled.Status);
        var admin2Enabled = await WithServiceAsync(context, async sp =>
        {
            var user = await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("admin2");
            return (user!.IsDisabled, user.LockoutEnd, user.SecurityStamp);
        });
        Assert.False(admin2Enabled.IsDisabled);
        Assert.Null(admin2Enabled.LockoutEnd);
        Assert.NotEqual(admin2After.SecurityStamp, admin2Enabled.SecurityStamp);

        // Delete 也走软删除：账号仍在库中但被禁用。
        var deleted = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().DeleteAsync("admin2", "admin1"));
        Assert.Equal(UserAdminStatus.Success, deleted.Status);
        var stillExists = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("admin2"));
        Assert.NotNull(stillExists);
        Assert.True(stillExists!.IsDisabled);

        // 最后管理员不能被撤掉管理员角色。
        var demoteLast = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().UpdateAsync("admin1", "管理员", [AppRoles.Operator], "system"));
        Assert.Equal(UserAdminStatus.Error, demoteLast.Status);
        Assert.Contains("最后一个管理员", demoteLast.Message);

        // 权限变化时轮换安全戳。
        var targetStampBefore = await WithServiceAsync(context, async sp =>
        {
            var user = await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("target");
            return user!.SecurityStamp!;
        });
        var updated = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().UpdateAsync("target", "目标", [AppRoles.Engineer], "admin1"));
        Assert.Equal(UserAdminStatus.Success, updated.Status);
        var targetAfter = await WithServiceAsync(context, async sp =>
        {
            var um = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await um.FindByNameAsync("target");
            return (user!.SecurityStamp!, (await um.GetRolesAsync(user)).ToList());
        });
        Assert.NotEqual(targetStampBefore, targetAfter.Item1);
        Assert.Equal(new[] { AppRoles.Engineer }, targetAfter.Item2);

        var logs = await ReadAuditAsync(context);
        Assert.Contains(logs, log => log.Action == "Disable" && log.EntityKey == "admin2" && log.Outcome == "Success");
        Assert.Contains(logs, log => log.Action == "Disable" && log.EntityKey == "admin1" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "Enable" && log.EntityKey == "admin2" && log.Outcome == "Success");
        Assert.Contains(logs, log => log.Action == "Delete" && log.EntityKey == "admin2" && log.Outcome == "Success");
        Assert.Contains(logs, log => log.Action == "Update" && log.EntityKey == "admin1" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "Update" && log.EntityKey == "target" && log.Outcome == "Success");
    }

    [Fact]
    public async Task Force_reset_requires_password_change_and_change_password_clears_flag_with_audit()
    {
        var (context, _) = await CreateAsync();
        await using var __ = context;
        await SeedUsersAsync(context, ("admin", AppRoles.Administrator), ("operator", AppRoles.Operator));
        var stampBefore = await WithServiceAsync(context, async sp =>
            (await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("operator"))!.SecurityStamp!);

        var forced = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().ForceResetPasswordAsync("operator", "NewPassw0rd!", "admin"));
        Assert.Equal(UserAdminStatus.Success, forced.Status);

        var afterReset = await WithServiceAsync(context, async sp =>
        {
            var um = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await um.FindByNameAsync("operator");
            return (
                user!.RequirePasswordChange,
                user.SecurityStamp!,
                OldOk: await um.CheckPasswordAsync(user, "Passw0rd!"),
                NewOk: await um.CheckPasswordAsync(user, "NewPassw0rd!"));
        });
        Assert.True(afterReset.RequirePasswordChange);
        Assert.NotEqual(stampBefore, afterReset.Item2);
        Assert.False(afterReset.OldOk);
        Assert.True(afterReset.NewOk);

        var wrong = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().ChangePasswordAsync("operator", "WrongPass1!", "FinalPassw0rd!", "operator"));
        Assert.Equal(UserAdminStatus.Error, wrong.Status);
        Assert.Equal("current", wrong.Code);
        Assert.Contains("当前密码", wrong.Message);
        var stillRequired = await WithServiceAsync(context, async sp =>
            (await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("operator"))!.RequirePasswordChange);
        Assert.True(stillRequired);

        var changed = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().ChangePasswordAsync("operator", "NewPassw0rd!", "FinalPassw0rd!", "operator"));
        Assert.Equal(UserAdminStatus.Success, changed.Status);
        var afterChange = await WithServiceAsync(context, async sp =>
        {
            var um = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await um.FindByNameAsync("operator");
            return (user!.RequirePasswordChange, FinalOk: await um.CheckPasswordAsync(user, "FinalPassw0rd!"));
        });
        Assert.False(afterChange.RequirePasswordChange);
        Assert.True(afterChange.FinalOk);

        var logs = await ReadAuditAsync(context);
        Assert.Contains(logs, log => log.Action == "ForceResetPassword" && log.EntityKey == "operator" && log.Outcome == "Success");
        Assert.Contains(logs, log => log.Action == "ChangePassword" && log.EntityKey == "operator" && log.Outcome == "Failure");
        Assert.Contains(logs, log => log.Action == "ChangePassword" && log.EntityKey == "operator" && log.Outcome == "Success");
    }

    [Fact]
    public async Task Disabled_and_role_changed_accounts_are_rejected_immediately_by_authorizer()
    {
        var (context, _) = await CreateAsync();
        await using var __ = context;
        await SeedUsersAsync(context, ("admin", AppRoles.Administrator), ("operator", AppRoles.Operator));

        var identityOptions = context.Provider.GetRequiredService<IOptions<IdentityOptions>>().Value;
        var (operatorId, operatorName, operatorStamp, permissionVersion) = await WithServiceAsync(context, async sp =>
        {
            var user = await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync("operator");
            return (user!.Id, user.UserName!, user.SecurityStamp!, user.PermissionVersion);
        });
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(identityOptions.ClaimsIdentity.UserIdClaimType, operatorId),
            new Claim(identityOptions.ClaimsIdentity.UserNameClaimType, operatorName),
            new Claim(identityOptions.ClaimsIdentity.SecurityStampClaimType, operatorStamp),
            new Claim(IdentityClaimTypes.PermissionVersion,
                permissionVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(identityOptions.ClaimsIdentity.RoleClaimType, AppRoles.Operator)
        ], "TestAuth"));
        var authorizer = new ConfigurationAuthorizer(
            context.Provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(identityOptions),
            NullLogger<ConfigurationAuthorizer>.Instance,
            new FixedAuthenticationStateProvider(principal));

        // 先确认正常状态可授权。
        await authorizer.AuthorizeRoleAsync("operator", [AppRoles.Operator]);

        var disabled = await WithServiceAsync(context, sp =>
            sp.GetRequiredService<IUserAdministration>().DisableAsync("operator", "admin"));
        Assert.Equal(UserAdminStatus.Success, disabled.Status);

        var ex = await Assert.ThrowsAsync<ConfigurationAuthorizationException>(() =>
            authorizer.AuthorizeRoleAsync("operator", [AppRoles.Operator]));
        Assert.Contains("已禁用", ex.Message);
    }

    [Fact]
    public async Task Production_seed_disables_default_demo_accounts_and_bootstrap_password_is_logged_once()
    {
        await using var demoContext = await InfrastructureContext.CreateAsync(seed: true);
        using (var scope = demoContext.Provider.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var engineer = await um.FindByNameAsync("engineer");
            Assert.NotNull(engineer);
            Assert.False(engineer!.IsDisabled);
        }

        using (var scope = demoContext.Provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<DataTrace.Infrastructure.Seeding.DatabaseSeeder>()
                .SeedAsync(DataTrace.Infrastructure.Seeding.SeedUserOptions.Production, isProduction: true);
        }

        using (var scope = demoContext.Provider.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            foreach (var name in new[] { "engineer", "operator", "viewer" })
            {
                var user = await um.FindByNameAsync(name);
                Assert.NotNull(user);
                Assert.True(user!.IsDisabled, $"{name} 应被禁用");
            }

            var admin = await um.FindByNameAsync("admin");
            Assert.True(admin!.RequirePasswordChange);
        }

        // 全新生产库：即使误传 DemoUsers=true 也不种演示账号；初始随机口令日志只出现一次。
        await using var fresh = await InfrastructureContext.CreateAsync(seed: false);
        using (var scope = fresh.Provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<DataTrace.Infrastructure.Seeding.DatabaseSeeder>()
                .SeedAsync(new DataTrace.Infrastructure.Seeding.SeedUserOptions { DemoUsers = true }, isProduction: true);
        }

        using (var scope = fresh.Provider.CreateScope())
        {
            var um = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.NotNull(await um.FindByNameAsync("admin"));
            Assert.Null(await um.FindByNameAsync("engineer"));
            var admin = await um.FindByNameAsync("admin");
            Assert.True(admin!.RequirePasswordChange);
        }

        using (var scope = fresh.Provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<DataTrace.Infrastructure.Seeding.DatabaseSeeder>()
                .SeedAsync(DataTrace.Infrastructure.Seeding.SeedUserOptions.Production, isProduction: true);
        }

        var bootstrapLogCount = fresh.Logs.Snapshot()
            .Count(entry => entry.Message.Contains("初始随机口令仅本次显示", StringComparison.Ordinal));
        Assert.Equal(1, bootstrapLogCount);
    }
}
