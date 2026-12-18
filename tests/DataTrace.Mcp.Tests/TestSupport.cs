using System.Net;
using System.Security.Claims;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Identity;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DataTrace.Mcp.Tests;

internal static class McpTestContext
{
    public static McpOptions DefaultOptions() => new()
    {
        Enabled = true,
        AllowWrites = true,
        MaxRangeDays = 31,
        MaxAuditRangeDays = 7,
        MaxPageSize = 100,
        MaxAggregationBuckets = 200,
        MaxTrendPoints = 500,
        MaxSpcSamples = 2000,
        RequestTimeoutSeconds = 30,
        WriteIdempotencyMinutes = 10,
        RateLimitPerMinute = 60,
        HeavyQueryConcurrency = 4,
        MaxConcurrentRequestsPerToken = 2,
        MaxQueryCost = 500_000,
        MaskSensitiveFields = true
    };

    public static McpCallContext Create(
        McpOptions? options = null,
        string[]? scopes = null,
        string[]? roles = null,
        string? tokenId = "42",
        string? sourceIp = "10.1.2.3",
        string? traceId = "trace-test",
        string userName = "admin")
    {
        options ??= DefaultOptions();
        scopes ??= [McpScopes.Read, McpScopes.Write];
        roles ??= [AppRoles.Administrator];

        var claims = new List<Claim> { new(ClaimTypes.Name, userName) };
        if (!string.IsNullOrEmpty(tokenId))
        {
            claims.Add(new Claim(McpAuthentication.TokenIdClaim, tokenId));
        }
        claims.AddRange(scopes.Select(scope => new Claim(McpAuthentication.ScopeClaim, scope)));
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));

        var identity = new ClaimsIdentity(claims, McpAuthentication.Scheme, ClaimTypes.Name, ClaimTypes.Role);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            TraceIdentifier = traceId ?? ""
        };
        if (!string.IsNullOrWhiteSpace(sourceIp))
        {
            http.Connection.RemoteIpAddress = IPAddress.Parse(sourceIp);
        }

        return new McpCallContext(new HttpContextAccessor { HttpContext = http }, Options.Create(options));
    }

    public static ToolAudit CreateAudit(McpCallContext call, IAuditLogger audit)
        => new(audit, call, NullLogger<ToolAudit>.Instance);
}

internal sealed record AuditRecord(
    string UserName,
    string Action,
    string EntityType,
    string? EntityKey,
    string? OldValue,
    string? NewValue,
    string Outcome,
    string Source,
    string? SourceIp,
    string? CorrelationId);

internal sealed class RecordingAuditLogger : IAuditLogger
{
    public List<AuditRecord> Records { get; } = [];

    public IReadOnlyList<AuditLog> QueryItems { get; set; } = [];

    public int QueryTotal { get; set; }

    public bool ThrowOnWrite { get; set; }

    public Task WriteAsync(
        string userName,
        string action,
        string entityType,
        string? entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken = default,
        string outcome = "Success",
        string source = "Blazor Server UI",
        string? sourceIp = null,
        string? correlationId = null)
    {
        if (ThrowOnWrite)
        {
            throw new IOException("audit store unavailable");
        }
        Records.Add(new AuditRecord(
            userName, action, entityType, entityKey, oldValue, newValue,
            outcome, source, sourceIp, correlationId));
        return Task.CompletedTask;
    }

    public Task<(IReadOnlyList<AuditLog> Items, int Total)> QueryAsync(
        string? keyword = null,
        string? action = null,
        DateTime? fromInclusive = null,
        int skip = 0,
        int take = 50,
        IReadOnlyList<string>? keywordMatchedActions = null,
        IReadOnlyList<string>? keywordMatchedEntityTypes = null,
        DateTime? toInclusive = null,
        string? user = null,
        string? entityType = null,
        string? outcome = null,
        string? source = null,
        string? correlationId = null,
        long? idAtMost = null,
        bool newestFirst = true,
        string? serialNumber = null,
        string? station = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult((QueryItems, QueryTotal));

    public Task<long> GetLatestIdAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(0L);

    public Task<DateTime?> GetOldestTimeAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<DateTime?>(null);

    public Task<int> DeleteRangeAsync(DateTime fromInclusive, DateTime toExclusive, long idAtMost, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    public Task<(int Count, long? MinId, long? MaxId)> GetRangeStatsAsync(DateTime fromInclusive, DateTime toExclusive, long idAtMost, CancellationToken cancellationToken = default)
        => Task.FromResult((0, (long?)null, (long?)null));

    public Task<IReadOnlyList<string>> ListActionsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<string>> ListUsersAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<string>> ListEntityTypesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
}

internal sealed class McpTokenTestHost : IDisposable
{
    private readonly string _directory;

    public ServiceProvider Provider { get; }

    public McpTokenTestHost()
    {
        _directory = Path.Combine(Path.GetTempPath(), "datatrace-mcp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var dbPath = Path.Combine(_directory, "config.db");

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ConfigDbContext>(options => options.UseSqlite($"Data Source={dbPath}"));
        services.AddDbContextFactory<ConfigDbContext>(options => options.UseSqlite($"Data Source={dbPath}"));
        services.AddDataTraceIdentity();
        services.AddScoped<IAuditLogger, AuditLogger>();
        services.AddScoped<IMcpTokenStore, McpTokenStore>();
        Provider = services.BuildServiceProvider();

        using var scope = Provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();
        db.Database.EnsureCreated();

        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in AppRoles.All)
        {
            if (!roles.RoleExistsAsync(role).GetAwaiter().GetResult())
            {
                roles.CreateAsync(new IdentityRole(role)).GetAwaiter().GetResult();
            }
        }

        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var admin = new ApplicationUser { UserName = "admin", DisplayName = "管理员" };
        var result = users.CreateAsync(admin, "Admin@12345").GetAwaiter().GetResult();
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("测试用户创建失败：" + string.Join(";", result.Errors.Select(e => e.Description)));
        }
        users.AddToRoleAsync(admin, AppRoles.Administrator).GetAwaiter().GetResult();
    }

    public IServiceScope CreateScope() => Provider.CreateScope();

    public void Dispose()
    {
        Provider.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
